using Avalonia.Media.Imaging;
using Shirobot.Plugin.MyParser.CardRendering;
using Shirobot.Plugin.MyParser.Services;
using Shirobot.Plugin.MyParser.Sdk;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

namespace Shirobot.Plugin.MyParser.MessageHandling;

/// <summary>查询会话的消息能力；老适配器或没有实例 ID 时返回 null，表示未知。</summary>
internal static class MessageCapabilityProbe
{
    public static MessageCapabilities? Get(IMessageContext? messages, MessageEvent message)
    {
        if (messages is null || string.IsNullOrWhiteSpace(message.InstanceId)) return null;
        // 能力查询只用来挑发送方式，适配器查不到或报错时按「未知」处理，不影响投递。
        try { return messages.GetMessageCapabilities(new ChannelReference(message.InstanceId, message.Channel)); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }
}

/// <summary>一次「聊天记录」投递最终走的是哪一级。</summary>
internal enum ForwardDeliveryLevel
{
    /// <summary>未投递任何内容。</summary>
    Nothing,
    /// <summary>1. QQ 合并转发。</summary>
    Forward,
    /// <summary>2. 一条消息带多个媒体（Telegram 相册、Discord 多附件）。</summary>
    MediaGroups,
    /// <summary>3. 拼成一张长图。</summary>
    LongImage,
    /// <summary>4. 回复「原图」后获取。</summary>
    OnReply,
}

/// <summary>要按聊天记录发出去的一组内容。</summary>
internal sealed record ForwardPackage(IReadOnlyList<OutgoingForwardedMessage> Nodes, string Title)
{
    /// <summary>合并转发外层预览（最多 4 行）、底部摘要、消息列表里的提示文字。</summary>
    public IReadOnlyList<string>? Preview { get; init; }
    public string? Summary { get; init; }
    public string? Prompt { get; init; }

    public string ProviderId { get; init; } = "myparser";
    public string MediaId { get; init; } = "forward";
    /// <summary>通用长图的配色；null 用中性灰。</summary>
    public MediaCardPlatform? Platform { get; init; }

    /// <summary>第 3 级自定义长图；null 时用通用长图拼接全部节点。</summary>
    public Func<bool, CancellationToken, Task<IReadOnlyList<string>>>? RenderLongImagesAsync { get; init; }

    /// <summary>第 4 级回复哪条消息触发（例如刚发出的卡片）；null 时先发一条提示文字作为锚点。</summary>
    public string? ReplyAnchorMessageId { get; init; }

    public bool ReplyOnDemand { get; init; }
}

/// <summary>
/// 多平台聊天记录兜底发送。按顺序尝试：
/// 合并转发 → 一条多媒体消息 → 长图预览 → 按需获取。
/// </summary>
internal sealed class ForwardFallbackSender(
    IMessageContext? messages,
    IProviderHostServices host,
    ReplyDownloadSubscriptions replies,
    Func<bool> hasNativeQqMessages)
{
    public const string ReplyKeyword = "原图";
    private static readonly TimeSpan ReplyLifetime = ReplyDownloadSubscriptions.Lifetime;
    public Task<ForwardDeliveryLevel> SendAsync(MessageEvent message, ForwardPackage package, CancellationToken cancellationToken) =>
        SendCoreAsync(message, package, allowPreview: true, cancellationToken);

    public Task<ForwardDeliveryLevel> SendOriginalsAsync(MessageEvent message, ForwardPackage package, CancellationToken cancellationToken) =>
        SendCoreAsync(message, package, allowPreview: false, cancellationToken);

    private async Task<ForwardDeliveryLevel> SendCoreAsync(MessageEvent message, ForwardPackage package, bool allowPreview, CancellationToken cancellationToken)
    {
        var nodes = package.Nodes.Where(node => node.Segments.Count > 0).ToArray();
        if (nodes.Length == 0) return ForwardDeliveryLevel.Nothing;
        package = package with { Nodes = nodes };
        var capabilities = GetCapabilities(message);

        cancellationToken.ThrowIfCancellationRequested();
        if (CanSendForward(message, capabilities, nodes.Length)
            && await TrySendForwardAsync(message, package).ConfigureAwait(false) is not null)
            return Log(package, ForwardDeliveryLevel.Forward);

        cancellationToken.ThrowIfCancellationRequested();
        if (package.RenderLongImagesAsync is not null)
        {
            var article = await TrySendLongImageAsync(message, package, cancellationToken).ConfigureAwait(false);
            return Log(package, article is null ? ForwardDeliveryLevel.Nothing : ForwardDeliveryLevel.LongImage);
        }

        if (await TrySendMediaGroupAsync(message, package, capabilities).ConfigureAwait(false))
            return Log(package, ForwardDeliveryLevel.MediaGroups);
        if (!allowPreview) return Log(package, ForwardDeliveryLevel.Nothing);

        cancellationToken.ThrowIfCancellationRequested();
        if (capabilities is null || capabilities.NativeFeatures.HasFlag(MessageFeatures.Image))
        {
            var sent = await TrySendLongImageAsync(message, package, cancellationToken).ConfigureAwait(false);
            if (sent is not null)
            {
                // 长图画不了视频；有视频时在长图上挂「回复 原图」，需要的人再取完整内容。
                if (messages is not null && package.ReplyOnDemand && HasVideo(package))
                    RegisterOnReply(message, sent, package);
                return Log(package, ForwardDeliveryLevel.LongImage);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!package.ReplyOnDemand || messages is null)
            return Log(package, ForwardDeliveryLevel.Nothing);

        var anchor = package.ReplyAnchorMessageId;
        if (string.IsNullOrWhiteSpace(anchor))
        {
            var hint = await host.SendSegmentsAsync(message,
                [new TextSegment($"{package.Title}：共 {nodes.Length} 项内容，回复本消息「{ReplyKeyword}」获取。")]).ConfigureAwait(false);
            anchor = GetConfirmedMessageId(hint);
        }
        if (string.IsNullOrWhiteSpace(anchor)) return Log(package, ForwardDeliveryLevel.Nothing);
        RegisterOnReply(message, anchor, package);
        return Log(package, ForwardDeliveryLevel.OnReply);
    }

    public bool UseArticlePreview(MessageEvent message, IReadOnlyList<MediaContentBlock> content) =>
        !CanSendForward(message, GetCapabilities(message), content.Count)
        || content.Sum(block => (long)(block.Text?.Length ?? 0) + (block.Caption?.Length ?? 0)) > MediaDeliveryLimits.MaxPreviewTextLength;

    private MessageCapabilities? GetCapabilities(MessageEvent message) => MessageCapabilityProbe.Get(messages, message);

    /// <summary>QQ 合并转发走 Raw 段；能力未知（老适配器）时只要是 QQ 就先试一次。</summary>
    private bool CanSendForward(MessageEvent message, MessageCapabilities? capabilities, int nodeCount) =>
        messages is not null && nodeCount <= MediaDeliveryLimits.MaxForwardNodes
        && string.Equals(message.Platform, "qq", StringComparison.OrdinalIgnoreCase)
        && (capabilities is null || capabilities.NativeFeatures.HasFlag(MessageFeatures.Raw));

    private bool CanForwardArticlePages(MessageEvent message)
    {
        if (message.Channel.Type != ChannelType.Group || string.IsNullOrWhiteSpace(message.SelfId)
            || !string.Equals(message.Platform, "qq", StringComparison.OrdinalIgnoreCase))
            return false;

        // The Lagrange adapter exposes native QQ messages without advertising SDK message features.
        var features = GetCapabilities(message)?.NativeFeatures ?? MessageFeatures.None;
        return features.HasFlag(MessageFeatures.Raw) || features == MessageFeatures.None && hasNativeQqMessages();
    }

    private async Task<string?> TrySendForwardAsync(MessageEvent message, ForwardPackage package)
    {
        try
        {
            var preview = package.Preview ?? package.Nodes.Take(4).Select(PreviewLine).ToArray();
            var forward = new ForwardOutgoingSegment(package.Nodes, package.Title, preview,
                package.Summary ?? $"共 {package.Nodes.Count} 条", package.Prompt ?? package.Title);
            var sent = await host.SendSegmentsAsync(message, [ForwardMessageMapper.ToRawSegment(forward)]).ConfigureAwait(false);
            if (GetConfirmedMessageId(sent) is { } id) return id;
            BotLog.Warning($"MyParser 合并转发失败，改用兜底: media_id={package.MediaId}, error={sent.ErrorMessage}");
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            BotLog.Warning($"MyParser 合并转发失败，改用兜底: media_id={package.MediaId}, error={ex.Message}");
        }
        return null;
    }

    private async Task<bool> TrySendMediaGroupAsync(MessageEvent message, ForwardPackage package, MessageCapabilities? capabilities)
    {
        var segments = package.Nodes.SelectMany(node => node.Segments).ToArray();
        var media = segments.OfType<ResourceSegment>().ToArray();
        var maxMedia = Math.Min(capabilities?.MaxMediaSegments ?? 1, MediaDeliveryLimits.MaxForwardNodes);
        if (media.Length > maxMedia || segments.Any(segment => segment is not (TextSegment or ImageSegment or VideoSegment))
            || capabilities is not null && media.Any(segment => !capabilities.NativeFeatures.HasFlag(
                segment is ImageSegment ? MessageFeatures.Image : MessageFeatures.Video)))
            return false;

        var maxText = Math.Min(capabilities?.MaxTextLength ?? MediaDeliveryLimits.MaxPreviewTextLength,
            MediaDeliveryLimits.MaxPreviewTextLength);
        var text = BuildText(segments.OfType<TextSegment>().Select(segment => segment.Text), maxText);
        if (text.Length == 0 && media.Length == 0) return false;

        try
        {
            MessageSegment[] outgoing = text.Length > 0 ? [new TextSegment(text), .. media] : media;
            var sent = await host.SendSegmentsAsync(message, outgoing).ConfigureAwait(false);
            return GetConfirmedMessageId(sent) is not null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not MediaDeliveryFailure { IsUnconfirmed: true })
        {
            BotLog.Warning($"MyParser 多媒体消息发送失败: media_id={package.MediaId}, error={ex.Message}");
            return false;
        }
    }

    public static string BuildText(IEnumerable<string> lines, int maxLength = MediaDeliveryLimits.MaxPreviewTextLength)
    {
        if (maxLength <= 0) return string.Empty;
        var text = new System.Text.StringBuilder();
        foreach (var value in lines.Select(line => line.Trim()).Where(line => line.Length > 0))
        {
            if (text.Length > 0 && text.Length < maxLength) text.Append('\n');
            var remaining = maxLength - text.Length;
            if (value.Length <= remaining)
            {
                text.Append(value);
                continue;
            }
            text.Append(value.AsSpan(0, Math.Max(0, remaining - 1)));
            if (text.Length == maxLength) text.Length--;
            if (text.Length > 0 && char.IsHighSurrogate(text[^1])) text.Length--;
            text.Append('…');
            break;
        }
        return text.ToString();
    }

    private static string? GetConfirmedMessageId(SentMessage sent) =>
        !sent.IsSuccess ? null : !string.IsNullOrWhiteSpace(sent.MessageId) ? sent.MessageId : throw MediaDeliveryFailure.Unconfirmed();

    /// <summary>发送长图，返回消息 ID；渲染或发送失败返回 null。</summary>
    private async Task<string?> TrySendLongImageAsync(MessageEvent message, ForwardPackage package, CancellationToken cancellationToken)
    {
        try
        {
            if (package.RenderLongImagesAsync is not null)
                return await SendArticleImagesAsync(message, package.RenderLongImagesAsync, package.Title,
                    package.MediaId, cancellationToken).ConfigureAwait(false);

            var uri = await RenderGenericLongImageAsync(package, cancellationToken).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(uri)
                ? null
                : await SendImageGetIdAsync(message, uri, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not MediaDeliveryFailure { IsUnconfirmed: true })
        {
            BotLog.Warning($"MyParser 聊天记录长图失败: media_id={package.MediaId}, error={ex.Message}");
            return null;
        }
    }

    public async Task<string?> SendArticleImagesAsync(
        MessageEvent message, Func<bool, CancellationToken, Task<IReadOnlyList<string>>> render,
        string? title, string mediaId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var canForward = CanForwardArticlePages(message);
        var pages = await render(canForward, cancellationToken).ConfigureAwait(false);
        if (canForward && pages.Count > 1)
        {
            var nodes = pages.Take(2).Select((page, index) => new OutgoingForwardedMessage(
                message.SelfId!, "MyParser", [new ImageSegment(page) { Summary = $"第 {index + 1} 页" }])).ToArray();
            var package = new ForwardPackage(nodes, string.IsNullOrWhiteSpace(title) ? "文章预览" : TextPreviewFormatter.TrimLine(title, 48))
            {
                Summary = $"共 {nodes.Length} 页",
                MediaId = mediaId,
            };
            cancellationToken.ThrowIfCancellationRequested();
            var forwarded = await TrySendForwardAsync(message, package).ConfigureAwait(false);
            if (forwarded is not null) return forwarded;

            cancellationToken.ThrowIfCancellationRequested();
            pages = await render(false, cancellationToken).ConfigureAwait(false);
        }

        return pages.Count == 0
            ? null
            : await SendImageGetIdAsync(message, pages[0], cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> SendImageGetIdAsync(MessageEvent message, string uri, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sent = await host.SendImageAsync(message, new ImageSegment(uri)).ConfigureAwait(false);
        return MediaDeliveryFailure.EnsureImageSent(sent);
    }

    private async Task<string?> RenderGenericLongImageAsync(ForwardPackage package, CancellationToken cancellationToken)
    {
        var bitmaps = new List<Bitmap>();
        try
        {
            var items = new List<ForwardLongImageItem>();
            var images = 0;
            foreach (var segment in package.Nodes.Take(MediaDeliveryLimits.MaxForwardNodes).SelectMany(node => node.Segments))
            {
                if (segment is TextSegment text && !string.IsNullOrWhiteSpace(text.Text))
                    items.Add(new ForwardLongImageItem { Text = TextPreviewFormatter.TrimLine(text.Text.Trim(), 160) });
                else if (segment is ImageSegment image && images < MediaDeliveryLimits.MaxPreviewImages && DecodeImage(image.Uri) is { } bitmap)
                {
                    bitmaps.Add(bitmap);
                    items.Add(new ForwardLongImageItem { Image = bitmap });
                    images++;
                }
            }

            if (images == 0) return null;
            var totalImages = package.Nodes.SelectMany(node => node.Segments).Count(segment => segment is ImageSegment);
            var videos = package.Nodes.SelectMany(node => node.Segments).Count(segment => segment is VideoSegment);
            var subtitle = new List<string> { $"共 {totalImages} 张图片" };
            if (totalImages > images) subtitle.Add($"仅展示前 {images} 张");
            if (videos > 0) subtitle.Add(package.ReplyOnDemand ? $"含 {videos} 个视频，回复「{ReplyKeyword}」获取" : $"另有 {videos} 个视频");
            var model = new ForwardLongImageViewModel
            {
                Platform = package.Platform,
                Title = package.Title,
                Subtitle = string.Join(" · ", subtitle),
                Items = items,
            };
            return await host.RenderCardUriAsync<ForwardLongImage>(model, package.ProviderId, package.MediaId + "_forward", cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            foreach (var bitmap in bitmaps) bitmap.Dispose();
        }
    }

    private Bitmap? DecodeImage(string uri)
    {
        try
        {
            if (uri.StartsWith("base64://", StringComparison.OrdinalIgnoreCase)) return host.DecodeBase64ImageForRender(uri);
            if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile) return host.DecodeImageFileForRender(parsed.LocalPath);
            return File.Exists(uri) ? host.DecodeImageFileForRender(uri) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            BotLog.Warning($"MyParser 聊天记录长图解码图片失败: error={ex.Message}");
            return null;
        }
    }

    private void RegisterOnReply(MessageEvent message, string anchorMessageId, ForwardPackage package)
    {
        if (messages is null) return;
        replies.Register(messages, message, anchorMessageId, ReplyLifetime, async reply =>
        {
            try
            {
                var level = await SendOriginalsAsync(reply, package, MyParserRuntime.BackgroundCancellationToken).ConfigureAwait(false);
                if (level == ForwardDeliveryLevel.Nothing)
                    await host.SendSegmentsAsync(reply, [new TextSegment("当前会话无法一次发送这些原图。")]).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                BotLog.Warning($"MyParser 回复获取原图失败: anchor={anchorMessageId}, error={ex.Message}");
            }
        }, text => text.Trim() == ReplyKeyword);
    }

    private static bool HasVideo(ForwardPackage package) =>
        package.Nodes.SelectMany(node => node.Segments).Any(segment => segment is VideoSegment);

    private static string PreviewLine(OutgoingForwardedMessage node)
    {
        var text = node.Segments.OfType<TextSegment>().Select(segment => segment.Text.Trim()).FirstOrDefault(value => value.Length > 0);
        if (text is not null) return TextPreviewFormatter.TrimLine(text, 48);
        return node.Segments.Any(segment => segment is VideoSegment) ? "[视频]" : "[图片]";
    }

    private static ForwardDeliveryLevel Log(ForwardPackage package, ForwardDeliveryLevel level)
    {
        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 聊天记录投递: media_id={package.MediaId}, nodes={package.Nodes.Count}, level={level}");
        return level;
    }
}
