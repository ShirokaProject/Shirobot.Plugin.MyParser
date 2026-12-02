using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace MyParser.Provider.Douyin.Views;

public partial class DouyinArticleDocument : UserControl
{
    public DouyinArticleDocument()
    {
        InitializeComponent();
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
