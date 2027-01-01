using System.Text.RegularExpressions;
using MyParser.Provider.BiliBili.Parsing;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.MessageHandling;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.Services;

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
        if (TryParseCleanLinkCommand(GetPlainText(message), out _) || TryGetExplicitCommand(message, out _)) return true;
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
        if (ShareLinkDomains.ExtractSupportedLink(text) is not null) return true;

        return message.Segments.Any(segment => segment is not TextSegment and not QuoteSegment
            and not MentionSegment and not MentionAllSegment);
    }

    public Task HandleAutoParseAsync(MessageEvent message)
    {
        if (IsOwnMessage(message)) return Task.CompletedTask;
        if (TryParseCleanLinkCommand(GetPlainText(message), out var shareText))
        {
            message.MarkHandled();
            return QueueWithFailureNoticeAsync(message, ParseTaskTrigger.Command,
                token => HandleCleanLinkAsync(message, shareText, token));
        }
        if (TryGetExplicitCommand(message, out var command))
        {
            message.MarkHandled();
            return QueueWithFailureNoticeAsync(message, ParseTaskTrigger.Command, cancellationToken => HandleExplicitCommandAsync(message, command, cancellationToken));
        }

        if (catalog.TryBuildReplyParseText(message, out var replyParseText))
        {
            var replyProvider = catalog.Registry.FindProvider(replyParseText, isAutoParse: false, out _);
            if (!catalog.IsAutoParseEnabled(replyProvider)) return Task.CompletedTask;
            message.MarkHandled();
            return QueueParse(message, replyParseText, silentProviderMismatch: true, isAutoParse: false);
        }

        var normalizedText = catalog.GetStrictAutoParseText(message);
        if (!string.IsNullOrWhiteSpace(normalizedText))
        {
            message.MarkHandled();
            return QueueParse(message, normalizedText, silentProviderMismatch: true, isAutoParse: true);
        }

        if (catalog.Registry.FindProvider(message, out var incomingParseText) is { } incomingProvider
            && !catalog.HasIncomingProviderNormalizer(incomingProvider.Id)
            && !string.IsNullOrWhiteSpace(incomingParseText))
        {
            message.MarkHandled();
            return QueueParse(message, incomingParseText, silentProviderMismatch: true, isAutoParse: true);
        }

        var plainText = GetPlainText(message);
        if (ShareLinkDomains.ExtractSupportedLink(plainText) is null)
            return Task.CompletedTask;
        if (FindDisallowedPlatform(message, plainText, out _) is not null)
            return Task.CompletedTask;

        if (catalog.Registry.FindProvider(plainText, isAutoParse: true, out _) is { } urlProvider
            && catalog.IsAutoParseEnabled(urlProvider))
            message.MarkHandled();
        return QueueParse(message, plainText, silentProviderMismatch: true, isAutoParse: true);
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
        if (HasQuote(message) && !CanParse(text))
            text = await ReadQuotedParseTextAsync(message, cancellationToken).ConfigureAwait(false) ?? string.Empty;

        if (string.IsNullOrWhiteSpace(text))
        {
            LogSkip("quote_link_not_found", "没有找到命令要解析的链接", report: true);
            if (!taskManager.IsResponseSuppressed(message))
                await ReplyNoticeAsync(message, "未找到解析链接", HasQuote(message)
                    ? "引用的消息里没有找到可解析的链接。"
                    : $"请在 {commandName} 后附上链接，或引用带链接的消息再发送 {commandName}。").ConfigureAwait(false);
            return;
        }

        await DispatchParseAsync(message, text, silentProviderMismatch: false, isAutoParse: false, cancellationToken,
            command.Mode, skipTextDebounce: false).ConfigureAwait(false);
    }

    private bool CanParse(string text) =>
        !string.IsNullOrWhiteSpace(text) && catalog.Registry.FindProvider(text, isAutoParse: false, out _) is not null;

    private async Task<string?> ReadQuotedParseTextAsync(MessageEvent message, CancellationToken cancellationToken,
        bool requireSupportedLink = false)
    {
        bool AcceptsText(string? text) => requireSupportedLink
            ? ShareLinkDomains.ExtractSupportedLink(text) is not null
            : CanParse(text ?? string.Empty) || ShareLinkDomains.EnumerateCandidates(text).Any();

        var reply = message.GetQqReply();
        if (reply is not null && BuildQuotedParseText(reply.Segments, requireSupportedLink) is { } embedded) return embedded;

        var quote = message.GetQuote();
        var quotedId = quote?.MessageId ?? reply?.MessageId;
        if (string.IsNullOrWhiteSpace(quotedId)) return null;
        try
        {
            var quoted = message.InstanceId is { Length: > 0 } instance
                ? await botContext.Message.GetMessageAsync(new MessageReference(instance, message.Channel, quotedId), cancellationToken).ConfigureAwait(false)
                : await botContext.Message.GetMessageAsync(message.Channel, quotedId, cancellationToken).ConfigureAwait(false);
            if (quoted is not null)
            {
                var plain = GetPlainText(quoted);
                if (AcceptsText(plain)) return plain;
                var segments = quoted.Raw is QIncomingMessage qq ? qq.Segments
                    : quoted.Segments.OfType<RawSegment>().Select(segment => segment.Payload).OfType<QIncomingSegment>().ToArray();
                if (BuildQuotedParseText(segments, requireSupportedLink) is { } card) return card;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            DiagnosticLog.Warning($"读取引用消息失败: {FailureLogDetails.Describe(ex, includeStack: config.DevelopmentMode)}");
        }

        if (botContext.GetAdapterExtension<IQMessageApi>() is { } api)
        {
            var scene = message.Channel.Type == ChannelType.Group ? QMessageScene.Group : QMessageScene.Friend;
            try
            {
                var quoted = await api.GetMessageAsync(scene, message.Channel.Id, quotedId, cancellationToken).ConfigureAwait(false);
                if (quoted is not null && BuildQuotedParseText(quoted.Segments, requireSupportedLink) is { } found) return found;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
            {
                DiagnosticLog.Warning($"读取 QQ 引用消息失败: {FailureLogDetails.Describe(ex, includeStack: config.DevelopmentMode)}");
            }
        }

        return AcceptsText(quote?.Preview) ? quote?.Preview : null;
    }

    private string? BuildQuotedParseText(IReadOnlyList<QIncomingSegment> segments, bool requireSupportedLink)
    {
        var text = string.Concat(segments.OfType<QIncomingText>().Select(segment => segment.Text)).Trim();
        if (requireSupportedLink ? ShareLinkDomains.ExtractSupportedLink(text) is not null : CanParse(text)) return text;

        // B 站小程序卡片走专门的提取；其他卡片取 JSON / XML 里第一个能被解析的链接。
        if (BilibiliLightAppUrlExtractor.ExtractCardUrl(segments) is { } bilibiliUrl) return bilibiliUrl;
        if (EnumerateQuotedCardUrls(segments).FirstOrDefault(url => requireSupportedLink
                ? ShareLinkDomains.ExtractSupportedLink(url) is not null
                : CanParse(url)) is { } card) return card;

        return ShareLinkDomains.ExtractSupportedLink(text)
            ?? (!requireSupportedLink && text.Length > 0 && ShareLinkDomains.EnumerateCandidates(text).Any() ? text : null);
    }

    private static IEnumerable<string> EnumerateQuotedCardUrls(IEnumerable<QIncomingSegment> segments)
    {
        foreach (var segment in segments)
        {
            var payload = segment switch
            {
                QIncomingLightApp app => app.JsonPayload,
                QIncomingXml xml => xml.XmlPayload,
                _ => null,
            };
            foreach (var link in ShareLinkDomains.EnumerateLinks(System.Net.WebUtility.HtmlDecode(payload)))
                yield return link.AbsoluteUri;
        }
    }

    public bool IsProviderCommand(MessageEvent message, ProviderCommandDescriptor descriptor) =>
        IsProviderCommand(GetPlainText(message).TrimStart(), descriptor);

    public static bool IsProviderCommand(string text, ProviderCommandDescriptor descriptor)
    {
        if (!text.StartsWith(descriptor.Command, StringComparison.OrdinalIgnoreCase)) return false;
        return text.Length == descriptor.Command.Length || char.IsWhiteSpace(text[descriptor.Command.Length]);
    }

    public Task HandleProviderCommandAsync(MessageEvent message, ProviderCommandDescriptor descriptor)
    {
        message.MarkHandled();
        return QueueWithFailureNoticeAsync(message, ParseTaskTrigger.ProviderCommand, _ =>
        {
            ParseTaskLog.Stage(ParseTaskStage.Parsing, descriptor.Command);
            return descriptor.HandleAsync(message);
        });
    }

    public Task HandleArticleImageReplyAsync(MessageEvent message, ArticleImageReplies replies) =>
        QueueWithFailureNoticeAsync(message, ParseTaskTrigger.ArticleImageReply, token => replies.HandleAsync(message, token));

    public Task HandleReplyPreviewAsync(MessageEvent message, string text) =>
        QueueParse(message, text, silentProviderMismatch: true, isAutoParse: false);

    public Task HandleMessageDeletedAsync(MessageDeletedEvent evt) => taskManager.HandleMessageDeletedAsync(evt);
    public Task HandleGroupMuteAsync(PlatformEvent evt) => taskManager.HandleGroupMuteAsync(evt);
    public Task HandleGroupWholeMuteAsync(PlatformEvent evt) => taskManager.HandleGroupWholeMuteAsync(evt);

    public Task StopAsync() => taskManager.StopAsync();

    private Task QueueParse(MessageEvent message, string text, bool silentProviderMismatch, bool isAutoParse) =>
        QueueWithFailureNoticeAsync(message, isAutoParse ? ParseTaskTrigger.Auto : ParseTaskTrigger.Reply, cancellationToken =>
            DispatchParseAsync(message, text, silentProviderMismatch, isAutoParse, cancellationToken, skipTextDebounce: true),
            debounceText: text, debounceMode: ParseRequestMode.Full);

    private Task QueueWithFailureNoticeAsync(MessageEvent message, ParseTaskTrigger trigger, Func<CancellationToken, Task> parse,
        string? debounceText = null, ParseRequestMode debounceMode = ParseRequestMode.Full) =>
        taskManager.QueueAsync(message, trigger, async cancellationToken =>
        {
            try
            {
                await parse(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && !taskManager.IsResponseSuppressed(message))
            {
                await hostServices.ReportFailureAsync(config, message, "MyParser", ProviderFailureKind.Unexpected,
                    ex, "stage=task").ConfigureAwait(false);
            }
        }, debounceText, debounceMode);

    private async Task DispatchParseAsync(
        MessageEvent message,
        string text,
        bool silentProviderMismatch,
        bool isAutoParse,
        CancellationToken cancellationToken,
        ParseRequestMode mode = ParseRequestMode.Full,
        bool skipTextDebounce = false)
    {
        if (taskManager.IsResponseSuppressed(message))
        {
            LogSkip("muted", "当前处于禁言状态");
            return;
        }
        if (taskManager.IsSpamBlocked(message, out var blockedRemaining))
        {
            LogSkip("spam_blocked", $"发送者触发刷屏保护，约 {Math.Ceiling(blockedRemaining.TotalSeconds):F0} 秒后解除");
            return;
        }
        if (!skipTextDebounce && taskManager.IsDuplicateText(message, text, mode, out var textRemaining))
        {
            LogDebounceSkip(message, textRemaining, "同一文本刚触发解析");
            return;
        }

        if (await RejectDisallowedPlatformAsync(message, text, silentProviderMismatch).ConfigureAwait(false))
            return;

        using (ParseTaskLog.BeginStage(ParseTaskStage.Parsing))
            text = await UrlRedirectResolver.ResolveTextAsync(text, cancellationToken, config).ConfigureAwait(false);
        text = catalog.NormalizeParseText(text);
        if (catalog.IsDeferredParseText(text))
        {
            LogSkip("deferred_link", "此类链接不会立即解析");
            return;
        }

        var provider = catalog.Registry.FindProvider(text, isAutoParse, out var parseText);
        if (provider is null)
        {
            LogSkip("provider_not_found", "没有找到能识别这条链接的解析平台", report: !silentProviderMismatch);
            if (!silentProviderMismatch)
                await ReplyNoticeAsync(message, "暂不支持该链接", "未找到可处理该链接的解析提供商。",
                    "请检查链接是否完整，或直接打开原链接。").ConfigureAwait(false);
            return;
        }

        if (!catalog.IsProviderEnabled(provider))
        {
            LogSkip("provider_disabled", $"{provider.Name} 的解析已关闭", provider.Id, report: !silentProviderMismatch);
            if (!silentProviderMismatch)
                await ReplyNoticeAsync(message, "解析已关闭", $"{provider.Name} 解析已关闭。",
                    "请联系管理员检查插件配置。").ConfigureAwait(false);
            return;
        }

        if (isAutoParse && !catalog.IsAutoParseEnabled(provider))
        {
            LogSkip("auto_parse_disabled", $"{provider.Name} 的自动解析已关闭", provider.Id);
            return;
        }
        if (provider.Id == "youtube" && config.YouTubeAdminOnly && !botContext.IsAdmin(message.Sender.Id))
        {
            LogSkip("admin_only", "只有管理员可以触发 YouTube 解析", provider.Id, report: !silentProviderMismatch);
            if (!silentProviderMismatch)
                await ReplyNoticeAsync(message, "无权处理", "仅管理员可触发 YouTube 链接处理。",
                    "请联系管理员检查插件配置。").ConfigureAwait(false);
            return;
        }

        var handler = catalog.GetHandler(provider.Id);
        if (handler is null)
        {
            var reason = ParseTaskLog.Reason("handler_unavailable", "已识别平台，但解析服务未接入消息发送流程");
            ParseTaskLog.Warning($"无法开始解析: stage=identify, provider={provider.Id}, {reason}");
            await ReplyNoticeAsync(message, "解析服务不可用", $"{provider.Name} 已识别，但该 provider 未接入消息发送流程。",
                "请联系管理员检查插件配置。").ConfigureAwait(false);
            return;
        }

        if (taskManager.IsResponseSuppressed(message))
        {
            LogSkip("muted", "当前处于禁言状态", provider.Id);
            return;
        }

        if (taskManager.IsDuplicateParse(message, provider.Id, parseText, mode, out var remaining))
        {
            LogDebounceSkip(message, remaining, "同一作品刚触发解析", provider.Id);
            return;
        }

        await handler.ParseAndReplyAsync(message, parseText, silentProviderMismatch, cancellationToken, mode).ConfigureAwait(false);
    }

    private void LogDebounceSkip(MessageEvent message, TimeSpan remaining, string label, string? provider = null)
    {
        if (taskManager.IsSpamBlocked(message, out var blocked))
            LogSkip("spam_blocked", $"发送者触发刷屏保护，约 {Math.Ceiling(blocked.TotalSeconds):F0} 秒后解除", provider);
        else
            LogSkip("cooldown", $"{label}，约 {Math.Ceiling(remaining.TotalSeconds):F0} 秒后可重试", provider);
    }

    private void LogSkip(string code, string description, string? provider = null, bool report = false)
    {
        var reason = $"provider={provider ?? "unknown"}, {ParseTaskLog.Reason(code, description)}";
        if (ParseTaskLog.HasTask) ParseTaskLog.Skip(reason);
        else if (report || config.DevelopmentMode) ParseTaskLog.Info($"跳过解析: {reason}");
    }

    private async Task<bool> RejectDisallowedPlatformAsync(MessageEvent message, string text, bool silent)
    {
        if (FindDisallowedPlatform(message, text, out var isAdminOnly) is not { } platform) return false;
        var code = isAdminOnly ? "admin_only" : "provider_disabled";
        var description = isAdminOnly
            ? "只有管理员可以触发 YouTube 处理"
            : $"{platform} 未启用或未完成二次确认";
        LogSkip(code, description, platform.ToString().ToLowerInvariant(), report: !silent);
        if (!silent)
            await ReplyNoticeAsync(message, isAdminOnly ? "无权处理" : "解析已关闭",
                isAdminOnly ? "仅管理员可触发 YouTube 链接处理。" : $"{platform} 未启用或未完成二次确认。",
                "请联系管理员检查插件配置。").ConfigureAwait(false);
        return true;
    }

    private SharePlatform? FindDisallowedPlatform(MessageEvent message, string text, out bool isAdminOnly)
    {
        isAdminOnly = false;
        foreach (var uri in ShareLinkDomains.EnumerateLinks(text))
        {
            if (ShareLinkDomains.FindPlatform(uri.IdnHost) is not { } platform) continue;
            if (!config.IsPlatformEnabled(platform))
            {
                isAdminOnly = false;
                return platform;
            }
            if (platform == SharePlatform.YouTube && config.YouTubeAdminOnly && !botContext.IsAdmin(message.Sender.Id))
            {
                isAdminOnly = true;
                return platform;
            }
        }
        return null;
    }

    private Task ReplyNoticeAsync(MessageEvent message, string title, string description, string hint = "") =>
        hostServices.ReplyNoticeAsync(config, message, "MyParser", title, description, hint);


    private static string GetPlainText(MessageEvent message) => message.GetPlainText();
}
