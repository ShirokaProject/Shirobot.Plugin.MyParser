using System.Text.RegularExpressions;
using MyParser.Provider.BiliBili.Parsing;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.Parsing;

namespace Shirobot.Plugin.MyParser;

internal sealed partial class MessageParseCoordinator(
    IBotContext botContext,
    PluginConfig config,
    ProviderCatalog catalog,
    ParseTaskManager taskManager,
    IProviderHostServices hostServices)
{
    internal const string ParseCommand = "#解析";
    internal const string CommentsCommand = "#评论解析";
    public IReadOnlyList<ProviderCommandDescriptor> ProviderCommands => catalog.CreateCommands();

    public bool ShouldAutoParse(MessageEvent message)
    {
        if (IsOwnMessage(message)) return false;
        // 显式命令不受自动解析开关影响。
        if (TryGetExplicitCommand(message, out _)) return true;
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

        return message.Segments.Any(segment => segment is not TextSegment and not QuoteSegment
            and not MentionSegment and not MentionAllSegment);
    }

    public Task HandleAutoParseAsync(MessageEvent message)
    {
        if (IsOwnMessage(message)) return Task.CompletedTask;
        if (TryGetExplicitCommand(message, out var command))
            return taskManager.QueueAsync(message, cancellationToken => HandleExplicitCommandAsync(message, command, cancellationToken));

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
        return ContainsHttpUrl(plainText)
            ? QueueParse(message, plainText, silentProviderMismatch: true, isAutoParse: true)
            : Task.CompletedTask;
    }

    private static bool IsOwnMessage(MessageEvent message) =>
        !string.IsNullOrWhiteSpace(message.SelfId) && string.Equals(message.Sender.Id, message.SelfId, StringComparison.Ordinal);

    internal readonly record struct ExplicitParseCommand(ParseRequestMode Mode, string Text);

    /// <summary>
    /// 识别 "#解析" / "#评论解析"：命令后带链接，或引用一条消息后只发命令。
    /// 命令需是独立的词（前后为空白或首尾），同时出现两个命令时按完整解析处理。
    /// </summary>
    internal static bool TryParseExplicitCommand(string? text, bool hasQuote, out ExplicitParseCommand command)
    {
        command = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var matches = ExplicitCommandRegex().Matches(text);
        if (matches.Count == 0) return false;
        var mode = matches.All(match => match.Groups["cmd"].Value == CommentsCommand) ? ParseRequestMode.CommentsOnly : ParseRequestMode.Full;
        var remainder = ExplicitCommandRegex().Replace(text, " ").Trim();
        if (remainder.Length == 0 && !hasQuote) return false;
        command = new ExplicitParseCommand(mode, remainder);
        return true;
    }

    [GeneratedRegex(@"(?<=^|\s)(?<cmd>#评论解析|#解析)(?=$|\s)")]
    private static partial Regex ExplicitCommandRegex();

    private static bool TryGetExplicitCommand(MessageEvent message, out ExplicitParseCommand command) =>
        TryParseExplicitCommand(GetPlainText(message), HasQuote(message), out command);

    private static bool HasQuote(MessageEvent message) =>
        message.GetQuote() is { MessageId.Length: > 0 } || message.GetQqReply() is { MessageId.Length: > 0 };

    private async Task HandleExplicitCommandAsync(MessageEvent message, ExplicitParseCommand command, CancellationToken cancellationToken)
    {
        var commandName = command.Mode == ParseRequestMode.CommentsOnly ? CommentsCommand : ParseCommand;
        var text = command.Text;
        // 命令后没带可解析的内容时，改为解析引用的消息。
        if (!CanParse(text) && HasQuote(message))
            text = await ReadQuotedParseTextAsync(message, cancellationToken).ConfigureAwait(false) ?? string.Empty;

        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 收到{commandName}命令: channel={message.Channel.Id}, message_id={message.MessageId}, has_quote={HasQuote(message)}, resolved={!string.IsNullOrWhiteSpace(text)}");
        if (string.IsNullOrWhiteSpace(text))
        {
            if (!taskManager.IsResponseSuppressed(message))
                await ReplyNoticeAsync(message, "未找到解析链接", HasQuote(message)
                    ? "引用的消息里没有找到可解析的链接。"
                    : $"请在 {commandName} 后附上链接，或引用带链接的消息再发送 {commandName}。").ConfigureAwait(false);
            return;
        }

        await DispatchParseAsync(message, text, silentProviderMismatch: false, isAutoParse: false, cancellationToken,
            command.Mode, bypassCooldown: true).ConfigureAwait(false);
    }

    private bool CanParse(string text) =>
        !string.IsNullOrWhiteSpace(text) && catalog.Registry.FindProvider(text, isAutoParse: false, out _) is not null;

    /// <summary>从引用的消息里取可解析的文本：先用回复段自带的内容，不够再通过 QQ 接口读取原消息（含小程序卡片）。</summary>
    private async Task<string?> ReadQuotedParseTextAsync(MessageEvent message, CancellationToken cancellationToken)
    {
        var reply = message.GetQqReply();
        if (reply is not null)
        {
            var embedded = BuildQuotedParseText(reply.Segments);
            if (embedded is not null) return embedded;
        }

        var quotedId = message.GetQuote()?.MessageId ?? reply?.MessageId;
        if (string.IsNullOrWhiteSpace(quotedId) || botContext.GetAdapterExtension<IQMessageApi>() is not { } api) return null;
        var scene = message.Channel.Type == ChannelType.Group ? QMessageScene.Group : QMessageScene.Friend;
        try
        {
            var quoted = await api.GetMessageAsync(scene, message.Channel.Id, quotedId, cancellationToken).ConfigureAwait(false);
            return quoted is null ? null : BuildQuotedParseText(quoted.Segments);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 无法读取引用消息：{ex.GetType().Name}");
            return null;
        }
    }

    private string? BuildQuotedParseText(IReadOnlyList<QIncomingSegment> segments)
    {
        var text = string.Concat(segments.OfType<QIncomingText>().Select(segment => segment.Text)).Trim();
        if (CanParse(text)) return text;

        // B 站小程序卡片走专门的提取；其他卡片取 JSON / XML 里第一个能被解析的链接。
        if (BilibiliLightAppUrlExtractor.ExtractCardUrl(segments) is { } bilibiliUrl) return bilibiliUrl;
        var payloads = segments.Select(segment => segment switch
        {
            QIncomingLightApp app => app.JsonPayload,
            QIncomingXml xml => xml.XmlPayload,
            _ => null,
        }).Where(payload => !string.IsNullOrWhiteSpace(payload));
        foreach (var payload in payloads)
            foreach (Match match in UrlRegex().Matches(payload!.Replace("\\/", "/")))
                if (CanParse(match.Value)) return match.Value;

        return ShareLinkDomains.ExtractSupportedLink(text) ?? (text.Length > 0 && ContainsHttpUrl(text) ? text : null);
    }

    [GeneratedRegex(@"https?://[^\s""'<>\\]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();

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
        CancellationToken cancellationToken,
        ParseRequestMode mode = ParseRequestMode.Full,
        bool bypassCooldown = false)
    {
        if (taskManager.IsResponseSuppressed(message))
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 忽略禁言状态下的解析请求: channel={message.Channel.Id}, sender={message.Sender.Id}, message_id={message.MessageId}");
            return;
        }

        text = await UrlRedirectResolver.ResolveTextAsync(text, cancellationToken, config).ConfigureAwait(false);
        text = catalog.NormalizeParseText(text);
        if (catalog.IsDeferredParseText(text)) return;

        var provider = catalog.Registry.FindProvider(text, isAutoParse, out var parseText);
        if (provider is null)
        {
            if (!silentProviderMismatch)
                await ReplyNoticeAsync(message, "暂不支持该链接", "未找到可处理该链接的解析提供商。",
                    "请检查链接是否完整，或直接打开原链接。").ConfigureAwait(false);
            return;
        }

        if (!catalog.IsProviderEnabled(provider))
        {
            if (!silentProviderMismatch)
                await ReplyNoticeAsync(message, "解析已关闭", $"{provider.Name} 解析已关闭。",
                    "请联系管理员检查插件配置。").ConfigureAwait(false);
            return;
        }

        if (isAutoParse && !catalog.IsAutoParseEnabled(provider)) return;
        if (provider.Id == "youtube" && config.YouTubeAdminOnly && !botContext.IsAdmin(message.Sender.Id)) return;

        var handler = catalog.GetHandler(provider.Id);
        if (handler is null)
        {
            await ReplyNoticeAsync(message, "解析服务不可用", $"{provider.Name} 已识别，但该 provider 未接入消息发送流程。",
                "请联系管理员检查插件配置。").ConfigureAwait(false);
            return;
        }

        // 显式命令（#解析 / #评论解析）是用户主动要求，不受重复作品冷却限制。
        if (!bypassCooldown && taskManager.TryEnterProviderCooldown(message.Platform, message.Channel, provider.Id, parseText, out var workIdentity, out var remaining))
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 冷却期内静默忽略重复作品: platform={message.Platform}, channel={message.Channel.Id}, provider={provider.Id}, work={workIdentity}, remaining_seconds={Math.Ceiling(remaining.TotalSeconds):F0}");
            return;
        }

        if (taskManager.IsResponseSuppressed(message)) return;

        try
        {
            await handler.ParseAndReplyAsync(message, parseText, silentProviderMismatch, cancellationToken, mode).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 解析任务已取消: channel={message.Channel.Id}, message_id={message.MessageId}");
        }
    }

    private Task ReplyNoticeAsync(MessageEvent message, string title, string description, string hint = "") =>
        hostServices.ReplyNoticeAsync(config, message, "MyParser", title, description, hint);

    private static bool ContainsHttpUrl(string? text) =>
        !string.IsNullOrWhiteSpace(text)
        && (text.Contains("https://", StringComparison.OrdinalIgnoreCase)
            || text.Contains("http://", StringComparison.OrdinalIgnoreCase));

    private static string GetPlainText(MessageEvent message) => message.GetPlainText();
}
