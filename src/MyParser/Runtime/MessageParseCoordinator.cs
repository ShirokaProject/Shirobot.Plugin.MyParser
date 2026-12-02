using MyParser.Provider.BiliBili.Parsing;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.Parsing;

namespace Shirobot.Plugin.MyParser;

internal sealed class MessageParseCoordinator(
    IBotContext botContext,
    PluginConfig config,
    ProviderCatalog catalog,
    ParseTaskManager taskManager)
{
    public IReadOnlyList<ProviderCommandDescriptor> ProviderCommands => catalog.CreateCommands();

    public bool ShouldAutoParse(MessageEvent message)
    {
        if (!catalog.HasAnyAutoParseProviderEnabled()) return false;
        if (catalog.TryBuildReplyParseText(message, out _)) return true;

        var text = GetPlainText(message);
        if (!string.IsNullOrWhiteSpace(text))
        {
            var trimmed = text.TrimStart();
            if (catalog.IsPluginResultMessage(trimmed)
                || catalog.IsDeferredParseText(trimmed)
                || ProviderCommands.Any(command => IsProviderCommand(trimmed, command)))
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(catalog.GetStrictAutoParseText(message))) return true;
        if (catalog.Registry.FindProvider(message, out var incomingText) is { } incomingProvider
            && !string.IsNullOrWhiteSpace(incomingText)
            && catalog.IsAutoParseEnabled(incomingProvider))
            return true;
        if (ContainsHttpUrl(text)) return true;
        if (ShareLinkDomains.ExtractSupportedLink(text) is not null) return true;
        if (CanReadQuotedBilibiliCard(message, text)) return true;

        return message.Segments.Any(segment => segment is not TextSegment and not QuoteSegment
            and not MentionSegment and not MentionAllSegment);
    }

    public Task HandleAutoParseAsync(MessageEvent message)
    {
        if (catalog.TryBuildReplyParseText(message, out var replyParseText))
        {
            var replyProvider = catalog.Registry.FindProvider(replyParseText, isAutoParse: false, out _);
            if (!catalog.IsAutoParseEnabled(replyProvider)) return Task.CompletedTask;
            return QueueParse(message, replyParseText, silentProviderMismatch: true, isAutoParse: false);
        }

        var normalizedText = catalog.GetStrictAutoParseText(message);
        if (!string.IsNullOrWhiteSpace(normalizedText))
        {
            return QueueParse(message, normalizedText, silentProviderMismatch: true, isAutoParse: true);
        }

        if (catalog.Registry.FindProvider(message, out var incomingParseText) is { } incomingProvider
            && !catalog.HasIncomingProviderNormalizer(incomingProvider.Id)
            && !string.IsNullOrWhiteSpace(incomingParseText))
        {
            return QueueParse(message, incomingParseText, silentProviderMismatch: true, isAutoParse: true);
        }

        var plainText = GetPlainText(message);
        if (ShareLinkDomains.ExtractSupportedLink(plainText) is { } supportedLink && !ContainsHttpUrl(plainText))
            return QueueParse(message, supportedLink, silentProviderMismatch: true, isAutoParse: true);
        if (ContainsHttpUrl(plainText))
        {
            return QueueParse(message, plainText, silentProviderMismatch: true, isAutoParse: true);
        }

        return CanReadQuotedBilibiliCard(message, plainText)
            ? taskManager.QueueAsync(message, cancellationToken => ParseQuotedBilibiliCardAsync(message, cancellationToken))
            : Task.CompletedTask;
    }

    // A quote by itself is not a request to parse the original card again.
    private bool CanReadQuotedBilibiliCard(MessageEvent message, string text) =>
        string.Equals(text.Trim(), "#解析", StringComparison.Ordinal)
        && config.AutoParseBilibiliLinks
        && message.Channel.Type == ChannelType.Group
        && message.GetQuote() is { MessageId.Length: > 0 }
        && botContext.GetAdapterExtension<IQMessageApi>() is not null;

    private async Task ParseQuotedBilibiliCardAsync(MessageEvent message, CancellationToken cancellationToken)
    {
        if (taskManager.IsResponseSuppressed(message)
            || message.GetQuote() is not { MessageId.Length: > 0 } quote
            || botContext.GetAdapterExtension<IQMessageApi>() is not { } api)
            return;

        QIncomingMessage? quoted;
        try
        {
            quoted = await api.GetMessageAsync(QMessageScene.Group, message.Channel.Id, quote.MessageId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 无法读取引用消息：{ex.GetType().Name}");
            return;
        }

        if (quoted is not null && BilibiliLightAppUrlExtractor.ExtractCardUrl(quoted) is { } url)
            await DispatchParseAsync(message, url, silentProviderMismatch: true, isAutoParse: true, cancellationToken)
                .ConfigureAwait(false);
    }

    public bool IsProviderCommand(MessageEvent message, ProviderCommandDescriptor descriptor) =>
        IsProviderCommand(GetPlainText(message).TrimStart(), descriptor);

    public static bool IsProviderCommand(string text, ProviderCommandDescriptor descriptor)
    {
        if (!text.StartsWith(descriptor.Command, StringComparison.OrdinalIgnoreCase)) return false;
        return text.Length == descriptor.Command.Length || char.IsWhiteSpace(text[descriptor.Command.Length]);
    }

    public async Task HandleProviderCommandAsync(MessageEvent message, ProviderCommandDescriptor descriptor)
    {
        await descriptor.HandleAsync(message).ConfigureAwait(false);
    }

    public Task HandleReplyPreviewAsync(MessageEvent message, string text) =>
        QueueParse(message, text, silentProviderMismatch: true, isAutoParse: false);

    public Task HandleMessageDeletedAsync(MessageDeletedEvent evt) => taskManager.HandleMessageDeletedAsync(evt);
    public Task HandleGroupMuteAsync(PlatformEvent evt) => taskManager.HandleGroupMuteAsync(evt);
    public Task HandleGroupWholeMuteAsync(PlatformEvent evt) => taskManager.HandleGroupWholeMuteAsync(evt);

    public Task StopAsync() => taskManager.StopAsync();

    private Task QueueParse(MessageEvent message, string text, bool silentProviderMismatch, bool isAutoParse) =>
        taskManager.QueueAsync(message, cancellationToken =>
            DispatchParseAsync(message, text, silentProviderMismatch, isAutoParse, cancellationToken));

    private async Task DispatchParseAsync(
        MessageEvent message,
        string text,
        bool silentProviderMismatch,
        bool isAutoParse,
        CancellationToken cancellationToken)
    {
        if (taskManager.IsResponseSuppressed(message))
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 忽略禁言状态下的解析请求: channel={message.Channel.Id}, sender={message.Sender.Id}, message_id={message.MessageId}");
            return;
        }

        text = await UrlRedirectResolver.ResolveTextAsync(text, cancellationToken).ConfigureAwait(false);
        text = catalog.NormalizeParseText(text);
        if (catalog.IsDeferredParseText(text)) return;

        var provider = catalog.Registry.FindProvider(text, isAutoParse, out var parseText);
        if (provider is null)
        {
            if (!silentProviderMismatch)
                await botContext.Message.ReplyAsync(message, "未找到可处理该链接的解析提供商。").ConfigureAwait(false);
            return;
        }

        if (!catalog.IsProviderEnabled(provider))
        {
            if (!silentProviderMismatch)
                await botContext.Message.ReplyAsync(message, $"{provider.Name} 解析已关闭。").ConfigureAwait(false);
            return;
        }

        if (isAutoParse && !catalog.IsAutoParseEnabled(provider)) return;
        if (provider.Id == "youtube" && config.YouTubeAdminOnly && !botContext.IsAdmin(message.Sender.Id)) return;

        var handler = catalog.GetHandler(provider.Id);
        if (handler is null)
        {
            await botContext.Message.ReplyAsync(message, $"{provider.Name} 已识别，但该 provider 未接入消息发送流程。").ConfigureAwait(false);
            return;
        }

        if (taskManager.TryEnterProviderCooldown(message.Platform, message.Channel, provider.Id, parseText, out var workIdentity, out var remaining))
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 冷却期内静默忽略重复作品: platform={message.Platform}, channel={message.Channel.Id}, provider={provider.Id}, work={workIdentity}, remaining_seconds={Math.Ceiling(remaining.TotalSeconds):F0}");
            return;
        }

        if (taskManager.IsResponseSuppressed(message)) return;

        try
        {
            await handler.ParseAndReplyAsync(message, parseText, silentProviderMismatch, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 解析任务已取消: channel={message.Channel.Id}, message_id={message.MessageId}");
        }
    }

    private static bool ContainsHttpUrl(string? text) =>
        !string.IsNullOrWhiteSpace(text)
        && (text.Contains("https://", StringComparison.OrdinalIgnoreCase)
            || text.Contains("http://", StringComparison.OrdinalIgnoreCase));

    private static string GetPlainText(MessageEvent message) => message.GetPlainText();
}
