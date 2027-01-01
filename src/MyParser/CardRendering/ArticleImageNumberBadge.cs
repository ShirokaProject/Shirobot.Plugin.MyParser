using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Shirobot.Plugin.MyParser.CardRendering;

public sealed class ArticleImageNumberBadge : Border
{
    public static readonly StyledProperty<int> NumberProperty =
        AvaloniaProperty.Register<ArticleImageNumberBadge, int>(nameof(Number));

    private readonly TextBlock _label = new() { FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White };

    public ArticleImageNumberBadge()
    {
        IsVisible = false;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        Background = new SolidColorBrush(Color.FromArgb(220, 25, 27, 32));
        CornerRadius = new CornerRadius(5);
        Margin = new Thickness(8);
        Padding = new Thickness(7, 3);
        Child = _label;
    }

    public int Number
    {
        get => GetValue(NumberProperty);
        set => SetValue(NumberProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != NumberProperty) return;
        IsVisible = Number > 0;
        _label.Text = $"#{Number}";
    }
}
