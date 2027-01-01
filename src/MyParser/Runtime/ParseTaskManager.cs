using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Models;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.Services;

namespace Shirobot.Plugin.MyParser;

internal sealed class ParseTaskManager
{
    private static readonly TimeSpan RecallRetention = TimeSpan.FromHours(6);
    private static readonly TimeSpan MinimumSpamHitWindow = TimeSpan.FromSeconds(10);
    private const int RecallCapacity = 4096;
    private const int SpamHitThreshold = 5;
    private readonly ConcurrentDictionary<ParseTaskKey, ParseTaskState> _parseTasks = new();
    private readonly ConcurrentDictionary<ParseTaskKey, CompletedParse> _completedParses = new();
    private readonly ConcurrentDictionary<ParseTaskKey, DateTimeOffset> _deletedMessages = new();
    private readonly ConcurrentDictionary<ChannelTaskKey, DateTimeOffset> _mutedChannels = new();
    private readonly ConcurrentDictionary<ChannelTaskKey, byte> _wholeMutedChannels = new();
    private readonly ConcurrentDictionary<MemberTaskKey, DateTimeOffset> _mutedMembers = new();
    private readonly ConcurrentDictionary<TextDebounceKey, long> _recentTexts = new();
    private readonly ConcurrentDictionary<ParseDebounceKey, long> _recentParses = new();
    private readonly ConcurrentDictionary<SenderTaskKey, SpamHitState> _spamHits = new();
    private readonly ConcurrentDictionary<SenderTaskKey, DateTimeOffset> _spamBlockedSenders = new();
    private readonly Lock _backgroundTasksLock = new();
    private readonly HashSet<Task> _backgroundTasks = [];
    private bool _isStopping;
    private readonly Timer _expiryTimer;
    private readonly PluginConfig _config;

    public ParseTaskManager(PluginConfig config)
    {
        _config = config;
        _expiryTimer = new Timer(_ => PruneExpiredEntries(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    private void PruneExpiredEntries()
    {
        var now = DateTimeOffset.UtcNow;
        var cooldown = ParseDebounceDuration;
        PruneElapsed(_recentTexts, cooldown);
        PruneElapsed(_recentParses, cooldown);
        PruneSpamHits(SpamHitWindow);
        Prune(_spamBlockedSenders, now);
        Prune(_mutedChannels, now);
        Prune(_mutedMembers, now);
        Prune(_deletedMessages, now);
        foreach (var entry in _completedParses)
            if (entry.Value.ExpiresAt <= now) _completedParses.TryRemove(entry);
        foreach (var entry in _completedParses.OrderBy(entry => entry.Value.ExpiresAt).Take(Math.Max(0, _completedParses.Count - RecallCapacity)))
            _completedParses.TryRemove(entry);
        foreach (var entry in _deletedMessages.OrderBy(entry => entry.Value).Take(Math.Max(0, _deletedMessages.Count - RecallCapacity)))
            _deletedMessages.TryRemove(entry);
    }

    private static void Prune<TKey>(ConcurrentDictionary<TKey, DateTimeOffset> entries, DateTimeOffset now) where TKey : notnull
    {
        foreach (var entry in entries)
            if (entry.Value <= now) entries.TryRemove(entry);
    }

    private static void PruneElapsed<TKey>(ConcurrentDictionary<TKey, long> entries, TimeSpan maxAge) where TKey : notnull
    {
        foreach (var entry in entries)
            if (Stopwatch.GetElapsedTime(entry.Value) >= maxAge) entries.TryRemove(entry);
    }

    private void PruneSpamHits(TimeSpan maxAge)
    {
        foreach (var entry in _spamHits)
            if (Stopwatch.GetElapsedTime(entry.Value.LastTimestamp) >= maxAge) _spamHits.TryRemove(entry);
    }

    private TimeSpan ParseDebounceDuration => _config.EnableParseDebounce
        ? TimeSpan.FromSeconds(Math.Clamp(_config.ParseDebounceSeconds, 1, 300))
        : TimeSpan.Zero;

    private TimeSpan SpamBlockDuration => _config.ParseSpamBlockSeconds > 0
        ? TimeSpan.FromSeconds(Math.Clamp(_config.ParseSpamBlockSeconds, 1, 3600))
        : TimeSpan.Zero;

    private TimeSpan SpamHitWindow => ParseDebounceDuration > MinimumSpamHitWindow
        ? ParseDebounceDuration
        : MinimumSpamHitWindow;

    public bool IsSpamBlocked(MessageEvent message, out TimeSpan remaining)
    {
        remaining = TimeSpan.Zero;
        if (SpamBlockDuration == TimeSpan.Zero) return false;
        var key = SenderTaskKey.From(message);
        if (!_spamBlockedSenders.TryGetValue(key, out var until)) return false;
        var now = DateTimeOffset.UtcNow;
        if (until > now)
        {
            remaining = until - now;
            return true;
        }
        _spamBlockedSenders.TryRemove(key, out _);
        return false;
    }

    public bool IsDuplicateText(MessageEvent message, string text, ParseRequestMode mode, out TimeSpan remaining)
    {
        var cooldown = ParseDebounceDuration;
        remaining = TimeSpan.Zero;
        if (cooldown == TimeSpan.Zero || string.IsNullOrWhiteSpace(text)) return false;

        var key = new TextDebounceKey(ChannelTaskKey.From(message.Platform, message.Channel),
            message.InstanceId ?? message.SelfId ?? string.Empty, mode, HashText(text));
        if (!TryEnterWindow(_recentTexts, key, cooldown, out remaining)) return false;
        RecordSpamHit(message);
        return true;
    }

    public bool IsDuplicateParse(MessageEvent message, string providerId, string parseText, ParseRequestMode mode, out TimeSpan remaining)
    {
        var cooldown = ParseDebounceDuration;
        remaining = TimeSpan.Zero;
        if (cooldown == TimeSpan.Zero) return false;

        var key = new ParseDebounceKey(ChannelTaskKey.From(message.Platform, message.Channel),
            message.InstanceId ?? message.SelfId ?? string.Empty, providerId, ProviderWorkIdentity.Normalize(providerId, parseText), mode);
        if (!TryEnterWindow(_recentParses, key, cooldown, out remaining)) return false;
        RecordSpamHit(message);
        return true;
    }

    private static bool TryEnterWindow<TKey>(ConcurrentDictionary<TKey, long> table, TKey key,
        TimeSpan window, out TimeSpan remaining) where TKey : notnull
    {
        remaining = TimeSpan.Zero;
        while (true)
        {
            var now = Stopwatch.GetTimestamp();
            if (table.TryGetValue(key, out var previous))
            {
                var elapsed = Stopwatch.GetElapsedTime(previous, now);
                if (table.TryUpdate(key, now, previous))
                {
                    if (elapsed >= window) return false;
                    remaining = window;
                    return true;
                }
                continue;
            }

            if (table.TryAdd(key, now)) return false;
        }
    }

    private void RecordSpamHit(MessageEvent message)
    {
        var blockDuration = SpamBlockDuration;
        if (blockDuration == TimeSpan.Zero) return;
        var window = SpamHitWindow;
        var key = SenderTaskKey.From(message);
        while (true)
        {
            var now = Stopwatch.GetTimestamp();
            if (_spamHits.TryGetValue(key, out var previous))
            {
                var count = Stopwatch.GetElapsedTime(previous.LastTimestamp, now) < window ? previous.Count + 1 : 1;
                if (count >= SpamHitThreshold)
                {
                    if (!_spamHits.TryRemove(new KeyValuePair<SenderTaskKey, SpamHitState>(key, previous))) continue;
                    _spamBlockedSenders[key] = DateTimeOffset.UtcNow.Add(blockDuration);
                    ParseTaskLog.Warning($"触发刷屏拉黑: sender={key.UserId}, channel={key.Channel.ChannelId}, duration_seconds={blockDuration.TotalSeconds:F0}, hits={count}");
                    return;
                }
                if (_spamHits.TryUpdate(key, new SpamHitState(count, now), previous)) return;
                continue;
            }

            if (_spamHits.TryAdd(key, new SpamHitState(1, now))) return;
        }
    }

    private static string HashText(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.Trim())));

    public bool IsResponseSuppressed(MessageEvent message)
    {
        if (message.IsDirect) return false;
        var now = DateTimeOffset.UtcNow;
        var channelKey = ChannelTaskKey.From(message.Platform, message.Channel);
        if (_wholeMutedChannels.ContainsKey(channelKey)) return true;

        if (_mutedChannels.TryGetValue(channelKey, out var channelUntil))
        {
            if (channelUntil > now) return true;
            _mutedChannels.TryRemove(channelKey, out _);
        }

        var memberKey = new MemberTaskKey(channelKey, message.Sender.Id);
        if (_mutedMembers.TryGetValue(memberKey, out var memberUntil))
        {
            if (memberUntil > now) return true;
            _mutedMembers.TryRemove(memberKey, out _);
        }

        return false;
    }

    public Task QueueAsync(MessageEvent message, ParseTaskTrigger trigger, Func<CancellationToken, Task> action,
        string? debounceText = null, ParseRequestMode debounceMode = ParseRequestMode.Full)
    {
        using var logScope = new ParseTaskLog(message.Platform, trigger, message.Timestamp);
        ParseTaskKey key = ParseTaskKey.From(message);
        ParseTaskState state;
        Task task;
        lock (_backgroundTasksLock)
        {
            if (_isStopping) return Task.CompletedTask;
            if (_deletedMessages.ContainsKey(key) || _completedParses.ContainsKey(key)) return Task.CompletedTask;
            if (IsResponseSuppressed(message))
            {
                ParseTaskLog.Skip(ParseTaskLog.Reason("muted", "当前处于禁言状态"));
                ParseTaskLog.Finish();
                return Task.CompletedTask;
            }
            if (IsSpamBlocked(message, out var blockedRemaining))
            {
                ParseTaskLog.Skip(FormatSpamBlockedReason(blockedRemaining));
                ParseTaskLog.Finish();
                return Task.CompletedTask;
            }
            if (debounceText is not null && IsDuplicateText(message, debounceText, debounceMode, out var cooldownRemaining))
            {
                ParseTaskLog.Skip(FormatTextDebounceReason(message, cooldownRemaining));
                ParseTaskLog.Finish();
                return Task.CompletedTask;
            }
            var limit = Math.Clamp(_config.MaxPendingParseTasks, 1, 4096);
            if (_backgroundTasks.Count >= limit)
            {
                var reason = ParseTaskLog.Reason("queue_full", $"待处理任务已满（{_backgroundTasks.Count}/{limit}）");
                ParseTaskLog.Skip(reason);
                ParseTaskLog.Finish();
                return Task.CompletedTask;
            }
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(MyParserRuntime.BackgroundCancellationToken);
            state = new ParseTaskState(message.Sender.Id, new ParseResponseTracker(message, cancellation));
            if (!_parseTasks.TryAdd(key, state))
            {
                cancellation.Dispose();
                return Task.CompletedTask;
            }

            task = Task.Run(() => ExecuteAsync(key, state, action));
            _backgroundTasks.Add(task);
        }

        _ = task.ContinueWith(completedTask =>
        {
            lock (_backgroundTasksLock) _backgroundTasks.Remove(completedTask);
            if (completedTask.Exception?.InnerException is { } exception)
                ParseTaskLog.Error($"后台解析失败: stage=task, {FailureLogDetails.Describe(exception, includeStack: _config.DevelopmentMode)}");
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return Task.CompletedTask;
    }

    public Task HandleMessageDeletedAsync(MessageDeletedEvent evt)
    {
        var key = ParseTaskKey.From(evt);
        ParseResponseTracker? responses;
        lock (_backgroundTasksLock)
        {
            if (_isStopping) return Task.CompletedTask;
            _deletedMessages[key] = DateTimeOffset.UtcNow.Add(RecallRetention);
            responses = _parseTasks.TryGetValue(key, out var state) ? state.Responses
                : _completedParses.TryGetValue(key, out var completed) ? completed.Responses : null;
        }
        if (_deletedMessages.Count > RecallCapacity) PruneExpiredEntries();
        return responses?.RecallAsync() ?? Task.CompletedTask;
    }

    public Task HandleGroupMuteAsync(PlatformEvent evt)
    {
        if (evt.Raw is not QGroupMute mute || evt.Channel is null) return Task.CompletedTask;
        var botMuted = string.Equals(mute.UserId.ToString(), evt.SelfId, StringComparison.Ordinal);
        var channelKey = ChannelTaskKey.From(evt.Platform, evt.Channel);
        if (botMuted)
        {
            if (mute.IsUnmute) _mutedChannels.TryRemove(channelKey, out _);
            else _mutedChannels[channelKey] = DateTimeOffset.UtcNow.Add(mute.Duration);
        }
        else
        {
            var memberKey = new MemberTaskKey(channelKey, mute.UserId.ToString());
            if (mute.IsUnmute) _mutedMembers.TryRemove(memberKey, out _);
            else _mutedMembers[memberKey] = DateTimeOffset.UtcNow.Add(mute.Duration);
        }

        if (!mute.IsUnmute)
        {
            CancelTasks(pair => ParseTaskKey.IsSameChannel(pair.Key, evt.Platform, evt.Channel)
                                && (botMuted || string.Equals(pair.Value.SenderId, mute.UserId.ToString(), StringComparison.Ordinal)),
                botMuted ? "bot-muted" : "sender-muted");
        }

        return Task.CompletedTask;
    }

    public Task HandleGroupWholeMuteAsync(PlatformEvent evt)
    {
        if (evt.Raw is QGroupWholeMute wholeMute && evt.Channel is not null)
        {
            var channelKey = ChannelTaskKey.From(evt.Platform, evt.Channel);
            if (wholeMute.IsMute)
            {
                _wholeMutedChannels[channelKey] = 0;
                CancelTasks(pair => ParseTaskKey.IsSameChannel(pair.Key, evt.Platform, evt.Channel), "group-whole-muted");
            }
            else
            {
                _wholeMutedChannels.TryRemove(channelKey, out _);
            }
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        lock (_backgroundTasksLock) _isStopping = true;
        await _expiryTimer.DisposeAsync().ConfigureAwait(false);
        MyParserRuntime.BeginUnload();
        CancelTasks(_ => true, "plugin-unload");
        Task[] tasks;
        lock (_backgroundTasksLock) tasks = [.. _backgroundTasks];
        await Task.WhenAll(tasks).ConfigureAwait(false);

        _mutedChannels.Clear();
        _wholeMutedChannels.Clear();
        _mutedMembers.Clear();
        _recentTexts.Clear();
        _recentParses.Clear();
        _spamHits.Clear();
        _spamBlockedSenders.Clear();
        _completedParses.Clear();
        _deletedMessages.Clear();
    }

    private async Task ExecuteAsync(ParseTaskKey key, ParseTaskState state, Func<CancellationToken, Task> action)
    {
        ParseTaskLog.EndInitialization($"channel={key.ChannelType}, source_message_id={key.MessageId}");
        try
        {
            using var scope = state.Responses.Enter();
            state.Responses.Token.ThrowIfCancellationRequested();
            await action(state.Responses.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (state.Responses.Token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            var reason = FailureLogDetails.Describe(ex, includeStack: _config.DevelopmentMode);
            ParseTaskLog.Error($"后台解析失败: {reason}");
            ParseTaskLog.Fail($"error={ex.GetType().Name}");
        }
        finally
        {
            try
            {
                await state.Responses.CompleteAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ParseTaskLog.Fail($"error={ex.GetType().Name}");
                throw;
            }
            finally
            {
                ParseTaskLog.Finish(state.Responses.Token.IsCancellationRequested);
                lock (_backgroundTasksLock)
                {
                    if (_parseTasks.TryGetValue(key, out var current) && ReferenceEquals(current, state))
                        _parseTasks.TryRemove(key, out _);
                    if (!_isStopping) _completedParses[key] = new(state.Responses, DateTimeOffset.UtcNow.Add(RecallRetention));
                }
            }
        }
    }

    private void CancelTasks(Func<KeyValuePair<ParseTaskKey, ParseTaskState>, bool> predicate, string reason)
    {
        lock (_backgroundTasksLock)
        {
            foreach (var pair in _parseTasks.Where(predicate).ToArray())
            {
                pair.Value.Responses.Cancel();
                global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 清除解析任务: reason={reason}, channel={pair.Key.ChannelId}, message_id={pair.Key.MessageId}");
            }
        }
    }

    private static string FormatSpamBlockedReason(TimeSpan remaining) =>
        ParseTaskLog.Reason("spam_blocked", $"发送者触发刷屏保护，约 {Math.Ceiling(remaining.TotalSeconds):F0} 秒后解除");

    private string FormatTextDebounceReason(MessageEvent message, TimeSpan remaining) =>
        IsSpamBlocked(message, out var blocked)
            ? FormatSpamBlockedReason(blocked)
            : ParseTaskLog.Reason("cooldown", $"同一文本刚触发解析，约 {Math.Ceiling(remaining.TotalSeconds):F0} 秒后可重试");

    private sealed record ParseTaskState(string SenderId, ParseResponseTracker Responses);
    private sealed record CompletedParse(ParseResponseTracker Responses, DateTimeOffset ExpiresAt);
    private readonly record struct SpamHitState(int Count, long LastTimestamp);

    private readonly record struct ParseTaskKey(string Platform, string InstanceId, ChannelType ChannelType, string ChannelId, string MessageId)
    {
        public static ParseTaskKey From(MessageEvent message) => new(message.Platform.ToLowerInvariant(), message.InstanceId ?? message.SelfId ?? "", message.Channel.Type, message.Channel.Id, message.MessageId);
        public static ParseTaskKey From(MessageDeletedEvent evt) => new(evt.Platform.ToLowerInvariant(), evt.InstanceId ?? evt.SelfId ?? "", evt.Channel.Type, evt.Channel.Id, evt.MessageId);
        public static bool IsSameChannel(ParseTaskKey key, string platform, Channel channel) =>
            string.Equals(key.Platform, platform, StringComparison.OrdinalIgnoreCase)
            && key.ChannelType == channel.Type
            && string.Equals(key.ChannelId, channel.Id, StringComparison.Ordinal);
    }

    private readonly record struct ChannelTaskKey(string Platform, ChannelType ChannelType, string ChannelId)
    {
        public static ChannelTaskKey From(string platform, Channel channel) => new(platform, channel.Type, channel.Id);
    }

    private readonly record struct SenderTaskKey(ChannelTaskKey Channel, string InstanceId, string UserId)
    {
        public static SenderTaskKey From(MessageEvent message) =>
            new(ChannelTaskKey.From(message.Platform, message.Channel), message.InstanceId ?? message.SelfId ?? string.Empty, message.Sender.Id);
    }

    private readonly record struct MemberTaskKey(ChannelTaskKey Channel, string UserId);
    private readonly record struct TextDebounceKey(ChannelTaskKey Channel, string InstanceId, ParseRequestMode Mode, string TextHash);
    private readonly record struct ParseDebounceKey(ChannelTaskKey Channel, string InstanceId, string ProviderId,
        string WorkIdentity, ParseRequestMode Mode);
}
