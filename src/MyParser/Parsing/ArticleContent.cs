namespace Shirobot.Plugin.MyParser.Parsing;

internal static class ArticleContent
{
    public const string ImageReplyHint = "回复卡片上的图片编号（如 #1）取原图";

    public static IReadOnlyDictionary<int, int> NumberImages(IReadOnlyList<MediaContentBlock> blocks)
    {
        var numbers = new Dictionary<int, int>();
        for (var index = 0; index < blocks.Count; index++)
            if (blocks[index] is { Kind: MediaContentKind.Image, Url: var url } && !string.IsNullOrWhiteSpace(url))
                numbers.Add(index, numbers.Count + 1);
        return numbers;
    }

    public static string DisplayText(MediaContentBlock block) => block.Kind switch
    {
        MediaContentKind.Heading when !string.IsNullOrWhiteSpace(block.Text) => $"【{block.Text}】",
        MediaContentKind.Image when !string.IsNullOrWhiteSpace(block.Url) => $"图片：{block.Url}",
        MediaContentKind.Video when !string.IsNullOrWhiteSpace(block.Url) => $"正文视频：{block.Url}",
        _ => block.Text,
    };

    public static string UnavailableImageText(MediaContentBlock block, int number)
    {
        var text = DisplayText(block);
        if (number > 0) text = $"#{number} {text}";
        return string.IsNullOrWhiteSpace(block.Caption) ? text : $"{text}\n{block.Caption}";
    }
}
