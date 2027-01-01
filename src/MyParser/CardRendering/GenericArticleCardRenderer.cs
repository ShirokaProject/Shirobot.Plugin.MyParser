using System.Collections.Concurrent;
using Avalonia.Media.Imaging;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.Views;

namespace Shirobot.Plugin.MyParser.CardRendering;

internal sealed class GenericArticleCardRenderer(IProviderHostServices host)
{
    public async Task<IReadOnlyList<string>> RenderAsync(ParsedMedia media, string title, string header,
        int? maxPages, CancellationToken cancellationToken)
    {
        var bitmaps = new ConcurrentBag<Bitmap>();
        var imageNumbers = ArticleContent.NumberImages(media.Content);
        using var slots = new SemaphoreSlim(4);
        try
        {
            var blocks = await Task.WhenAll(media.Content.Select(async (block, index) =>
            {
                Bitmap? bitmap = null;
                if (imageNumbers.TryGetValue(index, out var imageNumber))
                {
                    await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        bitmap = await ArticleImageRendering.LoadBodyImageAsync(host, media, index, cancellationToken, maxHeight: 840)
                            .ConfigureAwait(false);
                        if (bitmap is not null) bitmaps.Add(bitmap);
                    }
                    finally { slots.Release(); }
                }

                var text = bitmap is null ? ArticleContent.DisplayText(block) : string.Empty;
                if (bitmap is null && imageNumber > 0) text = $"#{imageNumber} {text}";
                return new[]
                {
                    new ForwardLongImageItem { Image = bitmap, Text = text, ImageNumber = imageNumber },
                    new ForwardLongImageItem { Text = block.Caption },
                }.Where(item => item.IsImage || item.IsText).ToArray();
            })).ConfigureAwait(false);
            var model = new ForwardLongImageViewModel
            {
                Title = title,
                Subtitle = header,
                Items = blocks.SelectMany(items => items).ToArray(),
            };
            return await ArticlePages<ForwardLongImage>.RenderAsync(host, model, media, maxPages, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            foreach (var bitmap in bitmaps) bitmap.Dispose();
        }
    }
}
