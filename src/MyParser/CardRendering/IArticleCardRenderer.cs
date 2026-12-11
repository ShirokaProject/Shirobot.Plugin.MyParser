using Shirobot.Plugin.MyParser.Parsing;

namespace Shirobot.Plugin.MyParser.CardRendering;

internal interface IArticleCardRenderer
{
    Task<IReadOnlyList<string>> RenderArticleAsync(ParsedMedia media, bool paginate, CancellationToken cancellationToken);
}
