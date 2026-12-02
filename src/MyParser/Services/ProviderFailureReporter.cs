using MyParser.Provider.BiliBili.Models;
using MyParser.Provider.Douyin.Models;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Abstractions;
using Shirobot.Plugin.MyParser.CardRendering;

namespace Shirobot.Plugin.MyParser.Services;

internal sealed class ProviderFailureReporter(ProviderMessageSender messageSender, ProviderHostServices hostServices)
{
    public async Task ReportAsync(
        PluginConfig config,
        MessageEvent message,
        string providerName,
        ProviderFailureKind kind,
        Exception? exception = null,
        string? diagnosticContext = null)
    {
        var contextText = string.IsNullOrWhiteSpace(diagnosticContext) ? string.Empty
            : $", context={(config.DevelopmentMode ? diagnosticContext : FormatLogDetail(diagnosticContext))}";
        var log = $"MyParser provider failure: provider={providerName}, kind={kind}{contextText}";
        if (exception is not null)
        {
            var detail = config.DevelopmentMode ? exception.ToString() : FormatException(exception);
            log += $", exception={detail}";
            var cause = exception.GetBaseException();
            if (!config.DevelopmentMode && !ReferenceEquals(cause, exception))
                log += $", cause={FormatException(cause)}";
        }
        BotLog.Error(log);

        if (!config.SendProviderFailureMessages) return;
        if (!config.SendProviderFailureMessagesToGroups && message.Channel.Type is ChannelType.Group or ChannelType.Thread)
            return;
        if (config.SendProviderFailureCards
            && await TrySendFailureCardAsync(config, message, providerName, kind, exception).ConfigureAwait(false))
            return;

        if (kind == ProviderFailureKind.MediaDelivery && exception is MediaDeliveryFailure delivery)
        {
            var (title, description, hint) = delivery.Describe(message.Platform);
            await messageSender.ReplyTextAsync(config, message, $"{providerName}：{title}。{description} {hint}")
                .ConfigureAwait(false);
            return;
        }

        var messageText = kind switch
        {
            ProviderFailureKind.Parse => $"{providerName}解析失败，请稍后重试。",
            ProviderFailureKind.Timeout => $"{providerName}请求超时，请稍后重试。",
            ProviderFailureKind.AuthenticationRequired => $"{providerName}需要有效登录态或 Cookie，请检查插件配置。",
            ProviderFailureKind.UnsupportedContent when string.Equals(providerName, "抖音", StringComparison.OrdinalIgnoreCase)
                => "暂不支持该抖音作品类型，目前支持公开的视频和图集。",
            ProviderFailureKind.UnsupportedContent => $"{providerName}暂不支持此内容类型。",
            ProviderFailureKind.MediaDelivery => $"{providerName}内容已解析，但媒体发送未完成。",
            _ => (string.IsNullOrWhiteSpace(config.ProviderFailureMessageTemplate)
                    ? "{provider}处理失败，请稍后重试。"
                    : config.ProviderFailureMessageTemplate)
                .Replace("{provider}", providerName, StringComparison.OrdinalIgnoreCase),
        };
        if (exception is HttpRequestException { StatusCode: { } status })
            messageText += $"（HTTP {(int)status}）";
        await messageSender.ReplyTextAsync(config, message, messageText).ConfigureAwait(false);
    }

    private static string FormatException(Exception exception) =>
        $"{exception.GetType().FullName}: {FormatLogDetail(exception.Message)}";

    private static string FormatLogDetail(string detail)
    {
        var line = detail.ReplaceLineEndings(" ");
        return line.Length > 160 ? line[..160] + "…" : line;
    }

    private async Task<bool> TrySendFailureCardAsync(
        PluginConfig config, MessageEvent message, string providerName, ProviderFailureKind kind, Exception? exception)
    {
        var isDouyin = string.Equals(providerName, "抖音", StringComparison.Ordinal);
        var isBilibili = string.Equals(providerName, "Bilibili", StringComparison.OrdinalIgnoreCase);
        var providerId = isDouyin ? "douyin" : isBilibili ? "bilibili" : "provider";
        try
        {
            using var illustration = ProviderFailureCard.LoadIllustration(isDouyin,
                exception is BilibiliVideoUnavailableException or DouyinContentUnavailableException,
                loginRequired: kind == ProviderFailureKind.AuthenticationRequired,
                isGeneric: !isDouyin && !isBilibili);
            var model = isDouyin ? DescribeDouyinFailure(kind, exception, illustration)
                : isBilibili ? DescribeBilibiliFailure(kind, exception, illustration)
                : DescribeGenericFailure(config, providerName, kind, exception, illustration);
            if (kind == ProviderFailureKind.MediaDelivery && exception is MediaDeliveryFailure delivery)
            {
                var (title, description, hint) = delivery.Describe(message.Platform);
                model = model with { Title = title, Description = description, Hint = hint };
            }
            var uri = await hostServices.RenderCardUriAsync<ProviderFailureCard>(model, providerId, "failure")
                .ConfigureAwait(false);
            var image = new ImageSegment(uri) { Summary = $"{model.Title}：{model.Description}" };
            MessageSegment[] segments = config.QuoteReply && !string.IsNullOrEmpty(message.MessageId)
                ? [new QuoteSegment(message.MessageId), image]
                : [image];
            var sent = await messageSender.SendSegmentsAsync(message, segments).ConfigureAwait(false);
            if (sent.IsSuccess) return true;
            BotLog.Warning($"MyParser {providerName} failure card delivery was rejected; falling back to text.");
        }
        catch (Exception ex)
        {
            BotLog.Warning($"MyParser {providerName} failure card unavailable ({ex.GetType().Name}); falling back to text.");
        }

        return false;
    }

    private static ProviderFailureCardViewModel DescribeGenericFailure(PluginConfig config, string providerName,
        ProviderFailureKind kind, Exception? exception, Avalonia.Media.Imaging.Bitmap illustration)
    {
        var (category, title, description, hint) = kind switch
        {
            ProviderFailureKind.AuthenticationRequired => ("登录状态", "登录态不可用",
                "解析此内容需要登录。", $"请联系管理员检查{providerName}的登录配置。"),
            ProviderFailureKind.Timeout => ("请求超时", "请求超时",
                "未能及时取得作品数据。", "请稍后重试。"),
            ProviderFailureKind.UnsupportedContent => ("内容类型", "暂不支持此内容",
                "插件暂不支持这种作品。", "可直接打开原链接。"),
            ProviderFailureKind.MediaDelivery => ("媒体发送", "媒体发送未完成",
                "作品已解析，但媒体处理或发送未完成。", "请稍后重试，或打开原链接。"),
            _ when exception is HttpRequestException { StatusCode: { } status } => ("HTTP 请求", "请求未成功",
                $"请求返回 HTTP {(int)status}。", "请确认原链接能否打开。"),
            _ when exception is HttpRequestException => ("网络连接", "连接失败",
                "未能取得可用响应。", "请稍后重试。"),
            ProviderFailureKind.Parse => ("作品解析", "解析失败",
                "未能读取完整的作品信息。", "可尝试重新发送完整链接。"),
            _ => ("处理异常", "内容处理失败", "暂时无法确定失败原因。",
                string.IsNullOrWhiteSpace(config.ProviderFailureMessageTemplate)
                    ? "持续失败请联系管理员。"
                    : config.ProviderFailureMessageTemplate.Replace("{provider}", providerName, StringComparison.OrdinalIgnoreCase)),
        };
        return new ProviderFailureCardViewModel(illustration, false, category, title, description, hint, providerName);
    }

    private static ProviderFailureCardViewModel DescribeDouyinFailure(
        ProviderFailureKind kind, Exception? exception, Avalonia.Media.Imaging.Bitmap illustration)
    {
        var (category, title, description, hint) = kind switch
        {
            ProviderFailureKind.AuthenticationRequired => ("登录状态", "抖音登录态不可用",
                "解析此内容需要登录。", "请联系管理员检查抖音 Cookie。"),
            ProviderFailureKind.Timeout => ("请求超时", "抖音解析请求超时",
                "未能及时取得作品数据。", "请稍后重试。"),
            ProviderFailureKind.UnsupportedContent => ("内容类型", "暂不支持此内容",
                "插件暂不支持这种作品。", "可在抖音打开原链接。"),
            ProviderFailureKind.MediaDelivery => ("媒体发送", "媒体发送未完成",
                "作品已解析，但媒体处理或发送未完成。", "请稍后重试，或打开原链接。"),
            ProviderFailureKind.Parse when exception is DouyinContentUnavailableException => ("作品状态", "作品已失效",
                "抖音作品页面已无法访问。", "请检查原链接。"),
            _ when exception is HttpRequestException { StatusCode: { } status } => ("HTTP 请求", "解析请求未成功",
                $"请求返回 HTTP {(int)status}。", "请稍后重试。"),
            _ when exception is HttpRequestException => ("网络连接", "解析请求连接失败",
                "插件未能取得可用响应。", "请稍后重试。"),
            ProviderFailureKind.Parse => ("作品解析", "未能解析抖音内容",
                "插件未能读取完整的作品信息。", "可尝试重新发送完整链接。"),
            _ => ("处理异常", "抖音内容处理失败",
                "暂时无法确定失败原因。", "持续失败请联系管理员。"),
        };
        return new ProviderFailureCardViewModel(illustration, true, category, title, description, hint);
    }

    private static ProviderFailureCardViewModel DescribeBilibiliFailure(
        ProviderFailureKind kind, Exception? exception, Avalonia.Media.Imaging.Bitmap illustration)
    {
        var (category, title, description, hint) = kind switch
        {
            ProviderFailureKind.AuthenticationRequired => ("登录状态", "B 站登录态不可用",
                "解析此内容需要登录。", "请联系管理员检查 B 站 Cookie。"),
            ProviderFailureKind.Timeout => ("请求超时", "等待 B 站响应超时",
                "未能及时收到 B 站响应。", "请稍后重试。"),
            ProviderFailureKind.UnsupportedContent => ("内容类型", "暂不支持此内容",
                "插件暂不支持这种作品。", "可在 B 站打开原链接。"),
            ProviderFailureKind.MediaDelivery => ("媒体发送", "媒体发送未完成",
                "作品已解析，但媒体处理或发送未完成。", "请稍后重试，或打开原链接。"),
            _ when exception is HttpRequestException { StatusCode: { } status } => ("HTTP 请求", "B 站请求未成功",
                $"请求返回 HTTP {(int)status}。", "请确认原链接能否打开。"),
            _ when exception is HttpRequestException => ("网络连接", "暂时连不上 B 站",
                "连接 B 站时遇到网络错误。", "请稍后重试。"),
            ProviderFailureKind.Parse when exception is BilibiliVideoUnavailableException => ("作品状态", "视频已失效",
                "视频不存在或当前不可见。", "请检查原链接。"),
            ProviderFailureKind.Parse when exception is BilibiliParseException
                && exception.Message.StartsWith("B站接口错误 ", StringComparison.Ordinal) => ("上游接口", "B 站接口返回错误",
                "作品可能不可见或暂时无法访问。", "请确认原链接能否打开。"),
            ProviderFailureKind.Parse when exception is BilibiliParseException
                && exception.Message.StartsWith("播放接口未返回可用的 DASH 视频流", StringComparison.Ordinal) => ("播放接口", "没有找到可用播放流",
                "已识别视频，但未获取到播放流。", "请在 B 站确认能否播放。"),
            ProviderFailureKind.Parse => ("作品解析", "未能解析 B 站内容",
                "插件未能读取完整的作品信息。", "可尝试重新发送完整链接。"),
            _ => ("处理异常", "B 站内容处理失败",
                "暂时无法确定失败原因。", "持续失败请联系管理员。"),
        };
        return new ProviderFailureCardViewModel(illustration, false, category, title, description, hint);
    }
}
