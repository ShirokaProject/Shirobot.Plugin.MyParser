namespace Shirobot.Plugin.MyParser.Parsing;

public interface IParseProvider
{
    string Id { get; }
    string Name { get; }
    bool CanHandle(string text);
    Task<ParsedMedia> ParseAsync(string text, CancellationToken cancellationToken = default);

    async Task<ProviderParseResult> ParseWithResultAsync(string text, CancellationToken cancellationToken = default) =>
        new(await ParseAsync(text, cancellationToken).ConfigureAwait(false));
}

public readonly record struct ProviderParseResult(ParsedMedia? Media, string? FailureReason = null);
