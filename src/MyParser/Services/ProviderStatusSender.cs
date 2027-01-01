using ShiroBot.SDK.Models;
using Shirobot.Plugin.MyParser.CardRendering;

namespace Shirobot.Plugin.MyParser.Services;

internal enum ProviderStatusStyle { Generic, Bilibili, Douyin }

internal sealed record ProviderStatus(
    string ProviderName, string Category, string Title, string Description, string Hint,
    ProviderStatusStyle Style = ProviderStatusStyle.Generic,
    bool Unavailable = false, bool LoginRequired = false)
{
    public string? DiagnosticId { get; init; }
    public string DisplayHint => DiagnosticId is null ? Hint : $"{Hint}\n排查编号：{DiagnosticId}".TrimStart();
    public string Summary => $"{Title}：{Description}";
    public string Text => $"{Summary} {DisplayHint}".TrimEnd();
}

internal sealed class ProviderStatusSender(ProviderMessageSender messageSender, ProviderHostServices hostServices)
{
    public async Task SendAsync(PluginConfig config, MessageEvent message, ProviderStatus status)
    {
        if (!config.SendProviderFailureMessages) return;
        if (!config.SendProviderFailureMessagesToGroups && message.Channel.Type is ChannelType.Group or ChannelType.Thread)
            return;
        var cancellationToken = ParseResponseTracker.GetCancellationToken(message);
        cancellationToken.ThrowIfCancellationRequested();
        if (config.SendProviderFailureCards && await TrySendCardAsync(config, message, status, cancellationToken).ConfigureAwait(false))
            return;

        try
        {
            var sent = IsPublicFailure(message, status)
                ? await messageSender.SendSegmentsAsync(message, [new TextSegment(status.Text)]).ConfigureAwait(false)
                : await messageSender.ReplyTextAsync(config, message, status.Text).ConfigureAwait(false);
            LogReceipt(sent, status, "status_text");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            ParseTaskLog.Error($"文字提示发送失败: diagnostic_id={status.DiagnosticId}, provider={status.ProviderName}, stage=status_text, {FailureLogDetails.Describe(ex, includeStack: true)}");
        }
    }

    private async Task<bool> TrySendCardAsync(PluginConfig config, MessageEvent message, ProviderStatus status,
        CancellationToken cancellationToken)
    {
        var stage = "status_card_render";
        try
        {
            var isDouyin = status.Style == ProviderStatusStyle.Douyin;
            var isGeneric = status.Style == ProviderStatusStyle.Generic;
            using var illustration = ProviderFailureCard.LoadIllustration(
                isDouyin, status.Unavailable, status.LoginRequired, isGeneric);
            var model = new ProviderFailureCardViewModel(illustration, isDouyin, status.Category,
                status.Title, status.Description, status.DisplayHint, isGeneric ? status.ProviderName : null);
            var providerId = status.Style switch
            {
                ProviderStatusStyle.Bilibili => "bilibili",
                ProviderStatusStyle.Douyin => "douyin",
                _ => "provider",
            };
            var uri = await hostServices.RenderCardUriAsync<ProviderFailureCard>(model, providerId, "status", cancellationToken)
                .ConfigureAwait(false);
            stage = "status_card_send";
            var image = new ImageSegment(uri) { Summary = status.Summary };
            MessageSegment[] segments = config.QuoteReply && !IsPublicFailure(message, status) && !string.IsNullOrEmpty(message.MessageId)
                ? [new QuoteSegment(message.MessageId), image]
                : [image];
            var sent = await messageSender.SendSegmentsAsync(message, segments).ConfigureAwait(false);
            LogReceipt(sent, status, stage);
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            ParseTaskLog.Warning($"提示卡片未能发送，改发文字: diagnostic_id={status.DiagnosticId}, provider={status.ProviderName}, stage={stage}, {FailureLogDetails.Describe(ex, includeStack: true)}");
            return false;
        }
    }

    private static bool IsPublicFailure(MessageEvent message, ProviderStatus status) =>
        status.DiagnosticId is not null && message.Channel.Type is ChannelType.Group or ChannelType.Thread;

    private static void LogReceipt(SentMessage sent, ProviderStatus status, string stage)
    {
        DeliveryResponseException.EnsureAccepted(sent, stage);
        if (string.IsNullOrWhiteSpace(sent.MessageId))
        {
            var reason = ParseTaskLog.Reason("delivery_unconfirmed", "适配器未返回消息 ID，无法确认提示是否送达");
            ParseTaskLog.Warning($"提示送达未确认: diagnostic_id={status.DiagnosticId}, provider={status.ProviderName}, stage={stage}, {reason}");
            return;
        }
        ParseTaskLog.Info($"操作提示已发送: diagnostic_id={status.DiagnosticId}, provider={status.ProviderName}, stage={stage}, title={status.Title}");
    }
}
