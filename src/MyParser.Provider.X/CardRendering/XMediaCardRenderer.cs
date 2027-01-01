using Shirobot.Plugin.MyParser.CardRendering;
using Avalonia.Media.Imaging;
using MyParser.Provider.X.Views;
using ShiroBot.AvaloniaSdk;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.Views;

namespace MyParser.Provider.X;

internal sealed class XMediaCardRenderer(ProviderCardRenderContext context) : IProviderArticleCardRenderer
{
    public async Task<string?> RenderAsync(ParsedMedia media, ProviderCardPurpose purpose, CancellationToken cancellationToken = default)
    {
        if (purpose != ProviderCardPurpose.Main) return null;

        Bitmap? cover = null;
        Bitmap? avatar = null;
        try
        {
            cover = await LoadImageAsync(media.CoverUrl, media, "cover", cancellationToken).ConfigureAwait(false);
            avatar = await LoadImageAsync(media.Attributes.GetValueOrDefault("author_avatar_url"), media, "avatar", cancellationToken, avatarSize: 44).ConfigureAwait(false);

            var model = CreateModel(media, cover, avatar, complete: false);
            return await context.HostServices.RenderCardUriAsync<XCard>(model, media.ProviderId, media.MediaId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            cover?.Dispose();
            avatar?.Dispose();
        }
    }

    public async Task<IReadOnlyList<string>> RenderArticleAsync(ParsedMedia media, int? maxPages, CancellationToken cancellationToken)
    {
        using var avatar = await LoadImageAsync(media.Attributes.GetValueOrDefault("author_avatar_url"),
            media, "avatar", cancellationToken, avatarSize: 44).ConfigureAwait(false);
        var model = CreateModel(media, null, avatar, complete: true);
        return await ArticlePages<XCard>.RenderAsync(context.HostServices, model, media, maxPages, cancellationToken)
            .ConfigureAwait(false);
    }

    private static XCardViewModel CreateModel(ParsedMedia media, Bitmap? cover, Bitmap? avatar, bool complete) => new()
    {
        Cover = cover,
        Avatar = avatar,
        HasCover = cover is not null,
        ShowCoverPlaceholder = cover is null && !complete,
        HasAvatar = avatar is not null,
        ShowAvatarPlaceholder = avatar is null,
        Verified = media.Attributes.GetValueOrDefault("blue_verified") == "1",
        DisplayName = media.Title ?? string.Empty,
        ScreenName = media.AuthorName ?? string.Empty,
        PublishTime = media.Attributes.GetValueOrDefault("发布于") ?? string.Empty,
        KindText = media.Kind switch
        {
            ParsedMediaKind.Video when media.Assets.Any(asset => IsGif(asset.Url)) => "动图",
            ParsedMediaKind.Video => "视频",
            ParsedMediaKind.Gallery => "图集",
            _ => "推文",
        },
        MediaPage = media.Kind == ParsedMediaKind.Gallery
            ? $"1/{media.Assets.Count(asset => asset.Kind == MediaAssetKind.Image)}" : string.Empty,
        Description = media.Description ?? string.Empty,
        DescriptionMaxLines = complete ? 0 : 8,
        ReplyCount = FormatCount(media.Attributes.GetValueOrDefault("回复")),
        RetweetCount = FormatCount(media.Attributes.GetValueOrDefault("转推")),
        LikeCount = FormatCount(media.Attributes.GetValueOrDefault("点赞")),
        ViewCount = FormatCount(media.Attributes.GetValueOrDefault("浏览")),
        SourceUrl = FormatSourceUrl(media.SourceUrl),
    };

    private async Task<Bitmap?> LoadImageAsync(string? url, ParsedMedia media, string name, CancellationToken cancellationToken, double avatarSize = 0)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var image = await context.HostServices.BuildProviderImageAsync(new ProviderImageBuildRequest(
            media.ProviderName, url, media.SourceUrl, $"x_{media.MediaId}_{name}", PersistLocalFile: true), cancellationToken).ConfigureAwait(false);
        if (avatarSize > 0)
            return !string.IsNullOrWhiteSpace(image.LocalPath)
                ? AvatarBitmapResizer.DecodeFile(image.LocalPath, avatarSize)
                : AvatarBitmapResizer.DecodeBase64(image.Uri, avatarSize);
        return !string.IsNullOrWhiteSpace(image.LocalPath)
            ? context.HostServices.DecodeImageFileForRender(image.LocalPath)
            : context.HostServices.DecodeBase64ImageForRender(image.Uri);
    }

    private static bool IsGif(string? url) =>
        !string.IsNullOrWhiteSpace(url)
        && url.Contains("tweet_video/", StringComparison.OrdinalIgnoreCase);

    private static string FormatSourceUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;
        return url.Replace("https://", string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatCount(string? value)
    {
        if (!long.TryParse(value, out var count) || count < 0) return value ?? "0";
        return count >= 100_000_000
            ? $"{count / 100_000_000d:0.#} 亿"
            : count >= 10_000 ? $"{count / 10_000d:0.#} 万" : count.ToString();
    }
}
