using System.Diagnostics;
using ShiroBot.SDK.Abstractions;

namespace Shirobot.Plugin.MyParser;

internal enum ParseTaskTrigger
{
    Auto,
    Reply,
    Command,
    ProviderCommand,
    ArticleImageReply,
    ContentReply,
}

internal enum ParseTaskStage
{
    Initializing,
    Parsing,
    Downloading,
    Preparing,
    Rendering,
    ProcessingCard,
    AdapterSend,
    Uploading,
    Delivering,
    Completed,
    Failed,
    Skipped,
    Cancelled,
}

internal sealed class ParseTaskLog : IDisposable
{
    private static readonly AsyncLocal<ParseTaskLog?> Current = new();
    private readonly ParseTaskLog? _previous = Current.Value;
    private readonly string _prefix;
    private readonly Stopwatch _timer = Stopwatch.StartNew();
    private readonly TimeSpan? _elapsedBeforeQueue;
    private readonly Lock _stageGate = new();
    private readonly Dictionary<ParseTaskStage, StageTiming> _stageTimings = new()
    {
        [ParseTaskStage.Initializing] = new StageTiming { Active = 1, Calls = 1 }
    };
    private string? _failure;
    private string? _skip;
    private int _finished;
    private readonly Lock _imageDownloads = new();
    private int _imageCount;
    private long _imageBytes;
    private TimeSpan _imageTime;

    public ParseTaskLog(string platform, ParseTaskTrigger trigger, DateTimeOffset sentAt)
    {
        var triggerKey = trigger switch
        {
            ParseTaskTrigger.ProviderCommand => "provider-command",
            ParseTaskTrigger.ArticleImageReply => "article-image-reply",
            ParseTaskTrigger.ContentReply => "content-reply",
            _ => trigger.ToString().ToLowerInvariant(),
        };
        _prefix = $"task={Guid.NewGuid():N} platform={platform} trigger={triggerKey} | ";
        var queuedAt = DateTimeOffset.UtcNow;
        if (sentAt != default && sentAt <= queuedAt) _elapsedBeforeQueue = queuedAt - sentAt;
        Current.Value = this;
    }

    public void Dispose() => Current.Value = _previous;

    public static string Reason(string code, string description) => $"原因：{description} [reason={code}]";

    public static void Info(string message) => BotLog.Info(Current.Value?._prefix + message);
    public static void Success(string message) => BotLog.Success(Current.Value?._prefix + message);
    public static void Warning(string message) => BotLog.Warning(Current.Value?._prefix + message);
    public static void Error(string message) => BotLog.Error(Current.Value?._prefix + message);

    public static void Stage(ParseTaskStage stage, string operation)
    {
        if (DiagnosticLog.IsEnabled && Current.Value is { } task && Volatile.Read(ref task._finished) == 0)
            BotLog.Info($"{task._prefix}状态={Label(stage)} | {operation}");
    }

    public static void EndInitialization(string operation)
    {
        Stage(ParseTaskStage.Initializing, operation);
        Current.Value?.EndStage(ParseTaskStage.Initializing);
    }

    public static IDisposable? BeginStage(ParseTaskStage stage)
    {
        if (Current.Value is not { } task) return null;
        return task.StartStage(stage);
    }

    private StageScope? StartStage(ParseTaskStage stage)
    {
        lock (_stageGate)
        {
            if (_finished != 0) return null;
            if (!_stageTimings.TryGetValue(stage, out var timing))
                _stageTimings.Add(stage, timing = new StageTiming());
            if (timing.Active++ == 0) timing.Started = _timer.Elapsed;
            timing.Calls++;
            return new StageScope(this, stage);
        }
    }

    private void EndStage(ParseTaskStage stage)
    {
        lock (_stageGate)
        {
            if (_finished != 0) return;
            var timing = _stageTimings[stage];
            if (--timing.Active == 0) timing.Elapsed += _timer.Elapsed - timing.Started;
        }
    }

    private string FormatStageTimings(TimeSpan finishedAt)
    {
        lock (_stageGate)
        {
            // Count overlapping operations of the same phase only once.
            return string.Join(", ", _stageTimings.OrderBy(entry => entry.Key).Select(entry =>
            {
                var (stage, timing) = entry;
                var elapsed = timing.Elapsed + (timing.Active > 0 ? finishedAt - timing.Started : TimeSpan.Zero);
                var count = stage == ParseTaskStage.Rendering && timing.Calls > 1 ? $"（{timing.Calls} 次）" : string.Empty;
                return $"{Label(stage).TrimEnd('中')}={elapsed.TotalSeconds:F2} 秒{count}";
            }));
        }
    }

    public static bool HasTask => Current.Value is not null;

    public static void Fail(string reason)
    {
        if (Current.Value is { } task) Interlocked.CompareExchange(ref task._failure, reason, null);
    }

    public static void Skip(string reason)
    {
        if (Current.Value is { } task) Interlocked.CompareExchange(ref task._skip, reason, null);
    }

    public static void Finish(bool cancelled = false)
    {
        if (Current.Value is not { } task || Interlocked.Exchange(ref task._finished, 1) != 0) return;
        var failure = Volatile.Read(ref task._failure);
        var skip = Volatile.Read(ref task._skip);
        var processing = task._timer.Elapsed;
        var elapsed = $"处理耗时={processing.TotalSeconds:F2} 秒, 总耗时=" +
            (task._elapsedBeforeQueue is { } receivedAfter ? $"{(receivedAfter + processing).TotalSeconds:F2} 秒" : "未知（无有效发信时间）");
        var stage = cancelled ? ParseTaskStage.Cancelled
            : failure is not null ? ParseTaskStage.Failed
            : skip is not null ? ParseTaskStage.Skipped
            : ParseTaskStage.Completed;
        var detail = stage == ParseTaskStage.Failed ? failure : stage == ParseTaskStage.Skipped ? skip : null;
        var line = $"{task._prefix}状态={Label(stage)} | {(detail is null ? elapsed : $"{detail}, {elapsed}")}"
            + $" | 阶段耗时: {task.FormatStageTimings(processing)}";
        task.LogImageSummary();
        switch (stage)
        {
            case ParseTaskStage.Completed: BotLog.Success(line); break;
            case ParseTaskStage.Failed: BotLog.Warning(line); break;
            default: BotLog.Info(line); break;
        }
    }

    public static Transfer BeginTransfer(ParseTaskStage stage, string operation, long? total = null) =>
        new(Current.Value, stage, operation, total, summarizeImage: false);

    public static Transfer BeginImageDownload(string operation) =>
        new(Current.Value, ParseTaskStage.Downloading, operation, null, summarizeImage: true);

    private void AddImageDownload(long bytes, TimeSpan elapsed)
    {
        lock (_imageDownloads)
        {
            _imageCount++;
            _imageBytes += bytes;
            _imageTime += elapsed;
        }
    }

    private void LogImageSummary()
    {
        lock (_imageDownloads)
        {
            if (_imageCount == 0) return;
            BotLog.Info($"{_prefix}图片下载: {_imageCount} 张, bytes={FormatBytes(_imageBytes)}, avg_speed={Speed(_imageBytes, _imageTime)}");
        }
    }

    private static string Label(ParseTaskStage stage) => stage switch
    {
        ParseTaskStage.Initializing => "初始化中",
        ParseTaskStage.Parsing => "解析中",
        ParseTaskStage.Downloading => "下载中",
        ParseTaskStage.Preparing => "准备中",
        ParseTaskStage.Rendering => "渲染卡片",
        ParseTaskStage.ProcessingCard => "卡片后处理",
        ParseTaskStage.AdapterSend => "适配器发送",
        ParseTaskStage.Uploading => "上传中",
        ParseTaskStage.Delivering => "投递中",
        ParseTaskStage.Completed => "已完成",
        ParseTaskStage.Failed => "已失败",
        ParseTaskStage.Skipped => "已跳过",
        ParseTaskStage.Cancelled => "已取消",
        _ => throw new ArgumentOutOfRangeException(nameof(stage)),
    };

    private sealed class StageTiming
    {
        public TimeSpan Started;
        public TimeSpan Elapsed;
        public int Active;
        public int Calls;
    }

    private sealed class StageScope(ParseTaskLog task, ParseTaskStage stage) : IDisposable
    {
        private ParseTaskLog? _task = task;

        public void Dispose() => Interlocked.Exchange(ref _task, null)?.EndStage(stage);
    }

    internal sealed class Transfer : IDisposable
    {
        private readonly ParseTaskLog? _task;
        private readonly bool _summarizeImage;
        private readonly string _prefix;
        private readonly StageScope? _stage;
        private readonly Stopwatch _timer = Stopwatch.StartNew();
        private readonly Lock _gate = new();
        private TimeSpan _nextUpdate = TimeSpan.FromSeconds(2);
        private long _reportedBytes;
        private bool _finished;

        internal Transfer(ParseTaskLog? task, ParseTaskStage stage, string operation, long? total, bool summarizeImage)
        {
            _task = task;
            _stage = task?.StartStage(stage);
            _summarizeImage = task is not null && summarizeImage && !DiagnosticLog.IsEnabled;
            _prefix = $"{task?._prefix}状态={Label(stage)} | {operation}";
            if (IsActive && (task is null || DiagnosticLog.IsEnabled))
                BotLog.Info($"{_prefix}, total={FormatBytes(total)}");
        }

        private bool IsActive => _task is null || Volatile.Read(ref _task._finished) == 0;

        public void Report(long bytes, long? total)
        {
            lock (_gate)
            {
                var elapsed = _timer.Elapsed;
                if (_finished || !IsActive || elapsed < _nextUpdate || bytes <= _reportedBytes) return;
                _nextUpdate = elapsed + TimeSpan.FromSeconds(2);
                _reportedBytes = bytes;
                var fraction = total is > 0 ? Math.Clamp((double)bytes / total.Value, 0, 1) : 0;
                var filled = (int)(fraction * 10);
                var progress = total is > 0 ? $"[{new string('#', filled)}{new string('-', 10 - filled)}] {fraction * 100:F0}%" : "未知";
                BotLog.Info($"{_prefix}, {progress}, bytes={FormatBytes(bytes)}/{FormatBytes(total)}, avg_speed={Speed(bytes, elapsed)}");
            }
        }

        public void Complete(long? bytes)
        {
            lock (_gate)
            {
                if (_finished || !IsActive) return;
                _finished = true;
                _stage?.Dispose();
                var elapsed = _timer.Elapsed;
                if (_summarizeImage && bytes is { } count)
                {
                    _task!.AddImageDownload(count, elapsed);
                    return;
                }
                var progress = bytes is > 0 ? ", [##########] 100%" : string.Empty;
                BotLog.Success($"{_prefix}, result=完成{progress}, bytes={FormatBytes(bytes)}, elapsed_ms={(long)elapsed.TotalMilliseconds}, avg_speed={Speed(bytes, elapsed)}");
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_finished || !IsActive) return;
                _finished = true;
                _stage?.Dispose();
                if (_summarizeImage && _reportedBytes == 0) return;
                BotLog.Warning($"{_prefix}, result=未完成, elapsed_ms={_timer.ElapsedMilliseconds}");
            }
        }
    }

    private static string Speed(long? bytes, TimeSpan elapsed) => bytes is null || elapsed.TotalSeconds <= 0
        ? "未知" : $"{FormatBytes(bytes.Value / elapsed.TotalSeconds)}/s";

    private static string FormatBytes(double? bytes) => bytes switch
    {
        null => "未知",
        >= 1024 * 1024 * 1024 => $"{bytes / (1024 * 1024 * 1024):F2} GiB",
        >= 1024 * 1024 => $"{bytes / (1024 * 1024):F2} MiB",
        >= 1024 => $"{bytes / 1024:F2} KiB",
        _ => $"{bytes:F0} B",
    };
}
