using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.CardRendering;
using Shirobot.Plugin.MyParser.Parsing;

namespace Shirobot.Plugin.MyParser.MessageHandling;

internal interface IProviderMediaPresentation
{
    MediaPresentation Describe(ParsedMedia media, PluginConfig config);

    void DisposePresentation(string providerId) { }
}

internal sealed record MediaPresentation
{
    public static MediaPresentation Default { get; } = new();

    public bool PreviewOnly { get; init; }
    public CoverMode CoverMode { get; init; }
    public bool UseMainCard { get; init; }
    public string? CoverCaption { get; init; }
    public string? ForwardArticleTitle { get; init; }
    public bool SendArticleMusic { get; init; }
    public OriginalImagesPresentation? OriginalImages { get; init; }
    public bool SuppressCollectionLinks { get; init; }
    public SelectionPresentation? Selection { get; init; }
    public GalleryPresentation? Gallery { get; init; }
    public bool PreferAudioFileInQqGroups { get; init; }
    public AudioReplyPresentation? AudioReply { get; init; }
    public Func<ProviderLiveReplayStream, int>? LiveReplayRank { get; init; }
}

internal enum CoverMode
{
    Default,
    Skip,
    RenderWithoutImage,
}

internal sealed record OriginalImagesPresentation(string Prompt, MediaCardPlatform Platform);

internal sealed record SelectionPresentation(
    string? FallbackText,
    bool RegisterOnCover,
    Action<MessageEvent, string, IMessageContext?, Func<MessageEvent, string, Task>?> Register);

internal sealed record GalleryPresentation(
    string DefaultSenderName,
    MediaCardPlatform? Platform,
    int ImageCount,
    IReadOnlyDictionary<int, LivePhotoPresentation> LivePhotos)
{
    public static GalleryPresentation FromMedia(ParsedMedia media, PluginConfig config,
        string defaultSenderName, MediaCardPlatform? platform = null)
    {
        var imageCount = media.Assets.Count(asset => asset.Kind == MediaAssetKind.Image);
        var livePhotos = new Dictionary<int, LivePhotoPresentation>();
        if (config.IsVideoDeliveryEnabled())
        {
            for (var index = 0; index < imageCount; index++)
            {
                var url = media.Attributes.GetValueOrDefault($"gallery_live_photo_{index}");
                if (!string.IsNullOrWhiteSpace(url))
                    livePhotos[index] = new LivePhotoPresentation(url, media.Attributes.GetValueOrDefault($"gallery_clip_type_{index}") == "4" ? 1 : 3);
            }
        }
        return new GalleryPresentation(defaultSenderName, platform, imageCount, livePhotos);
    }
}

internal sealed record LivePhotoPresentation(string Url, int LoopCount);

internal sealed record AudioReplyPresentation(bool RefreshMissingAudio, bool AllowCoverVideo, string? MissingAudioHint = null);
