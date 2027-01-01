using ShiroBot.Model.QQ;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.Media;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.MessageHandling;

namespace Shirobot.Plugin.MyParser.Services;

internal sealed class ProviderMessageSender(IBotContext context, ImageUploadPreparation imageUpload)
{
    private static readonly HttpClient OfficialRemoteMediaHttp = new(SafeHttpTransport.CreateHandler());

    private static IQOfficialMessageApi? GetOfficialApi(IBotContext bot, MessageEvent message) =>
        message.Channel.Type is ChannelType.Direct or ChannelType.Group
            ? bot.GetAdapterExtension<IQOfficialMessageApi>() : null;

    internal Func<Uri, string?>? ResolveRegisteredPath { get; init; }
    internal PluginConfig? Config { get; init; }

    internal static bool CanStreamLocalMedia(IBotContext bot, MessageEvent message, string path) =>
        MyParserRuntime.IsTemporaryFile(path) && GetOfficialApi(bot, message) is not null;

    public Task<SentMessage> ReplyTextAsync(PluginConfig config, MessageEvent message, string text)
    {
        if (FindBlockedPlatform(text, config) is { } blocked)
        {
            ParseTaskLog.Warning($"已拦截未启用平台外链发送: provider={blocked}, channel={message.Channel.Id}");
            return Task.FromResult(Rejected("该高风险平台未完成二次确认启用，已拦截相关链接发送。"));
        }
        return ParseResponseTracker.SendAsync(context.Message, message, token => config.QuoteReply
            ? context.Message.QuoteReplyAsync(message, (IReadOnlyList<MessageSegment>)[new TextSegment(text)], token)
            : context.Message.ReplyAsync(message, (IReadOnlyList<MessageSegment>)[new TextSegment(text)], token));
    }

    public Task<SentMessage> SendImageAsync(MessageEvent message, ImageSegment segment) => SendSegmentsAsync(message, [segment]);

    public async Task<SentMessage> SendSegmentsAsync(MessageEvent message, IReadOnlyList<MessageSegment> segments)
    {
        if (segments.Count == 0 || segments.OfType<ResourceSegment>().Count() > MediaDeliveryLimits.MaxForwardNodes
            || segments.OfType<RawSegment>().Any(raw => raw.Payload is QOutgoingForward forward
                && forward.Messages.Count > MediaDeliveryLimits.MaxForwardNodes))
            return Rejected("消息为空或媒体数量超过投递上限。");
        if (Config is { } config && FindBlockedPlatform(segments, config) is { } blocked)
        {
            ParseTaskLog.Warning($"已拦截未启用平台外链发送: provider={blocked}, channel={message.Channel.Id}");
            return Rejected("该高风险平台未完成二次确认启用，已拦截相关链接发送。");
        }

        var outgoing = segments.ToArray();
        try
        {
            using var preparation = ParseTaskLog.BeginStage(ParseTaskStage.Preparing);
            for (var i = 0; i < outgoing.Length; i++)
            {
                if (outgoing[i] is ImageSegment image)
                {
                    var prepared = await imageUpload.PrepareAsync(image.Uri).ConfigureAwait(false);
                    outgoing[i] = prepared.Extension is not null
                        ? image with
                        {
                            Uri = prepared.Uri,
                            FileName = Path.ChangeExtension(image.FileName ?? "image", prepared.Extension),
                            Width = prepared.Width,
                            Height = prepared.Height,
                        }
                        : image with { Uri = prepared.Uri };
                }
                else if (outgoing[i] is RawSegment { Payload: QOutgoingForward forward } raw)
                {
                    outgoing[i] = raw with { Payload = await PrepareForwardAsync(forward).ConfigureAwait(false) };
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException
                                   or FormatException or UnauthorizedAccessException)
        {
            return Rejected(ex.Message);
        }

        return await SendPreparedSegmentsAsync(message, outgoing).ConfigureAwait(false);
    }

    private static SentMessage Rejected(string error) => new(string.Empty) { IsSuccess = false, ErrorMessage = error };

    private static SharePlatform? FindBlockedPlatform(IReadOnlyList<MessageSegment> segments, PluginConfig config)
    {
        foreach (var segment in segments)
        {
            var found = segment switch
            {
                TextSegment text => FindBlockedPlatform(text.Text, config),
                RawSegment { Payload: QOutgoingForward forward } => forward.Messages
                    .SelectMany(node => node.Segments)
                    .OfType<QOutgoingText>()
                    .Select(text => FindBlockedPlatform(text.Text, config))
                    .FirstOrDefault(platform => platform is not null),
                _ => null,
            };
            if (found is not null) return found;
        }
        return null;
    }

    private static SharePlatform? FindBlockedPlatform(string? text, PluginConfig config) =>
        ShareLinkDomains.EnumerateLinks(text)
            .Select(uri => ShareLinkDomains.FindPlatform(uri.IdnHost))
            .FirstOrDefault(platform => platform is SharePlatform.YouTube or SharePlatform.X
                && !config.IsPlatformEnabled(platform.Value));

    private async Task<QOutgoingForward> PrepareForwardAsync(QOutgoingForward forward)
    {
        var nodes = forward.Messages.ToArray();
        for (var i = 0; i < nodes.Length; i++)
        {
            var segments = nodes[i].Segments.ToArray();
            for (var j = 0; j < segments.Length; j++)
            {
                if (segments[j] is QOutgoingImage image)
                {
                    var prepared = await imageUpload.PrepareAsync(image.Uri).ConfigureAwait(false);
                    segments[j] = image with { Uri = prepared.Uri };
                }
            }
            nodes[i] = nodes[i] with { Segments = segments };
        }
        return forward with { Messages = nodes };
    }

    private async Task<SentMessage> SendPreparedSegmentsAsync(MessageEvent message, MessageSegment[] segments)
    {
        if (!segments.Any(segment => segment is ResourceSegment)
            || GetOfficialApi(context, message) is not { } officialApi)
        {
            return await ParseResponseTracker.SendAsync(context.Message, message,
                token => context.Message.ReplyAsync(message, segments, token),
                segments.OfType<ResourceSegment>().FirstOrDefault()?.GetType().Name).ConfigureAwait(false);
        }

        var resources = segments.OfType<ResourceSegment>().Take(2).ToArray();
        if (resources.Length != 1) return Rejected("QQ Official 每条消息只能发送一个媒体。");
        if (segments.Any(segment => segment is not (ResourceSegment or TextSegment or QuoteSegment
                or MentionSegment or MentionAllSegment or EmojiSegment)))
        {
            return await ParseResponseTracker.SendAsync(context.Message, message,
                token => context.Message.ReplyAsync(message, segments, token), resources[0].GetType().Name).ConfigureAwait(false);
        }

        var target = new QOfficialMessageTarget(
            message.Channel.Type == ChannelType.Direct ? QOfficialMessageScene.Direct : QOfficialMessageScene.Group,
            message.Channel.Id);
        var replyMessageId = segments.OfType<QuoteSegment>().FirstOrDefault()?.MessageId ?? message.MessageId;
        var caption = string.Concat(segments.Select(segment => segment switch
        {
            TextSegment text => text.Text,
            MentionSegment mention => "@" + (mention.DisplayName ?? "用户"),
            MentionAllSegment => "@全体成员",
            EmojiSegment emoji => emoji.Name ?? $":{emoji.Id}:",
            _ => string.Empty,
        }));

        var resource = resources[0];
        var token = ParseResponseTracker.GetCancellationToken(message);
        token.ThrowIfCancellationRequested();
        (Stream openedStream, HttpResponseMessage? response) opened;
        using (ParseTaskLog.BeginStage(ParseTaskStage.Preparing))
            opened = await OpenResourceStreamAsync(resource, token).ConfigureAwait(false);
        var (openedStream, response) = opened;
        using (response)
        {
            await using var stream = openedStream;
            var mediaType = GetOfficialMediaType(resource);
            var officialMessage = QOfficialMessage.Media(mediaType, stream,
                GetResourceFileName(resource), string.IsNullOrWhiteSpace(caption) ? null : caption);
            return await ParseResponseTracker.SendAsync(context.Message, message, async cancellationToken =>
                new SentMessage(await officialApi.SendAsync(target, officialMessage,
                    new QOfficialMessageReply { MessageId = replyMessageId }, cancellationToken).ConfigureAwait(false) ?? string.Empty),
                mediaType.ToString()).ConfigureAwait(false);
        }
    }

    private async Task<(Stream Stream, HttpResponseMessage? Response)> OpenResourceStreamAsync(
        ResourceSegment resource,
        CancellationToken cancellationToken)
    {
        const string base64Prefix = "base64://";
        if (resource.Uri.StartsWith(base64Prefix, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var bytes = MediaUriFormatter.DecodeBase64Uri(resource.Uri);
                return (new MemoryStream(bytes, writable: false), null);
            }
            catch (FormatException ex)
            {
                throw new InvalidDataException("消息媒体中的 base64 数据无效。", ex);
            }
        }

        if (Uri.TryCreate(resource.Uri, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            // Our HTTP transport already knows the source file. Only registered, unexpired
            // media may use this path. Other URLs go through the public HTTP transport.
            if (ResolveRegisteredPath?.Invoke(uri) is { } registered)
                return (OpenTemporaryFile(registered), null);

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            var response = await OfficialRemoteMediaHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                response.Dispose();
                throw new HttpRequestException($"媒体下载失败：HTTP {(int)response.StatusCode}");
            }

            return (await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), response);
        }

        return (OpenTemporaryFile(uri is { IsFile: true } ? uri.LocalPath : resource.Uri), null);
    }

    private static FileStream OpenTemporaryFile(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || !MyParserRuntime.IsTemporaryFile(path))
            throw new NotSupportedException("QQ Official 只允许通过统一媒体接口发送插件临时目录中的本地媒体。");
        return File.OpenRead(path);
    }

    private static QOfficialMediaType GetOfficialMediaType(ResourceSegment resource) => resource switch
    {
        ImageSegment => QOfficialMediaType.Image,
        VideoSegment => QOfficialMediaType.Video,
        AudioSegment => QOfficialMediaType.Audio,
        FileSegment => QOfficialMediaType.File,
        _ => throw new NotSupportedException($"QQ Official 不支持发送 {resource.GetType().Name}。"),
    };

    private static string GetResourceFileName(ResourceSegment resource)
    {
        if (!string.IsNullOrWhiteSpace(resource.FileName)) return Path.GetFileName(resource.FileName);
        return resource switch
        {
            ImageSegment => "image.png",
            VideoSegment => "video.mp4",
            AudioSegment => "audio.silk",
            _ => "file.bin",
        };
    }
}
