using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

namespace Shirobot.Plugin.MyParser.MessageHandling;

// 回复关键词触发的订阅（回复 mp3 取音频、回复 原图 取全部内容）：数量有上限，插件卸载时全部释放。
internal sealed class ReplyDownloadSubscriptions : IDisposable
{
    private const int Capacity = 1024;
    /// <summary>所有回复关键词订阅统一的有效期，从卡片发出时开始计时。</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private readonly Lock _gate = new();
    private readonly Queue<(DateTimeOffset ExpiresAt, IReplySubscription Subscription)> _entries = new();
    private bool _disposed;
    internal ParseTaskManager? TaskManager { get; set; }

    public void Register(IMessageContext messages, MessageEvent source, string messageId,
        TimeSpan lifetime, Func<MessageEvent, Task> upload, Func<string, bool>? matches = null)
    {
        matches ??= IsDownloadKeyword;
        if (string.IsNullOrWhiteSpace(messageId) || lifetime <= TimeSpan.Zero) return;
        lock (_gate)
        {
            if (_disposed) return;
            var now = DateTimeOffset.UtcNow;
            while (_entries.TryPeek(out var entry) && (entry.ExpiresAt <= now || _entries.Count >= Capacity))
                _entries.Dequeue().Subscription.Dispose();
            var expiresAt = now.Add(lifetime);
            var inFlight = 0;
            var reference = new MessageReference(source.InstanceId ?? source.Platform, source.Channel, messageId);
            BotLog.Info($"MyParser 注册回复监听: target={messageId}, instance={source.InstanceId ?? source.Platform}, channel={source.Channel.Type}:{source.Channel.Id}");
            var subscription = messages.SubscribeReply(reference, lifetime, async reply =>
            {
                var plainText = reply.GetPlainText();
                if (!matches(plainText))
                {
                    BotLog.Info($"MyParser 收到引用回复但关键词不匹配: target={messageId}, reply_id={reply.MessageId}, text={plainText}");
                    return;
                }
                if (reply.InstanceId != source.InstanceId || reply.Platform != source.Platform
                    || reply.Channel.Type != source.Channel.Type || reply.Channel.Id != source.Channel.Id)
                {
                    BotLog.Info($"MyParser 收到引用回复但会话不一致: target={messageId}, reply_instance={reply.InstanceId}, source_instance={source.InstanceId}, reply_channel={reply.Channel.Type}:{reply.Channel.Id}, source_channel={source.Channel.Type}:{source.Channel.Id}");
                    return;
                }
                if (TaskManager is { } manager)
                    await manager.QueueAsync(reply, ParseTaskTrigger.ContentReply, RunReplyAsync).ConfigureAwait(false);
                else
                    await RunReplyAsync(CancellationToken.None).ConfigureAwait(false);

                async Task RunReplyAsync(CancellationToken token)
                {
                    token.ThrowIfCancellationRequested();
                    lock (_gate)
                    {
                        if (_disposed || DateTimeOffset.UtcNow >= expiresAt)
                        {
                            ParseTaskLog.Skip("回复监听已过期或释放");
                            return;
                        }
                    }
                    if (Interlocked.Exchange(ref inFlight, 1) != 0)
                    {
                        ParseTaskLog.Skip("该卡片已有正在处理的回复");
                        return;
                    }
                    try
                    {
                        ParseTaskLog.Stage(ParseTaskStage.Preparing, $"触发回复交互, target={messageId}, reply_id={reply.MessageId}");
                        await upload(reply).ConfigureAwait(false);
                    }
                    finally { Volatile.Write(ref inFlight, 0); }
                }
            }, disposeOnReply: false);
            _entries.Enqueue((expiresAt, subscription));
        }
    }

    /// <summary>回复「mp3」或「dl」（不区分大小写）获取音频文件。卡片上提示的是 mp3，dl 保留兼容。</summary>
    public static bool IsDownloadKeyword(string text)
    {
        var value = text.Trim();
        return value.Equals("mp3", StringComparison.OrdinalIgnoreCase) || value.Equals("dl", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>解析 "3"、"#3" 或多个编号 "1 3、5"。</summary>
    public static IReadOnlyList<int> ParseImageNumbers(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var tokens = text.Trim().Split([' ', '\t', ',', '，', '、', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0 || tokens.Length > 10) return [];
        var numbers = new List<int>(tokens.Length);
        foreach (var raw in tokens)
        {
            if (!int.TryParse(raw.TrimStart('#', '＃'), out var number) || number <= 0) return [];
            if (!numbers.Contains(number)) numbers.Add(number);
        }
        return numbers;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            while (_entries.TryDequeue(out var entry)) entry.Subscription.Dispose();
        }
    }
}
