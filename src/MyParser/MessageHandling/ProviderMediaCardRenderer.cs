using Avalonia.Media.Imaging;
using ShiroBot.AvaloniaSdk;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.Services;
using Shirobot.Plugin.MyParser.Views;

namespace Shirobot.Plugin.MyParser.MessageHandling;

internal sealed class ProviderMediaCardRenderer(IProviderHostServices hostServices)
{
    public async Task<string?> RenderAsync(ParsedMedia media, CancellationToken cancellationToken)
    {
        string? fallbackUri = null;
        Bitmap? cover = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(media.CoverUrl))
            {
                var image = await hostServices.BuildProviderImageAsync(new ProviderImageBuildRequest(
                    media.ProviderName, media.CoverUrl, media.SourceUrl, $"{media.ProviderId}_{media.MediaId}_card_cover",
                    PersistLocalFile: true), cancellationToken).ConfigureAwait(false);
                fallbackUri = image.Uri;
                cover = !string.IsNullOrWhiteSpace(image.LocalPath)
                    ? hostServices.DecodeImageFileForRender(image.LocalPath)
                    : hostServices.DecodeBase64ImageForRender(image.Uri);
            }

            var viewModel = GenericMediaCardViewModel.Create(media, cover);
            return await hostServices.RenderCardUriAsync<GenericMediaCard>(viewModel, media.ProviderId, media.MediaId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ParseTaskLog.Warning($"通用媒体卡片渲染失败: provider={media.ProviderId}, media_id={media.MediaId}, stage=render_card, {FailureLogDetails.Describe(ex)}");
            return fallbackUri;
        }
        finally
        {
            cover?.Dispose();
        }
    }
}
