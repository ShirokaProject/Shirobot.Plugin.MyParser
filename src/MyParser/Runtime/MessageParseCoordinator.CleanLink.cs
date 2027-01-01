using System.Net.Sockets;
using System.Text.RegularExpressions;
using ShiroBot.SDK.Models;
using Shirobot.Plugin.MyParser.Parsing;

namespace Shirobot.Plugin.MyParser;

internal sealed partial class MessageParseCoordinator
{
    internal static bool TryParseCleanLinkCommand(string text, out string shareText)
    {
        var command = CleanLinkCommandRegex().Match(text);
        shareText = command.Success ? text[command.Length..] : string.Empty;
        return command.Success;
    }

    private async Task HandleCleanLinkAsync(MessageEvent message, string text, CancellationToken cancellationToken)
    {
        string? cleaned = null;
        string? shareText;
        using (ParseTaskLog.BeginStage(ParseTaskStage.Parsing))
        {
            shareText = ShareLinkDomains.ExtractSupportedLink(text) is not null ? text : null;
            if (shareText is null && HasQuote(message))
                shareText = await ReadQuotedParseTextAsync(message, cancellationToken, requireSupportedLink: true)
                    .ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (shareText is null)
        {
            ParseTaskLog.Skip(ParseTaskLog.Reason("share_link_not_found", "没有找到可净化的支持平台链接"));
            await hostServices.ReplyTextAsync(config, message, "用法：#纯净 <支持平台分享链接>，或回复带支持平台链接的消息发送 #纯净。").ConfigureAwait(false);
            return;
        }
        if (await RejectDisallowedPlatformAsync(message, shareText, silent: false).ConfigureAwait(false))
            return;

        using (ParseTaskLog.BeginStage(ParseTaskStage.Parsing))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(config.RequestTimeoutSeconds, 5, 60)));
            try
            {
                cleaned = await ShareLinkCleaner.CleanTextAsync(shareText, config, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                && ex is HttpRequestException or SocketException or OperationCanceledException or UriFormatException)
            {
                DiagnosticLog.Warning($"短链接展开失败: error={ex.GetType().Name}");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (cleaned is null)
        {
            ParseTaskLog.Fail(ParseTaskLog.Reason("short_link_unresolved", "未能展开短链接"));
            await hostServices.ReplyTextAsync(config, message, "没能展开这条短链接，请试试直接发送打开后的完整链接。").ConfigureAwait(false);
            return;
        }

        var sent = await hostServices.ReplyTextAsync(config, message, cleaned).ConfigureAwait(false);
        if (!sent.IsSuccess) ParseTaskLog.Fail(ParseTaskLog.Reason("clean_link_send_failed", "纯净链接发送失败"));
    }

    [GeneratedRegex(@"^\s*#纯净(?=\s|$)(?:[ \t\u3000]+|\r?\n)?", RegexOptions.CultureInvariant)]
    private static partial Regex CleanLinkCommandRegex();
}
