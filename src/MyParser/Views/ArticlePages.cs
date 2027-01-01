using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Shirobot.Plugin.MyParser.CardRendering;
using Shirobot.Plugin.MyParser.Parsing;

namespace Shirobot.Plugin.MyParser.Views;

internal sealed class ArticlePages<TArticle> : Panel where TArticle : Control, new()
{
    private const double TargetHeight = 2400;
    private const int MaxConcurrentPages = 2;
    // Include a full line of body text on either side of a page break.
    private const double Overlap = 40;
    // Cap the render buffer in pixels even when the adapter limits the number of pages.
    private static double MaxPageHeight => Math.Floor(12000 * 96 / CardRenderSettings.Dpi);
    private readonly TArticle _article = new();
    private readonly Canvas _body = new() { ClipToBounds = true, UseLayoutRounding = false };
    private readonly TextBlock _pageLabel = new() { FontSize = 11, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _actionHint = new() { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Border _badge;
    private readonly Border _header;
    private double _pageTop;
    private double _scale = 1;
    private double _headerHeight;

    public ArticlePages()
    {
        ClipToBounds = true;
        UseLayoutRounding = false;
        _body.Children.Add(_article);
        _badge = new Border { Padding = new Thickness(6, 2), CornerRadius = new CornerRadius(5), Child = _pageLabel };
        var strip = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(_badge, Dock.Left);
        _actionHint.Margin = new Thickness(7, 0, 0, 0);
        _actionHint.VerticalAlignment = VerticalAlignment.Center;
        strip.Children.Add(_badge);
        strip.Children.Add(_actionHint);
        _header = new Border { Padding = new Thickness(10, 5), Child = strip };
        Children.Add(_body);
        Children.Add(_header);
    }

    public static async Task<IReadOnlyList<string>> RenderAsync(IProviderHostServices host, object model, ParsedMedia media,
        int? maxPages, CancellationToken cancellationToken)
    {
        var hasImages = ArticleContent.NumberImages(media.Content).Count > 0;
        var firstPage = new Page(model, maxPages, 0) { HasImages = hasImages };
        // The host serializes Avalonia drawing. Overlap that work with other pages' output processing.
        using var slots = new SemaphoreSlim(MaxConcurrentPages);
        var firstPngReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = RenderPageAsync(firstPage, media.MediaId);
        await Task.WhenAny(first, firstPngReady.Task).ConfigureAwait(false);
        if (first.IsCompleted) await first.ConfigureAwait(false);

        var pages = new Task<string>[firstPage.Count];
        pages[0] = first;
        for (var index = 1; index < pages.Length; index++)
            pages[index] = RenderPageAsync(new Page(model, maxPages, index) { HasImages = hasImages },
                $"{media.MediaId}_{index + 1}");
        return await Task.WhenAll(pages).ConfigureAwait(false);

        async Task<string> RenderPageAsync(Page page, string mediaId)
        {
            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (page.Index == 0 && host is ProviderHostServices services)
                    return await services.RenderCardUriAsync<ArticlePages<TArticle>>(page, media.ProviderId, mediaId,
                        cancellationToken, options: null, preserveDetail: true, pngReady: () => firstPngReady.TrySetResult()).ConfigureAwait(false);

                return await host.RenderCardUriAsync<ArticlePages<TArticle>>(page, media.ProviderId, mediaId,
                    cancellationToken, options: null, preserveDetail: true).ConfigureAwait(false);
            }
            finally { slots.Release(); }
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _article.DataContext = (DataContext as Page)?.Model;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (DataContext is not Page page) return default;
        _article.Measure(Size.Infinity);
        var article = _article.DesiredSize;
        page.Count = Math.Clamp((int)Math.Ceiling(article.Height / TargetHeight), 1, page.MaxPages ?? int.MaxValue);
        _header.IsVisible = page.HasImages || page.Count > 1;
        _headerHeight = _header.IsVisible ? 28 : 0;
        var targetHeight = Math.Ceiling(article.Height / page.Count);
        _pageTop = Math.Max(0, page.Index * targetHeight - Overlap);
        var bottom = Math.Min(article.Height, (page.Index + 1) * targetHeight + Overlap);
        var maxSliceHeight = Math.Min(article.Height, targetHeight + (page.Count > 1 ? 2 * Overlap : 0));
        _scale = maxSliceHeight > 0 ? Math.Min(1, (MaxPageHeight - _headerHeight) / maxSliceHeight) : 1;
        if (_header.IsVisible)
        {
            var dark = ActualThemeVariant == ThemeVariant.Dark;
            _header.Background = new SolidColorBrush(Color.Parse(dark ? "#292C33" : "#F0F1F4"));
            _badge.Background = new SolidColorBrush(Color.Parse(dark ? "#3B3E46" : "#E0E3E9"));
            _pageLabel.Foreground = _actionHint.Foreground = new SolidColorBrush(Color.Parse(dark ? "#DBDDE3" : "#50545E"));
            _pageLabel.Text = page.Count > 1 ? $"图文卡 {page.Index + 1}/{page.Count}" : "图文卡";
            _actionHint.Text = page.HasImages ? ArticleContent.ImageReplyHint : null;
            _header.Measure(new Size(article.Width * _scale, _headerHeight));
        }
        var size = new Size(article.Width * _scale, Math.Max(0, bottom - _pageTop) * _scale);
        _body.Measure(size);
        return size.WithHeight(size.Height + _headerHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _article.RenderTransformOrigin = RelativePoint.TopLeft;
        _article.RenderTransform = _scale == 1 ? null : new ScaleTransform(_scale, _scale);
        Canvas.SetTop(_article, -_pageTop * _scale);
        _header.Arrange(new Rect(0, 0, finalSize.Width, _headerHeight));
        _body.Arrange(new Rect(0, _headerHeight, finalSize.Width, Math.Max(0, finalSize.Height - _headerHeight)));
        return finalSize;
    }

    private sealed record Page(object Model, int? MaxPages, int Index)
    {
        public int Count { get; set; } = 1;
        public bool HasImages { get; init; }
    }
}
