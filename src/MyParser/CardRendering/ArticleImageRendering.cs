using Avalonia.Media.Imaging;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.Services;
using static Shirobot.Plugin.MyParser.MessageHandling.MediaRequests;

namespace Shirobot.Plugin.MyParser.CardRendering;

internal static class ArticleImageRendering
{
    private const double ContentWidth = 560;

    public static async Task<Bitmap?> LoadBodyImageAsync(IProviderHostServices host, ParsedMedia media, int index,
        CancellationToken cancellationToken, double maxHeight = 700)
    {
        var url = media.Content[index].Url;
        if (string.IsNullOrWhiteSpace(url)) return null;
        try
        {
            var image = await host.BuildProviderImageAsync(CreateArticleImageRequest(media, url, index, persist: true),
                cancellationToken).ConfigureAwait(false);
            var scale = CardRenderSettings.Dpi / 96;
            var width = (int)Math.Ceiling(ContentWidth * scale);
            var height = (int)Math.Ceiling(maxHeight * scale);
            return image.LocalPath is { Length: > 0 } path
                ? host.DecodeImageFileForRender(path, width, height)
                : host.DecodeBase64ImageForRender(image.Uri, width, height);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            ParseTaskLog.Warning($"文章图片加载失败: provider={media.ProviderId}, media_id={media.MediaId}, index={index}, {FailureLogDetails.Describe(ex)}");
            return null;
        }
    }
}
