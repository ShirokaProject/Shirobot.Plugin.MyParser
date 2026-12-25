using System.Collections.Concurrent;
using System.Diagnostics;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Models;
using Shirobot.Plugin.MyParser.Services;

namespace Shirobot.Plugin.MyParser;

internal sealed class ParseTaskManager
{
    private static readonly TimeSpan ProviderWorkCooldown = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RecallRetention = TimeSpan.FromHours(6);
    private const int RecallCapacity = 4096;
    private readonly ConcurrentDictionary<ParseTaskKey, ParseTaskState> _parseTasks = new();
    private readonly ConcurrentDictionary<ParseTaskKey, CompletedParse> _completedParses = new();
    private readonly ConcurrentDictionary<ParseTaskKey, DateTimeOffset> _deletedMessages = new();
    private readonly ConcurrentDictionary<ChannelTaskKey, DateTimeOffset> _mutedChannels = new();
    private readonly ConcurrentDictionary<ChannelTaskKey, byte> _wholeMutedChannels = new();
    private readonly ConcurrentDictionary<MemberTaskKey, DateTimeOffset> _mutedMembers = new();
    private readonly ConcurrentDictionary<ProviderCooldownKey, DateTimeOffset> _providerCooldowns = new();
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
        Prune(_providerCooldowns, now);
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

    public bool TryEnterProviderCooldown(string platform, Channel channel, string providerId, string parseText, out string workIdentity, out TimeSpan remaining)
    {
        var key = new ProviderCooldownKey(ChannelTaskKey.From(platform, channel), providerId, ProviderWorkIdentity.Normalize(providerId, parseText));
        workIdentity = key.WorkIdentity;
        while (true)
        {
            var now = DateTimeOffset.UtcNow;
            if (_providerCooldowns.TryGetValue(key, out var expiresAt))
            {
                if (expiresAt > now)
                {
                    remaining = expiresAt - now;
                    return true;
                }
                if (_providerCooldowns.TryUpdate(key, now.Add(ProviderWorkCooldown), expiresAt))
                {
                    remaining = TimeSpan.Zero;
                    return false;
                }
                continue;
            }

            if (_providerCooldowns.TryAdd(key, now.Add(ProviderWorkCooldown)))
            {
                remaining = TimeSpan.Zero;
                return false;
            }
        }
    }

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

    public Task QueueAsync(MessageEvent message, string trigger, Func<CancellationToken, Task> action)
    {
        using var logScope = new ParseTaskLog(message.Platform, trigger);
        ParseTaskKey key = ParseTaskKey.From(message);
        ParseTaskState state;
        Task task;
        lock (_backgroundTasksLock)
        {
            if (_isStopping) return Task.CompletedTask;
            if (_deletedMessages.ContainsKey(key) || _completedParses.ContainsKey(key)) return Task.CompletedTask;
            var limit = Math.Clamp(_config.MaxPendingParseTasks, 1, 4096);
            if (_backgroundTasks.Count >= limit)
            {
                var reason = ParseTaskLog.Reason("queue_full", $"待处理任务已满（{_backgroundTasks.Count}/{limit}）");
                ParseTaskLog.Warning($"跳过解析: stage=queue, {reason}");
                return Task.CompletedTask;
            }
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(MyParserRuntime.BackgroundCancellationToken);
            state = new ParseTaskState(message.Sender.Id, new ParseResponseTracker(message, cancellation));
            if (!_parseTasks.TryAdd(key, state))
            {
                cancellation.Dispose();
                return Task.CompletedTask;
            }

            if (IsResponseSuppressed(message))
            {
                if (_config.LogParseSkipReasons || _config.DevelopmentMode)
                    ParseTaskLog.Info($"跳过解析: stage=queue, {ParseTaskLog.Reason("muted", "当前处于禁言状态")}");
                _parseTasks.TryRemove(key, out _);
                cancellation.Cancel();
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
                ParseTaskLog.Error($"后台解析失败: stage=task, {FailureLogDetails.Describe(exception, includeStack: true)}");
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
        _providerCooldowns.Clear();
        _completedParses.Clear();
        _deletedMessages.Clear();
    }

    private async Task ExecuteAsync(ParseTaskKey key, ParseTaskState state, Func<CancellationToken, Task> action)
    {
        var timer = Stopwatch.StartNew();
        try
        {
            using var scope = state.Responses.Enter();
            state.Responses.Token.ThrowIfCancellationRequested();
            await action(state.Responses.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (state.Responses.Token.IsCancellationRequested)
        {
            ParseTaskLog.Info($"解析任务已取消: elapsed_ms={timer.ElapsedMilliseconds}");
        }
        finally
        {
            await state.Responses.CompleteAsync().ConfigureAwait(false);
            lock (_backgroundTasksLock)
            {
                if (_parseTasks.TryGetValue(key, out var current) && ReferenceEquals(current, state))
                    _parseTasks.TryRemove(key, out _);
                if (!_isStopping) _completedParses[key] = new(state.Responses, DateTimeOffset.UtcNow.Add(RecallRetention));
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

    private sealed record ParseTaskState(string SenderId, ParseResponseTracker Responses);
    private sealed record CompletedParse(ParseResponseTracker Responses, DateTimeOffset ExpiresAt);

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

    private readonly record struct MemberTaskKey(ChannelTaskKey Channel, string UserId);
    private readonly record struct ProviderCooldownKey(ChannelTaskKey Channel, string ProviderId, string WorkIdentity);
}
