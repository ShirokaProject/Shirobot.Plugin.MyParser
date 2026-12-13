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
    MediaCardPlatform Platform,
    IReadOnlyDictionary<int, LivePhotoPresentation> LivePhotos);

internal sealed record LivePhotoPresentation(string Url, int LoopCount);

internal sealed record AudioReplyPresentation(bool RefreshMissingAudio, bool AllowCoverVideo, string? MissingAudioHint = null);
