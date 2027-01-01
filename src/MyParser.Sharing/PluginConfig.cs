using ShiroBot.SDK.Config;
using Shirobot.Plugin.MyParser.Parsing;

namespace Shirobot.Plugin.MyParser;

public sealed class PluginConfig
{
    [ConfigField("回复时引用原消息。", Label = "引用回复")]
    public bool QuoteReply { get; set; } = false;

    [ConfigField("关闭后仅记录日志。", Label = "发送错误提示")]
    public bool SendProviderFailureMessages { get; set; } = true;

    [ConfigField("关闭后群聊只记日志，不影响私聊。", Label = "群聊错误提示")]
    public bool SendProviderFailureMessagesToGroups { get; set; } = true;

    [ConfigField("关闭后改发文字。", Label = "发送看板娘卡片")]
    public bool SendProviderFailureCards { get; set; } = true;

    [ConfigField("支持 {provider} 占位符。", Label = "错误提示模板", Placeholder = "{provider}处理失败，请稍后重试。")]
    public string ProviderFailureMessageTemplate { get; set; } = "{provider}处理失败，请稍后重试。";

    [ConfigField("供已开启代理的平台共用。留空时使用系统网络设置。", Label = "HTTP 代理", Placeholder = "http://127.0.0.1:7890")]
    public string HttpProxy { get; set; } = string.Empty;

    [ConfigField("网络请求的时间上限。", Label = "请求超时（秒）", Min = 5, Max = 300)]
    public int RequestTimeoutSeconds { get; set; } = 15;

    [ConfigField("作品解析和短链接请求的额外重试次数。默认 2 次（最多尝试 3 次），0 为不重试。", Label = "解析网络重试次数", Min = 0, Max = 5)]
    public int NetworkRetryCount { get; set; } = 2;

    [ConfigField("图片、媒体探测及支持续传的音视频分片的额外重试次数。不从头重试不支持续传的音视频。0 为不重试。", Label = "媒体下载重试次数", Min = 0, Max = 3)]
    public int MediaDownloadRetryCount { get; set; } = 1;

    [ConfigField("视频或直播下载失败后最多换几个备用源。换源可能重新下载，0 为不换源。", Label = "媒体备用下载源上限", Min = 0, Max = 5)]
    public int MediaDownloadFallbackCount { get; set; } = 1;

    [ConfigField("达到上限后跳过新消息。", Label = "待处理任务上限", Min = 1, Max = 4096)]
    public int MaxPendingParseTasks { get; set; } = 64;

    [ConfigField("在同一个会话中，短时间内只处理一次相同作品和解析模式。", Label = "解析防抖")]
    public bool EnableParseDebounce { get; set; } = true;

    [ConfigField("同一文本或作品可再次触发解析前的等待时间，重复触发会重置窗口，默认 3 秒。", Label = "解析防抖（秒）", Min = 1, Max = 300)]
    public int ParseDebounceSeconds { get; set; } = 3;

    [ConfigField("短时间内连续触发解析防抖时，临时拉黑该发送者并直接跳过消息。设为 0 关闭。", Label = "刷屏拉黑（秒）", Min = 0, Max = 3600)]
    public int ParseSpamBlockSeconds { get; set; } = 60;

    [ConfigField("所有平台仅发送预览卡片，跳过详细内容下载，并在日志中输出待下载链接。", Label = "开发模式")]
    public bool DevelopmentMode { get; set; } = false;

    // 媒体
    [ConfigField("控制各平台封面，不影响正文图片。", Label = "【媒体】发送封面")]
    public bool SendCoverImages { get; set; } = true;

    [ConfigField("发送可直接播放的视频。", Label = "【媒体】发送视频")]
    public bool SendVideoSegment { get; set; } = true;

    [ConfigField("将视频上传为聊天文件。", Label = "【媒体】上传视频文件")]
    public bool UploadVideoAsFile { get; set; } = false;

    [ConfigField("开启文件上传后，仅在视频发送失败时上传。", Label = "【媒体】失败时才上传")]
    public bool UploadVideoAsFileOnlyOnVideoSendFailure { get; set; } = true;

    [ConfigField("0 = Base64，1 = File，2 = HTTP", Label = "【媒体】发送协议", Min = 0, Max = 2)]
    public int FileProtocol { get; set; } = 1;

    [ConfigField("单个视频的下载大小上限。", Label = "【媒体】下载上限（MB）", Min = 1, Max = 51200)]
    public int MaxVideoDownloadMegabytes { get; set; } = 1024;

    [ConfigField("超过下载上限时尝试较低画质。", Label = "【媒体】超限降画质")]
    public bool AutoFallbackQualityBySize { get; set; } = true;

    [ConfigField("0 使用下载器默认值。", Label = "【媒体】下载线程数", Min = 0, Max = 64)]
    public int ParallelDownloadThreads { get; set; } = 0;

    [ConfigField("选择视频流时优先更高帧率。", Label = "【媒体】优先高帧率")]
    public bool PreferHighFps { get; set; } = true;

    [ConfigField("0 = H265，1 = H264，2 = AV1", Label = "【媒体】优先视频编码")]
    public PreferredVideoCodec PreferredVideoCodec { get; set; } = PreferredVideoCodec.H265;

    [ConfigField("关闭后尝试发送 MP3 语音；官方 QQ 始终使用分段 Silk。", Label = "【媒体】Silk 编码")]
    public bool EnableSilkEncoding { get; set; } = true;

    [ConfigField("留空自动查找。部分处理需要 ffprobe。", Label = "【媒体】FFmpeg 路径", Placeholder = "ffmpeg")]
    public string FfmpegPath { get; set; } = string.Empty;

    // Bilibili
    [ConfigField("解析和媒体下载使用通用设置中的 HTTP 代理。关闭或未填写地址时使用系统网络设置。", Label = "【Bilibili】使用代理")]
    public bool BilibiliUseProxy { get; set; }

    [ConfigField("识别聊天中的链接。", Label = "【Bilibili】自动解析")]
    public bool AutoParseBilibiliLinks { get; set; } = true;

    [ConfigField("发送视频、番剧和直播封面。", Label = "【Bilibili】发送封面")]
    public bool SendBilibiliVideoCover { get; set; } = true;

    [ConfigField("随视频发送热门评论卡片。", Label = "【Bilibili】发送评论")]
    public bool BilibiliFetchComments { get; set; } = true;

    [ConfigField("每个视频获取的热门评论上限。", Label = "【Bilibili】评论数量", Min = 0, Max = 30)]
    public int BilibiliCommentCount { get; set; } = 10;

    [ConfigField("分 P 总览的封面数量上限。", Label = "【Bilibili】分 P 封面上限", Min = 0, Max = 200)]
    public int BilibiliMultiPageCoverImageLimit { get; set; } = 50;

    [ConfigField("尝试发送直播回溯片段。", Label = "【Bilibili】直播回溯")]
    public bool SendBilibiliLiveReplayClip { get; set; } = true;

    [ConfigField("回溯片段的目标时长。", Label = "【Bilibili】回溯时长（秒）", Min = 3, Max = 3000)]
    public int BilibiliLiveReplayClipSeconds { get; set; } = 30;

    [ConfigField("回溯片段的下载大小上限。", Label = "【Bilibili】回溯上限（MB）", Min = 1, Max = 2048)]
    public int BilibiliLiveReplayClipMaxMegabytes { get; set; } = 256;

    [ConfigField("普通 CDN 优先，PCDN 兜底。", Label = "【Bilibili】优先普通 CDN")]
    public bool BilibiliBlockPcdn { get; set; } = true;

    // 抖音
    [ConfigField("解析和媒体下载使用通用设置中的 HTTP 代理。关闭或未填写地址时使用系统网络设置。", Label = "【抖音】使用代理")]
    public bool DouyinUseProxy { get; set; }

    [ConfigField("识别聊天中的链接。", Label = "【抖音】自动解析")]
    public bool AutoParseDouyinLinks { get; set; } = true;

    [ConfigField("发送作品和直播间封面卡片。", Label = "【抖音】发送封面")]
    public bool SendDouyinCover { get; set; } = true;

    [ConfigField("尝试发送直播回溯片段。", Label = "【抖音】直播回溯")]
    public bool SendDouyinLiveReplayClip { get; set; } = true;

    [ConfigField("回溯片段的目标时长。", Label = "【抖音】回溯时长（秒）", Min = 3, Max = 3000)]
    public int DouyinLiveReplayClipSeconds { get; set; } = 30;

    [ConfigField("回溯片段的下载大小上限。", Label = "【抖音】回溯上限（MB）", Min = 1, Max = 2048)]
    public int DouyinLiveReplayClipMaxMegabytes { get; set; } = 256;

    [ConfigField("发送热门评论。需要有效 Cookie。", Label = "【抖音】发送评论")]
    public bool DouyinFetchComments { get; set; } = true;

    [ConfigField("每个作品获取的热门评论上限。", Label = "【抖音】评论数量", Min = 0, Max = 50)]
    public int DouyinCommentCount { get; set; } = 10;

    [ConfigField("识别分享口令并解析作品或文章。", Label = "【抖音】解析口令图文")]
    public bool DouyinParseShareCommandArticle { get; set; } = true;

    // 小黑盒
    [ConfigField("解析和媒体下载使用通用设置中的 HTTP 代理。关闭或未填写地址时使用系统网络设置。", Label = "【小黑盒】使用代理")]
    public bool HeyboxUseProxy { get; set; }

    [ConfigField(Label = "【小黑盒】启用解析")]
    public bool EnableHeybox { get; set; } = true;

    [ConfigField("识别聊天中的链接。", Label = "【小黑盒】自动解析")]
    public bool AutoParseHeyboxLinks { get; set; } = true;

    [ConfigField("发送文章封面。", Label = "【小黑盒】发送封面")]
    public bool SendHeyboxCover { get; set; } = true;

    // 网易云音乐
    [ConfigField("解析和媒体下载使用通用设置中的 HTTP 代理。关闭或未填写地址时使用系统网络设置。", Label = "【网易云音乐】使用代理")]
    public bool NetEaseCloudMusicUseProxy { get; set; }

    [ConfigField("控制歌曲解析和 #wyy 搜索。", Label = "【网易云音乐】启用解析")]
    public bool EnableNetEaseCloudMusic { get; set; } = true;

    [ConfigField("识别聊天中的歌曲链接。", Label = "【网易云音乐】自动解析")]
    public bool AutoParseNetEaseCloudMusicLinks { get; set; } = true;

    [ConfigField(Label = "【网易云音乐】发送歌曲卡片")]
    public bool SendNetEaseCloudMusicIntroCard { get; set; } = true;

    [ConfigField("开启时优先发送群语音；关闭时直接上传歌曲文件。", Label = "【网易云音乐】优先发送 QQ 群语音")]
    public bool PreferNetEaseCloudMusicGroupVoice { get; set; } = true;

    [ConfigField("普通 QQ 会话解析网易云单曲时发送 QQ 音乐卡片；关闭或未填写音卡签名地址时不发送。", Label = "【网易云音乐】发送 QQ 音乐卡片")]
    public bool SendNetEaseCloudMusicQqCard { get; set; } = true;

    [ConfigField("填写受信任的 music-card-sign 完整地址后，普通 QQ 会话解析网易云单曲时会将播放和封面链接交给该服务。留空关闭。", Label = "【网易云音乐】音卡签名地址", Placeholder = "https://example.com/sign/music")]
    public string MusicCardSignUrl { get; set; } = string.Empty;

    [ConfigField("可选 headers、query 或 json，推荐 headers。", Label = "【网易云音乐】音卡签名鉴权位置")]
    public string MusicCardSignAuthLocation { get; set; } = "headers";

    [ConfigField("签名接口鉴权参数名。", Label = "【网易云音乐】音卡签名鉴权名称")]
    public string MusicCardSignAuthKey { get; set; } = string.Empty;

    [ConfigField("签名接口鉴权参数值。", Label = "【网易云音乐】音卡签名鉴权值")]
    public string MusicCardSignAuthValue { get; set; } = string.Empty;

    [ConfigField("可选，格式为 appid/appname/appsign。留空默认使用网易云音乐（100495085/com.netease.cloudmusic/da6b069da1e2982db3e386233f68d76d）。", Label = "【网易云音乐】音卡自定义平台", Placeholder = "100495085/com.netease.cloudmusic/da6b069da1e2982db3e386233f68d76d")]
    public string MusicCardSignPlatform { get; set; } = string.Empty;

    // 微信视频号
    [ConfigField("解析和媒体下载使用通用设置中的 HTTP 代理。关闭或未填写地址时使用系统网络设置。", Label = "【微信视频号】使用代理")]
    public bool WeixinChannelsUseProxy { get; set; }

    [ConfigField("识别聊天中的链接。", Label = "【微信视频号】自动解析")]
    public bool AutoParseWeixinChannelsLinks { get; set; } = true;

    [ConfigField(Label = "【微信视频号】发送封面")]
    public bool SendWeixinChannelsCover { get; set; } = true;

    // YouTube
    [ConfigField("解析和媒体下载使用通用设置中的 HTTP 代理。关闭或未填写地址时使用系统网络设置。", Label = "【YouTube】使用代理")]
    public bool YouTubeUseProxy { get; set; } = true;

    [ConfigField("需同时开启下方二次确认开关才会真正生效；未确认时拒绝自动解析、#解析、#纯净 与短链展开。", Label = "【YouTube】自动解析")]
    public bool AutoParseYouTubeLinks { get; set; } = false;

    [ConfigField("【高风险二次确认】在 QQ 群发送 YouTube 链接存在封号风险。仅在同时开启“自动解析”和本开关后才允许处理 YouTube 链接；默认关闭。", Label = "【YouTube】确认启用（已知晓风险）")]
    public bool ConfirmEnableYouTube { get; set; } = false;

    [ConfigField("仅机器人所有者和管理员可触发。", Label = "【YouTube】仅管理员触发")]
    public bool YouTubeAdminOnly { get; set; } = true;

    [ConfigField(Label = "【YouTube】发送封面")]
    public bool SendYouTubeCover { get; set; } = true;

    // X
    [ConfigField("解析和媒体下载使用通用设置中的 HTTP 代理。关闭或未填写地址时使用系统网络设置。", Label = "【X】使用代理")]
    public bool XUseProxy { get; set; } = true;

    [ConfigField("需同时开启下方二次确认开关才会真正生效；未确认时拒绝自动解析、#解析、#纯净 与短链展开。", Label = "【X】自动解析")]
    public bool AutoParseXLinks { get; set; } = false;

    [ConfigField("【高风险二次确认】在 QQ 群发送 X 链接存在封号风险。仅在同时开启“自动解析”和本开关后才允许处理 X 链接；默认关闭。", Label = "【X】确认启用（已知晓风险）")]
    public bool ConfirmEnableX { get; set; } = false;

    [ConfigField(Label = "【X】发送封面")]
    public bool SendXCover { get; set; } = true;

    // 评论
    [ConfigField("每条评论下的回复上限，0 为不展示。", Label = "【评论】展示回复数", Min = 0, Max = 3)]
    public int CommentReplyPreviewCount { get; set; } = 2;

    [ConfigField("优先收录带图评论，仍按热度排序。", Label = "【评论】优先带图")]
    public bool PreferCommentsWithImages { get; set; } = false;

    public bool IsVideoDeliveryEnabled() => !DevelopmentMode && SendVideoSegment;
    public bool IsVideoFileUploadEnabled() => !DevelopmentMode && UploadVideoAsFile;
    public bool IsBilibiliLiveReplayEnabled() => !DevelopmentMode && SendBilibiliLiveReplayClip;
    public bool IsDouyinLiveReplayEnabled() => !DevelopmentMode && SendDouyinLiveReplayClip;

    internal bool IsPlatformEnabled(SharePlatform platform) => platform switch
    {
        SharePlatform.Heybox => EnableHeybox,
        SharePlatform.NetEase => EnableNetEaseCloudMusic,
        SharePlatform.YouTube => AutoParseYouTubeLinks && ConfirmEnableYouTube,
        SharePlatform.X => AutoParseXLinks && ConfirmEnableX,
        _ => true,
    };

    public string? GetHttpProxy(string platform) => GetHttpProxy(PlatformId(platform));

    internal string? GetHttpProxy(SharePlatform? platform)
    {
        var address = HttpProxy;
        if (string.IsNullOrWhiteSpace(address)) return null;
        var enabled = platform switch
        {
            SharePlatform.Bilibili => BilibiliUseProxy,
            SharePlatform.Douyin => DouyinUseProxy,
            SharePlatform.NetEase => NetEaseCloudMusicUseProxy,
            SharePlatform.Heybox => HeyboxUseProxy,
            SharePlatform.Weixin => WeixinChannelsUseProxy,
            SharePlatform.YouTube => YouTubeUseProxy,
            SharePlatform.X => XUseProxy,
            _ => true, // 外部平台沿用原有全局代理。
        };
        return enabled ? address : null;
    }

    // 下载请求用平台 ID，卡片和图片请求用平台显示名。
    private static SharePlatform? PlatformId(string platform) => platform.ToLowerInvariant() switch
    {
        var p when p.StartsWith("抖音") || p == "douyin" => SharePlatform.Douyin,
        var p when p.StartsWith("bilibili") => SharePlatform.Bilibili,
        var p when p.StartsWith("小黑盒") || p == "heybox" => SharePlatform.Heybox,
        var p when p.StartsWith("网易云音乐") || p is "netease" or "neteasecloudmusic" => SharePlatform.NetEase,
        var p when p.StartsWith("微信视频号") || p == "weixinchannels" => SharePlatform.Weixin,
        var p when p.StartsWith("youtube") => SharePlatform.YouTube,
        var p when p == "x" || p.StartsWith("x (") || p.StartsWith("twitter") => SharePlatform.X,
        _ => null,
    };

    public bool IsCoverEnabled(string platform) => SendCoverImages && (PlatformId(platform) switch
    {
        SharePlatform.Douyin => SendDouyinCover,
        SharePlatform.Bilibili => SendBilibiliVideoCover,
        SharePlatform.Heybox => SendHeyboxCover,
        SharePlatform.NetEase => SendNetEaseCloudMusicIntroCard,
        SharePlatform.Weixin => SendWeixinChannelsCover,
        SharePlatform.YouTube => SendYouTubeCover,
        SharePlatform.X => SendXCover,
        _ => true,
    });
}

public enum PreferredVideoCodec
{
    H265,
    H264,
    AV1
}
