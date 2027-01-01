using MyParser.Provider.BiliBili.Models;
using MyParser.Provider.Douyin.Models;
using ShiroBot.SDK.Models;

namespace Shirobot.Plugin.MyParser.Services;

internal sealed class ProviderFailureReporter(ProviderStatusSender statusSender)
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
            : $", context={(config.DevelopmentMode ? diagnosticContext : FailureLogDetails.SingleLine(diagnosticContext))}";
        var diagnosticId = FailureLogDetails.CreateDiagnosticId();
        var log = $"处理失败: diagnostic_id={diagnosticId}, provider={providerName}, kind={kind}, " +
            $"instance={message.InstanceId}, source_message_id={message.MessageId}, channel={message.Channel.Type}:{message.Channel.Id}";
        if (exception is MediaDeliveryFailure deliveryFailure)
        {
            log += $", delivery_stage={deliveryFailure.Stage}";
            if (deliveryFailure.FallbackUploadFailed) log += ", fallback_upload_failed=true";
        }
        log += contextText;
        var details = FailureLogDetails.Describe(exception, kind, out var publicReason, includeStack: config.DevelopmentMode);
        ParseTaskLog.Fail($"diagnostic_id={diagnosticId}, provider={providerName}, kind={kind}");
        ParseTaskLog.Error($"{log}, {details}");

        if (message.Channel.Type is ChannelType.Group or ChannelType.Thread)
        {
            var publicStatus = DescribePublicFailure(kind, exception, publicReason) with { DiagnosticId = diagnosticId };
            await statusSender.SendAsync(config, message, publicStatus).ConfigureAwait(false);
            return;
        }

        var status = providerName switch
        {
            "抖音" => DescribeDouyinFailure(kind, exception),
            _ when string.Equals(providerName, "Bilibili", StringComparison.OrdinalIgnoreCase)
                => DescribeBilibiliFailure(kind, exception),
            _ => DescribeGenericFailure(config, providerName, kind, exception),
        };
        status = status with
        {
            Unavailable = exception is BilibiliVideoUnavailableException or DouyinContentUnavailableException,
            LoginRequired = kind == ProviderFailureKind.AuthenticationRequired,
        };
        if (kind == ProviderFailureKind.MediaDelivery && exception is MediaDeliveryFailure delivery)
        {
            var (title, description, hint) = delivery.Describe(message.Platform);
            status = status with { Title = title, Description = description, Hint = hint };
        }
        await statusSender.SendAsync(config, message, status with { DiagnosticId = diagnosticId }).ConfigureAwait(false);
    }

    private static ProviderStatus DescribePublicFailure(ProviderFailureKind kind, Exception? exception, string? reason)
    {
        if (exception is MediaDeliveryFailure delivery)
        {
            var (mediaTitle, description, hint) = delivery.Describe(string.Empty);
            return new ProviderStatus("MyParser", "媒体发送", mediaTitle, WithReason(description, reason), hint);
        }

        var (category, title, descriptionText) = kind switch
        {
            ProviderFailureKind.AuthenticationRequired => ("登录状态", "登录态不可用", "此内容需要登录。"),
            ProviderFailureKind.Timeout => ("请求超时", "处理超时", "处理请求超过等待时间。"),
            ProviderFailureKind.UnsupportedContent => ("内容类型", "暂不支持此内容", "可通过原应用查看。"),
            ProviderFailureKind.MediaDelivery => ("媒体发送", "媒体发送失败", "媒体发送未完成。"),
            ProviderFailureKind.Parse => ("作品解析", "内容解析失败", "无法读取完整内容。"),
            _ => ("处理异常", "内容处理失败", "本次处理未完成。"),
        };
        return new ProviderStatus("MyParser", category, title, WithReason(descriptionText, reason), string.Empty);

        static string WithReason(string description, string? reason) =>
            string.IsNullOrWhiteSpace(reason) ? description : $"{description}\n{reason}。";
    }

    private static ProviderStatus DescribeGenericFailure(PluginConfig config, string providerName,
        ProviderFailureKind kind, Exception? exception)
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
        return new ProviderStatus(providerName, category, title, description, hint);
    }

    private static ProviderStatus DescribeDouyinFailure(ProviderFailureKind kind, Exception? exception)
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
        return new ProviderStatus("抖音", category, title, description, hint, ProviderStatusStyle.Douyin);
    }

    private static ProviderStatus DescribeBilibiliFailure(ProviderFailureKind kind, Exception? exception)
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
        return new ProviderStatus("Bilibili", category, title, description, hint, ProviderStatusStyle.Bilibili);
    }
}
