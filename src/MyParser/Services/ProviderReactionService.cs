using System.Collections.Concurrent;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

namespace Shirobot.Plugin.MyParser.Services;

internal sealed class ProviderReactionService(IBotContext context)
{
    private static readonly ConcurrentDictionary<string, DateTimeOffset> SentReactions = new(StringComparer.Ordinal);

    private static readonly Lock CacheLock = new();

    public async Task AddAsync(MessageEvent message, string faceId, string platformName)
    {
        if (!TryGetGroupMessage(message, out var groupApi, out var groupId, out var messageSeq)) return;
        var key = $"{message.InstanceId}:{message.Platform}:{groupId}:{messageSeq}:{faceId}";
        lock (CacheLock)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var entry in SentReactions)
                if (entry.Value <= now) SentReactions.TryRemove(entry);
            if (SentReactions.ContainsKey(key)) return;
            // Deduplication need only cover recent messages; never retain the full message history.
            if (SentReactions.Count >= 4096)
                foreach (var entry in SentReactions.OrderBy(entry => entry.Value).Take(SentReactions.Count - 4095)) SentReactions.TryRemove(entry);
            if (!SentReactions.TryAdd(key, now.AddMinutes(10))) return;
        }

        try
        {
            await groupApi.SendMessageReactionAsync(groupId, messageSeq, faceId).ConfigureAwait(false);
            if (!string.Equals(faceId, "351", StringComparison.OrdinalIgnoreCase))
                await RemoveAsync(message, "351", platformName).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SentReactions.TryRemove(key, out _);
            if (IsAlreadyReactedError(ex))
            {
                global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser {platformName} 消息表情已存在，跳过重复贴表情: group_id={groupId}, message_seq={messageSeq}, face={faceId}");
                return;
            }

            BotLog.Warning($"MyParser {platformName} 消息贴表情失败: group_id={groupId}, message_seq={messageSeq}, face={faceId}, error={ex.Message}");
        }
    }

    public async Task RemoveAsync(MessageEvent message, string faceId, string platformName)
    {
        if (!TryGetGroupMessage(message, out var groupApi, out var groupId, out var messageSeq)) return;
        var key = $"{message.InstanceId}:{message.Platform}:{groupId}:{messageSeq}:{faceId}";
        if (!SentReactions.ContainsKey(key)) return;

        try
        {
            await groupApi.SendMessageReactionAsync(groupId, messageSeq, faceId, isAdd: false).ConfigureAwait(false);
            SentReactions.TryRemove(key, out _);
        }
        catch (Exception ex)
        {
            BotLog.Warning($"MyParser {platformName} 消息取消表情失败: group_id={groupId}, message_seq={messageSeq}, face={faceId}, error={ex.Message}");
        }
    }

    public static void ClearCache() => SentReactions.Clear();

    private bool TryGetGroupMessage(MessageEvent message, out IQGroupApi groupApi, out string groupId, out string messageSeq)
    {
        groupApi = null!;
        groupId = string.Empty;
        messageSeq = string.Empty;
        if (message.Channel.Type != ChannelType.Group
            || string.IsNullOrWhiteSpace(message.Channel.Id)
            || string.IsNullOrWhiteSpace(message.MessageId)) return false;

        var api = context.GetAdapterExtension<IQGroupApi>();
        if (api is null || (api.Capabilities & QGroupCapabilities.Reaction) == 0) return false;

        groupApi = api;
        groupId = message.Channel.Id;
        messageSeq = message.MessageId;
        return true;
    }

    private static bool IsAlreadyReactedError(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains("已经设置过", StringComparison.OrdinalIgnoreCase)
                || current.Message.Contains("already", StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }
}
