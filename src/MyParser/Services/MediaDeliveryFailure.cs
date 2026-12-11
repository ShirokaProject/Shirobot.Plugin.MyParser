using System.Net.Http;
using ShiroBot.SDK.Models;
using Shirobot.Plugin.MyParser.Parsing;

namespace Shirobot.Plugin.MyParser.Services;

internal enum MediaDeliveryStage
{
    Download,
    LiveClip,
    Prepare,
    Send,
    Unconfirmed,
    AudioDelivery,
    ImageDelivery,
    Upload,
}

internal sealed class MediaDeliveryFailure(
    MediaDeliveryStage stage, Exception cause, bool fallbackUploadFailed = false) : Exception(cause.Message, cause),
    IProviderClassifiedException
{
    public ProviderFailureKind FailureKind => ProviderFailureKind.MediaDelivery;

    public bool IsUnconfirmed => stage == MediaDeliveryStage.Unconfirmed;

    public static MediaDeliveryFailure Unconfirmed() =>
        new(MediaDeliveryStage.Unconfirmed, new IOException("发送未返回消息 ID。"));

    public static MediaDeliveryFailure Image(string? error = null) =>
        new(MediaDeliveryStage.ImageDelivery, new IOException(error ?? "图片发送未返回有效的消息 ID。"));

    public static string EnsureImageSent(SentMessage sent)
    {
        if (!sent.IsSuccess) throw Image(sent.ErrorMessage);
        if (string.IsNullOrWhiteSpace(sent.MessageId)) throw Unconfirmed();
        return sent.MessageId;
    }

    public (string Title, string Description, string Hint) Describe(string platform)
    {
        var target = platform.StartsWith("qq", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(platform, "milky", StringComparison.OrdinalIgnoreCase)
            ? "QQ"
            : string.Equals(platform, "telegram", StringComparison.OrdinalIgnoreCase) ? "Telegram"
            : string.Equals(platform, "discord", StringComparison.OrdinalIgnoreCase) ? "Discord"
            : "当前会话";
        var (title, description, code) = stage switch
        {
            MediaDeliveryStage.Download => ("媒体下载失败", "作品已解析，但媒体文件未下载成功。", "MEDIA-DOWNLOAD"),
            MediaDeliveryStage.LiveClip => ("直播片段获取失败", "直播信息已解析，但未能生成回看片段。", "MEDIA-LIVE-CLIP"),
            MediaDeliveryStage.Prepare => ("视频准备失败", $"视频已下载，但未能准备好发往{target}的视频。", "MEDIA-PREPARE"),
            MediaDeliveryStage.Send => ($"视频发送到{target}失败", "视频已准备好，但消息发送失败。", "MEDIA-SEND"),
            MediaDeliveryStage.Unconfirmed => ($"未确认{target}收到消息", "发送没有返回消息 ID，无法确认是否送达。", "MEDIA-NO-ACK"),
            MediaDeliveryStage.AudioDelivery => ("音频投递失败", $"音频已下载，但未能完成编码或发往{target}。", "MEDIA-AUDIO"),
            MediaDeliveryStage.ImageDelivery => ($"图片发送到{target}失败", "作品已解析，但图片处理或上传未完成。", "IMAGE-SEND"),
            _ => ($"文件上传到{target}失败", "已取得媒体文件，但文件上传未完成。", "MEDIA-UPLOAD"),
        };
        if (fallbackUploadFailed) description += "备用文件上传也失败。";
        var httpCode = (InnerException as HttpRequestException)?.StatusCode;
        var detail = httpCode is { } status ? $" · HTTP {(int)status}" : "";
        return (title, description, $"诊断码：{code}{detail}");
    }
}
