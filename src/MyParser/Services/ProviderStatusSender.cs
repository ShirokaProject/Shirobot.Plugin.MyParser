using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Models;
using Shirobot.Plugin.MyParser.CardRendering;

namespace Shirobot.Plugin.MyParser.Services;

internal enum ProviderStatusStyle { Generic, Bilibili, Douyin }

internal sealed record ProviderStatus(
    string ProviderName, string Category, string Title, string Description, string Hint,
    ProviderStatusStyle Style = ProviderStatusStyle.Generic,
    bool Unavailable = false, bool LoginRequired = false)
{
    public string Summary => $"{Title}：{Description}";
    public string Text => $"{Summary} {Hint}".TrimEnd();
}

internal sealed class ProviderStatusSender(ProviderMessageSender messageSender, ProviderHostServices hostServices)
{
    public async Task SendAsync(PluginConfig config, MessageEvent message, ProviderStatus status)
    {
        if (!config.SendProviderFailureMessages) return;
        if (!config.SendProviderFailureMessagesToGroups && message.Channel.Type is ChannelType.Group or ChannelType.Thread)
            return;
        if (config.SendProviderFailureCards && await TrySendCardAsync(config, message, status).ConfigureAwait(false))
            return;
        await messageSender.ReplyTextAsync(config, message, status.Text).ConfigureAwait(false);
    }

    private async Task<bool> TrySendCardAsync(PluginConfig config, MessageEvent message, ProviderStatus status)
    {
        try
        {
            var isDouyin = status.Style == ProviderStatusStyle.Douyin;
            var isGeneric = status.Style == ProviderStatusStyle.Generic;
            using var illustration = ProviderFailureCard.LoadIllustration(
                isDouyin, status.Unavailable, status.LoginRequired, isGeneric);
            var model = new ProviderFailureCardViewModel(illustration, isDouyin, status.Category,
                status.Title, status.Description, status.Hint, isGeneric ? status.ProviderName : null);
            var providerId = status.Style switch
            {
                ProviderStatusStyle.Bilibili => "bilibili",
                ProviderStatusStyle.Douyin => "douyin",
                _ => "provider",
            };
            var uri = await hostServices.RenderCardUriAsync<ProviderFailureCard>(model, providerId, "status")
                .ConfigureAwait(false);
            var image = new ImageSegment(uri) { Summary = status.Summary };
            MessageSegment[] segments = config.QuoteReply && !string.IsNullOrEmpty(message.MessageId)
                ? [new QuoteSegment(message.MessageId), image]
                : [image];
            var sent = await messageSender.SendSegmentsAsync(message, segments).ConfigureAwait(false);
            if (sent.IsSuccess && !string.IsNullOrWhiteSpace(sent.MessageId)) return true;
            BotLog.Warning($"MyParser {status.ProviderName} status card rejected; falling back to text.");
        }
        catch (Exception ex)
        {
            BotLog.Warning($"MyParser {status.ProviderName} status card unavailable ({ex.GetType().Name}); falling back to text.");
        }
        return false;
    }
}
