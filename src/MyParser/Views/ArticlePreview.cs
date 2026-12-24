using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.MessageHandling;

namespace Shirobot.Plugin.MyParser.Views;

internal sealed class ArticlePreview<TArticle> : Panel where TArticle : Control, new()
{
    private const double SplitHeight = 3000;
    // Keep long pages below WebP's 16383px limit and bound the render buffer.
    private static double MaxPageHeight => Math.Min(8000, Math.Floor(12000 * 96 / CardRendering.CardRenderSettings.Dpi));
    private const double Overlap = 24;
    private readonly TArticle _article = new();
    private double _pageTop;
    private double _scale = 1;

    public ArticlePreview()
    {
        ClipToBounds = true;
        _article.DataContext = null;
        Children.Add(_article);
    }

    public static IEnumerable<MediaContentBlock> SelectBlocks(ParsedMedia media, bool paginate)
    {
        var images = paginate ? MediaDeliveryLimits.MaxPreviewImages * 2 : MediaDeliveryLimits.MaxPreviewImages;
        var remainingText = 16000;
        foreach (var block in media.Content
            .Where(block => block.Attributes.GetValueOrDefault("category") is not ("comment" or "comment_overflow"))
            .Take(80))
        {
            if (block.Kind == MediaContentKind.Image && images-- <= 0) continue;
            var caption = TextPreviewFormatter.TrimLine(block.Caption ?? string.Empty, 160);
            var text = block.Text ?? string.Empty;
            if (text.Length > remainingText)
                text = text[..(char.IsHighSurrogate(text[remainingText - 1]) ? remainingText - 1 : remainingText)] + "…";

            yield return block with { Text = text, Caption = caption };
            remainingText -= text.Length;
            if (remainingText <= 0) yield break;
        }
    }

    public static async Task<IReadOnlyList<string>> RenderAsync(
        IProviderHostServices host, object model, ParsedMedia media, bool paginate, CancellationToken cancellationToken,
        bool complete = false)
    {
        var firstPage = new Page(model, paginate, IsSecond: false) { Complete = complete };
        var first = await host.RenderCardUriAsync<ArticlePreview<TArticle>>(
            firstPage, media.ProviderId, media.MediaId, cancellationToken).ConfigureAwait(false);
        if (complete)
        {
            var pages = new List<string> { first };
            for (var index = 1; index < firstPage.PageCount; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                pages.Add(await host.RenderCardUriAsync<ArticlePreview<TArticle>>(
                    new Page(model, paginate, IsSecond: false) { Complete = true, Index = index },
                    media.ProviderId, $"{media.MediaId}_{index + 1}", cancellationToken).ConfigureAwait(false));
            }
            return pages;
        }
        if (!firstPage.HasSecondPage) return [first];

        var second = await host.RenderCardUriAsync<ArticlePreview<TArticle>>(
            new Page(model, Paginate: true, IsSecond: true), media.ProviderId, $"{media.MediaId}_2", cancellationToken).ConfigureAwait(false);
        return [first, second];
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _article.DataContext = (DataContext as Page)?.Model;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var page = DataContext as Page;
        _article.Measure(Size.Infinity);
        var article = _article.DesiredSize;
        if (page?.Complete == true)
        {
            page.PageCount = page.Paginate ? Math.Max(1, (int)Math.Ceiling(article.Height / SplitHeight)) : 1;
            _pageTop = page.Paginate ? Math.Max(0, page.Index * SplitHeight - Overlap) : 0;
            var bottom = page.Paginate ? Math.Min(article.Height, (page.Index + 1) * SplitHeight + Overlap) : article.Height;
            var height = Math.Max(0, bottom - _pageTop);
            _scale = height > 0 ? Math.Min(1, MaxPageHeight / height) : 1;
            return new Size(article.Width * _scale, height * _scale);
        }
        var split = page?.Paginate == true && article.Height > SplitHeight;
        if (page is not null) page.HasSecondPage = split;

        _pageTop = 0;
        var pageHeight = Math.Min(article.Height, SplitHeight);
        if (split)
        {
            var middle = Math.Ceiling(article.Height / 2);
            if (page?.IsSecond == true) _pageTop = middle - Overlap;
            pageHeight = page?.IsSecond == true ? article.Height - _pageTop : middle + Overlap;
        }

        // Keep both halves at the same scale, even when their heights differ by one pixel.
        _scale = split ? Math.Min(1, MaxPageHeight / (Math.Ceiling(article.Height / 2) + Overlap)) : 1;
        return new Size(article.Width * _scale, pageHeight * _scale);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _article.RenderTransformOrigin = RelativePoint.TopLeft;
        _article.RenderTransform = _scale == 1 ? null : new ScaleTransform(_scale, _scale);
        _article.Arrange(new Rect(new Point(0, -_pageTop * _scale), _article.DesiredSize));
        return finalSize;
    }

    private sealed record Page(object Model, bool Paginate, bool IsSecond)
    {
        public bool HasSecondPage { get; set; }
        public bool Complete { get; init; }
        public int Index { get; init; }
        public int PageCount { get; set; } = 1;
    }
}
