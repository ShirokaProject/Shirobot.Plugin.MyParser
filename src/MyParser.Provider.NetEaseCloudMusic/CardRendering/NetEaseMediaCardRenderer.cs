using System.Collections.Concurrent;
using Shirobot.Plugin.MyParser.CardRendering;
using Avalonia.Media.Imaging;
using MyParser.Provider.NetEaseCloudMusic.Parsing;
using MyParser.Provider.NetEaseCloudMusic.Views;
using ShiroBot.AvaloniaSdk;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.Parsing;

namespace MyParser.Provider.NetEaseCloudMusic;

internal sealed class NetEaseMediaCardRenderer(ProviderCardRenderContext context) : IProviderMediaCardRenderer
{
    private const int MaxLyricLines = 10;
    internal static readonly ControlRenderOptions ListRenderOptions = new(RenderTheme.Auto, NetEaseSearchCard.RenderDpi);

    public async Task<string?> RenderAsync(ParsedMedia media, ProviderCardPurpose purpose, CancellationToken cancellationToken = default)
    {
        if (purpose != ProviderCardPurpose.Main) return null;
        if (media.Kind == ParsedMediaKind.Collection && Value(media, "collection_type") == "album")
            return await RenderAlbumAsync(media, cancellationToken).ConfigureAwait(false);

        if (media.Kind != ParsedMediaKind.Track) return null;

        Bitmap? cover = null;
        Bitmap? avatar = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(media.CoverUrl))
            {
                var image = await context.HostServices.BuildProviderImageAsync(new ProviderImageBuildRequest(
                    media.ProviderName, media.CoverUrl, media.SourceUrl, $"netease_{media.MediaId}_cover", PersistLocalFile: true), cancellationToken).ConfigureAwait(false);
                cover = !string.IsNullOrWhiteSpace(image.LocalPath)
                    ? context.HostServices.DecodeImageFileForRender(image.LocalPath)
                    : context.HostServices.DecodeBase64ImageForRender(image.Uri);
                avatar = !string.IsNullOrWhiteSpace(image.LocalPath)
                    ? AvatarBitmapResizer.DecodeFile(image.LocalPath, 92)
                    : AvatarBitmapResizer.DecodeBase64(image.Uri, 92);
            }

            var viewModel = CreateViewModel(media, cover, avatar);
            return await context.HostServices.RenderCardUriAsync<NetEaseMusicCard>(viewModel, media.ProviderId, media.MediaId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            cover?.Dispose();
            avatar?.Dispose();
        }
    }

    private async Task<string> RenderAlbumAsync(ParsedMedia media, CancellationToken cancellationToken)
    {
        using var albumCover = await LoadOptionalCoverAsync(context.HostServices, media.CoverUrl, media.SourceUrl,
            NetEaseAlbumCardInfo.CoverSize, cancellationToken).ConfigureAwait(false);
        var urls = NetEaseParseProvider.GetAlbumTracks(media).Select(track => track.Attributes.GetValueOrDefault("cover_url"))
            .OfType<string>().Where(url => !string.IsNullOrWhiteSpace(url) && url != media.CoverUrl)
            .Distinct(StringComparer.Ordinal);
        var trackCovers = new ConcurrentDictionary<string, Bitmap?>(StringComparer.Ordinal);
        try
        {
            await Parallel.ForEachAsync(urls, new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = cancellationToken,
            }, async (url, token) =>
            {
                var cover = await LoadOptionalCoverAsync(context.HostServices, url, media.SourceUrl,
                    NetEaseSearchCardRow.CoverSize, token).ConfigureAwait(false);
                trackCovers[url] = cover;
            }).ConfigureAwait(false);

            var album = NetEaseSearchCardViewModel.ForAlbum(media, albumCover, trackCovers);
            return await context.HostServices.RenderCardUriAsync<NetEaseSearchCard>(
                album, media.ProviderId, media.MediaId, cancellationToken, ListRenderOptions).ConfigureAwait(false);
        }
        finally
        {
            foreach (var cover in trackCovers.Values) cover?.Dispose();
        }
    }

    internal static async Task<Bitmap?> LoadOptionalCoverAsync(IProviderHostServices hostServices, string? url, string? referer,
        double displaySize, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) return null;

        if (uri.Host.EndsWith(".music.126.net", StringComparison.OrdinalIgnoreCase) && uri.Query.Length == 0)
        {
            var pixels = (int)(displaySize * 2);
            uri = new UriBuilder(uri) { Query = $"param={pixels}y{pixels}" }.Uri;
        }

        try
        {
            var image = await hostServices.BuildProviderImageAsync(new ProviderImageBuildRequest(
                "网易云音乐", uri.AbsoluteUri, referer, "netease_list_cover"), cancellationToken).ConfigureAwait(false);
            return image.LocalPath is { Length: > 0 } path
                ? AvatarBitmapResizer.DecodeFile(path, displaySize)
                : AvatarBitmapResizer.DecodeBase64(image.Uri, displaySize);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            BotLog.Warning($"网易云音乐列表封面加载失败：{exception.Message}");
            return null;
        }
    }

    internal static NetEaseMusicCardViewModel CreateViewModel(ParsedMedia media, Bitmap? cover, Bitmap? avatar)
    {
        var (lyrics, credits) = NetEaseMusicCardViewModel.ParseLyrics(
            Value(media, "lyrics"), Value(media, "translated_lyrics"), MaxLyricLines);
        return new NetEaseMusicCardViewModel
        {
            Cover = cover,
            Avatar = avatar,
            Title = media.Title ?? string.Empty,
            Artists = media.AuthorName ?? string.Empty,
            Album = Value(media, "album"),
            DurationText = NetEaseMusicCardViewModel.FormatDuration(Value(media, "duration_ms")),
            Credits = credits,
            Lyrics = lyrics,
        };
    }

    private static string Value(ParsedMedia media, string key) => media.Attributes.GetValueOrDefault(key, string.Empty);
}
