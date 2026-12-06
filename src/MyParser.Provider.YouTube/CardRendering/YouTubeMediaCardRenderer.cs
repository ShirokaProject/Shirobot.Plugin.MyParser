using Avalonia.Media.Imaging;
using ShiroBot.AvaloniaSdk;
using Shirobot.Plugin.MyParser.CardRendering;
using MyParser.Provider.YouTube.Views;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.Parsing;

namespace MyParser.Provider.YouTube;

internal sealed class YouTubeMediaCardRenderer(ProviderCardRenderContext context) : IProviderMediaCardRenderer
{
    public async Task<string?> RenderAsync(ParsedMedia media, ProviderCardPurpose purpose, CancellationToken cancellationToken = default)
    {
        if (purpose != ProviderCardPurpose.Main) return null;

        Bitmap? cover = null;
        try
        {
            cover = await LoadCoverAsync(media, cancellationToken).ConfigureAwait(false);
            return await context.HostServices.RenderCardUriAsync<YouTubeCard>(CreateViewModel(media, cover), media.ProviderId, media.MediaId, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            cover?.Dispose();
        }
    }

    internal static YouTubeCardViewModel CreateViewModel(ParsedMedia media, Bitmap? cover)
    {
        var duration = long.TryParse(media.Attributes.GetValueOrDefault("duration_seconds"), out var seconds)
            ? YouTubeCardViewModel.FormatDuration(seconds)
            : string.Empty;
        // 时长、点赞、播放放在标题下方的一排 chip 里；画质不展示。
        var chips = new List<YouTubeCardChip>();
        if (duration.Length > 0) chips.Add(new(YouTubeCardViewModel.ScheduleIcon, duration));
        if (long.TryParse(media.Attributes.GetValueOrDefault("likes"), out var likes))
            chips.Add(new(YouTubeCardViewModel.ThumbUpIcon, YouTubeCardViewModel.FormatCount(likes)));
        if (long.TryParse(media.Attributes.GetValueOrDefault("views"), out var views))
            chips.Add(new(YouTubeCardViewModel.VisibilityIcon, YouTubeCardViewModel.FormatCount(views)));

        var video = media.Assets.FirstOrDefault(a => a.Kind == MediaAssetKind.Video && a.Width > 0 && a.Height > 0);
        return new YouTubeCardViewModel
        {
            Cover = cover,
            CoverAspectRatio = video is not null ? (double)video.Width / video.Height
                : cover is not null ? (double)cover.PixelSize.Width / cover.PixelSize.Height : 16d / 9,
            Title = string.IsNullOrWhiteSpace(media.Title) ? "YouTube 视频" : media.Title.Trim(),
            ChannelName = media.AuthorName?.Trim() ?? string.Empty,
            Chips = chips,
        };
    }

    private async Task<Bitmap?> LoadCoverAsync(ParsedMedia media, CancellationToken cancellationToken)
    {
        var video = media.Assets.FirstOrDefault(a => a.Kind == MediaAssetKind.Video && a.Width > 0 && a.Height > 0);
        foreach (var url in YouTubeThumbnails.GetCandidates(media.MediaId, media.CoverUrl, video?.Width ?? 0, video?.Height ?? 0))
        {
            try
            {
                var image = await context.HostServices.BuildProviderImageAsync(new ProviderImageBuildRequest(
                    media.ProviderName, url, media.SourceUrl, $"youtube_{media.MediaId}_cover", PersistLocalFile: true), cancellationToken).ConfigureAwait(false);
                var bitmap = !string.IsNullOrWhiteSpace(image.LocalPath)
                    ? context.HostServices.DecodeImageFileForRender(image.LocalPath)
                    : context.HostServices.DecodeBase64ImageForRender(image.Uri);
                if (bitmap is not null) return bitmap;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser YouTube 封面加载失败: media_id={media.MediaId}, error={ex.Message}");
            }
        }
        return null;
    }
}
