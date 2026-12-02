using ShiroBot.SDK.Config;
using Shirobot.Plugin.MyParser.Parsing;

namespace Shirobot.Plugin.MyParser;

public sealed class PluginConfig
{
    [ConfigField("同时保留的解析任务上限（包括等待下载的任务）。达到上限时跳过新消息，防止持续积压占用内存。", Label = "最大待处理解析任务", Min = 1, Max = 4096)]
    public int MaxPendingParseTasks { get; set; } = 64;

    // 通用设置
    [ConfigField("启用开发模式时显示详细诊断日志，并只解析发送文本/卡片，不下载或发送视频。", Label = "【通用设置】开发模式")]
    public bool DevelopmentMode { get; set; } = false;

    [ConfigField("是否发送各平台封面图片和封面卡片，不影响正文图片。", Label = "【通用设置】发送封面（总开关）")]
    public bool SendCoverImages { get; set; } = true;

    [ConfigField("可选 HTTP/HTTPS 代理地址，例如 http://127.0.0.1:7890；留空使用系统网络设置。", Label = "HTTP 代理", Placeholder = "http://127.0.0.1:7890")]
    public string HttpProxy { get; set; } = string.Empty;

    [ConfigField("图片、卡片、视频和语音发送 URI 协议：0 = Base64，1 = File（默认），2 = Http。", Label = "媒体发送协议", Min = 0, Max = 2)]
    public int FileProtocol { get; set; } = 1;

    [ConfigField("单个视频最大下载大小，单位 MB。", Label = "最大视频下载 MB", Min = 1, Max = 51200)]
    public int MaxVideoDownloadMegabytes { get; set; } = 1024;

    [ConfigField("内置媒体处理不支持时使用的 FFmpeg；部分回退还需要 ffprobe。留空自动查找。", Label = "ffmpeg 路径", Placeholder = "ffmpeg")]
    public string FfmpegPath { get; set; } = string.Empty;

    [ConfigField("选择视频流时优先更高帧率。", Label = "优先高帧率")]
    public bool PreferHighFps { get; set; } = true;

    [ConfigField("用 FFmpeg 将 Live Photo 的原始照片合成定格帧。关闭时默认由 SharpMP4 直接定格视频末帧。", Label = "Live Photo 使用原始照片定格")]
    public bool UseFfmpegLivePhotoKeyFrame { get; set; }

    [ConfigField("优先视频编码：0 = H265，1 = H264，2 = AV1。", Label = "优先视频编码")]
    public PreferredVideoCodec PreferredVideoCodec { get; set; } = PreferredVideoCodec.H265;

    [ConfigField("网络请求超时时间，单位秒。", Label = "请求超时秒数", Min = 5, Max = 300)]
    public int RequestTimeoutSeconds { get; set; } = 15;

    [ConfigField("解析和媒体下载遇到连接重置、网络超时等瞬时错误时的额外静默重试次数。0 = 关闭；不重发已发送的消息。", Label = "网络失败静默重试次数", Min = 0, Max = 5)]
    public int NetworkRetryCount { get; set; } = 2;

    [ConfigField("Bilibili 主域名，逗号分隔，包含其子域名。", Label = "【Bilibili】主域名")]
    public string BilibiliLinkDomains { get; set; } = ShareLinkDomains.BilibiliSites;

    [ConfigField("Bilibili 短链域名，逗号分隔，仅填域名；留空禁用短链，不影响普通链接。", Label = "【Bilibili】短链域名")]
    public string BilibiliShortLinkDomains { get; set; } = ShareLinkDomains.DefaultBilibili;

    [ConfigField("抖音主域名，逗号分隔，包含其子域名。", Label = "【抖音】主域名")]
    public string DouyinLinkDomains { get; set; } = ShareLinkDomains.DouyinSites;

    [ConfigField("抖音短链域名，逗号分隔，仅填域名；留空禁用短链。", Label = "【抖音】短链域名")]
    public string DouyinShortLinkDomains { get; set; } = ShareLinkDomains.DefaultDouyin;

    [ConfigField("小黑盒主域名，逗号分隔，包含其子域名。", Label = "【小黑盒】主域名")]
    public string HeyboxLinkDomains { get; set; } = ShareLinkDomains.HeyboxSites;

    [ConfigField("小黑盒短链域名，逗号分隔，仅填域名。", Label = "【小黑盒】短链域名")]
    public string HeyboxShortLinkDomains { get; set; } = string.Empty;

    [ConfigField("网易云音乐主域名，逗号分隔。", Label = "【网易云音乐】主域名")]
    public string NetEaseLinkDomains { get; set; } = ShareLinkDomains.NetEaseSites;

    [ConfigField("网易云音乐短链域名，逗号分隔，仅填域名。", Label = "【网易云音乐】短链域名")]
    public string NetEaseShortLinkDomains { get; set; } = ShareLinkDomains.DefaultNetEase;

    [ConfigField("微信视频号主域名，逗号分隔。", Label = "【微信视频号】主域名")]
    public string WeixinLinkDomains { get; set; } = ShareLinkDomains.WeixinSites;

    [ConfigField("微信视频号自定义短链域名，逗号分隔，仅填域名。", Label = "【微信视频号】短链域名")]
    public string WeixinShortLinkDomains { get; set; } = string.Empty;

    [ConfigField("YouTube 主域名，逗号分隔。", Label = "【YouTube】主域名")]
    public string YouTubeLinkDomains { get; set; } = ShareLinkDomains.YouTubeSites;

    [ConfigField("YouTube 短链域名，逗号分隔，仅填域名。", Label = "【YouTube】短链域名")]
    public string YouTubeShortLinkDomains { get; set; } = ShareLinkDomains.DefaultYouTube;

    [ConfigField("X 主域名，逗号分隔。", Label = "【X】主域名")]
    public string XLinkDomains { get; set; } = ShareLinkDomains.XSites;

    [ConfigField("X 短链域名，逗号分隔，仅填域名。", Label = "【X】短链域名")]
    public string XShortLinkDomains { get; set; } = ShareLinkDomains.DefaultX;

    [ConfigField("回复解析结果时是否引用原消息。", Label = "引用回复")]
    public bool QuoteReply { get; set; } = false;

    [ConfigField("是否将 Provider 的统一错误提示发送到聊天。关闭后只记录错误日志。", Label = "发送解析错误提示")]
    public bool SendProviderFailureMessages { get; set; } = true;

    [ConfigField("通用 Provider 错误提示模板，支持 {provider} 占位符。", Label = "错误提示模板", Placeholder = "{provider}处理失败，请稍后重试。")]
    public string ProviderFailureMessageTemplate { get; set; } = "{provider}处理失败，请稍后重试。";

    [ConfigField("是否下载并发送 VideoSegment。关闭后仍可发送封面卡片和正文内容，不发送视频。", Label = "发送 VideoSegment")]
    public bool SendVideoSegment { get; set; } = true;

    public bool IsVideoDeliveryEnabled() => !DevelopmentMode && SendVideoSegment;
    public bool IsVideoFileUploadEnabled() => !DevelopmentMode && UploadVideoAsFile;
    public bool IsBilibiliLiveReplayEnabled() => !DevelopmentMode && SendBilibiliLiveReplayClip;

    [ConfigField("是否上传视频为群/私聊文件。", Label = "上传视频文件")]
    public bool UploadVideoAsFile { get; set; } = false;

    [ConfigField("仅当 VideoSegment 发送失败时才上传视频文件。", Label = "失败时才上传文件")]
    public bool UploadVideoAsFileOnlyOnVideoSendFailure { get; set; } = true;

    [ConfigField("视频超过大小限制时是否自动降级尝试较低画质。", Label = "超限自动降画质")]
    public bool AutoFallbackQualityBySize { get; set; } = true;

    [ConfigField("是否在日志中输出选择到的视频清晰度与编码信息。", Label = "记录画质选择日志")]
    public bool LogSelectedQualityInfo { get; set; } = true;

    [ConfigField("是否记录视频下载进度日志。", Label = "记录下载进度")]
    public bool LogDownloadProgress { get; set; } = true;

    [ConfigField("并行下载线程数：0 使用 LightDl 默认值，1–64 使用指定线程数。", Label = "并行下载线程数", Min = 0, Max = 64)]
    public int ParallelDownloadThreads { get; set; } = 0;

    [ConfigField("是否将抖音图文音乐和网易云音乐编码为 Silk 语音；关闭后直接尝试发送 MP3 语音。", Label = "启用 Silk 编码")]
    public bool EnableSilkEncoding { get; set; } = true;

    // 评论卡片（抖音 / Bilibili 共用）
    [ConfigField("评论卡片上每条评论下方最多展示的楼中楼回复条数，0 = 不展示（仍显示回复总数）。", Label = "【评论】展示回复条数", Min = 0, Max = 3)]
    public int CommentReplyPreviewCount { get; set; } = 2;

    [ConfigField("挑选热门评论时优先选取带图片的评论：会多拉取几页候选，带图评论先入选，剩余名额按热度补齐，最终仍按热度排序。", Label = "【评论】优先选取带图评论")]
    public bool PreferCommentsWithImages { get; set; } = false;

    // 抖音
    [ConfigField("是否自动解析聊天中的抖音链接。", Label = "【抖音】自动解析抖音链接")]
    public bool AutoParseDouyinLinks { get; set; } = true;

    [ConfigField("是否发送抖音作品封面卡片。", Label = "【抖音】发送抖音封面")]
    public bool SendDouyinCover { get; set; } = true;

    [ConfigField("解析抖音作品时是否获取并发送热门评论。需要有效的抖音 Cookie，接口失败不会影响作品发送。", Label = "【抖音】获取抖音评论")]
    public bool DouyinFetchComments { get; set; } = true;

    [ConfigField("抖音作品最多获取的热门评论数量。", Label = "【抖音】抖音评论数量", Min = 0, Max = 50)]
    public int DouyinCommentCount { get; set; } = 10;

    // Bilibili
    [ConfigField("是否自动解析聊天中的 Bilibili 链接。", Label = "【Bilibili】自动解析 Bilibili 链接")]
    public bool AutoParseBilibiliLinks { get; set; } = true;

    [ConfigField("优先避开视频、番剧和直播的已知 PCDN 节点，先尝试普通 CDN；视频和番剧缺少普通 CDN 时重新请求一次，PCDN 保留为最后兜底。", Label = "【Bilibili】屏蔽 PCDN 节点")]
    public bool BilibiliBlockPcdn { get; set; } = true;

    [ConfigField("是否发送 Bilibili 视频、番剧、分 P 和直播封面。", Label = "【Bilibili】发送 Bilibili 封面")]
    public bool SendBilibiliVideoCover { get; set; } = true;

    [ConfigField("解析 Bilibili 视频时是否获取并发送热门评论卡片。接口失败不会影响视频发送。", Label = "【Bilibili】获取 Bilibili 评论")]
    public bool BilibiliFetchComments { get; set; } = true;

    [ConfigField("Bilibili 视频最多获取的热门评论数量。", Label = "【Bilibili】Bilibili 评论数量", Min = 0, Max = 30)]
    public int BilibiliCommentCount { get; set; } = 10;

    [ConfigField("Bilibili 分 P 总览最多展示封面数量。", Label = "【Bilibili】分P封面上限", Min = 0, Max = 200)]
    public int BilibiliMultiPageCoverImageLimit { get; set; } = 50;

    [ConfigField("解析 Bilibili 直播时是否尝试发送短回溯片段。", Label = "【Bilibili】发送直播回溯")]
    public bool SendBilibiliLiveReplayClip { get; set; } = true;

    [ConfigField("Bilibili 直播短回溯片段时长，单位秒。", Label = "【Bilibili】直播回溯秒数", Min = 3, Max = 3000)]
    public int BilibiliLiveReplayClipSeconds { get; set; } = 30;

    [ConfigField("Bilibili 直播短回溯片段最大下载大小，单位 MB。", Label = "【Bilibili】直播回溯最大 MB", Min = 1, Max = 2048)]
    public int BilibiliLiveReplayClipMaxMegabytes { get; set; } = 256;

    // 网易云音乐
    [ConfigField("是否启用网易云音乐解析。关闭后网易云链接解析和 #wyy 搜索均不可用。", Label = "【网易云音乐】启用网易云音乐解析")]
    public bool EnableNetEaseCloudMusic { get; set; } = true;

    [ConfigField("是否自动解析聊天中的网易云音乐歌曲链接。", Label = "【网易云音乐】自动解析网易云音乐链接")]
    public bool AutoParseNetEaseCloudMusicLinks { get; set; } = true;

    [ConfigField("解析网易云音乐时是否发送歌曲介绍卡片。", Label = "【网易云音乐】发送介绍卡片")]
    public bool SendNetEaseCloudMusicIntroCard { get; set; } = true;

    // 小黑盒
    [ConfigField("是否启用小黑盒解析。关闭后小黑盒链接解析不可用。", Label = "【小黑盒】启用小黑盒解析")]
    public bool EnableHeybox { get; set; } = true;

    [ConfigField("是否自动解析聊天中的小黑盒链接。", Label = "【小黑盒】自动解析小黑盒链接")]
    public bool AutoParseHeyboxLinks { get; set; } = true;

    [ConfigField("是否发送小黑盒封面。", Label = "【小黑盒】发送小黑盒封面")]
    public bool SendHeyboxCover { get; set; } = true;

    // 微信视频号
    [ConfigField("是否自动解析聊天中的微信视频号链接。", Label = "【微信视频号】自动解析微信视频号链接")]
    public bool AutoParseWeixinChannelsLinks { get; set; } = true;

    [ConfigField("是否发送微信视频号封面卡片。", Label = "【微信视频号】发送视频号封面")]
    public bool SendWeixinChannelsCover { get; set; } = true;

    // YouTube
    [ConfigField("是否自动解析聊天中的 YouTube 视频链接。", Label = "【YouTube】自动解析 YouTube 链接")]
    public bool AutoParseYouTubeLinks { get; set; } = true;

    [ConfigField("开启后仅允许机器人 Owner/Admin 发送的 YouTube 链接触发解析，群聊和私聊均生效。", Label = "【YouTube】仅管理员触发解析")]
    public bool YouTubeAdminOnly { get; set; } = true;

    [ConfigField("是否发送 YouTube 视频封面。", Label = "【YouTube】发送 YouTube 封面")]
    public bool SendYouTubeCover { get; set; } = true;

    // X (Twitter)
    [ConfigField("是否自动解析聊天中的 X (Twitter) 链接。", Label = "【X (Twitter)】自动解析 X 链接")]
    public bool AutoParseXLinks { get; set; } = false;

    [ConfigField("是否发送 X (Twitter) 推文封面卡片。", Label = "【X (Twitter)】发送 X 封面")]
    public bool SendXCover { get; set; } = true;

    public bool IsCoverEnabled(string platform) => SendCoverImages && (platform.ToLowerInvariant() switch
    {
        var p when p.StartsWith("抖音") || p == "douyin" => SendDouyinCover,
        var p when p.StartsWith("bilibili") => SendBilibiliVideoCover,
        var p when p.StartsWith("小黑盒") || p == "heybox" => SendHeyboxCover,
        var p when p.StartsWith("网易云音乐") || p is "netease" or "neteasecloudmusic" => SendNetEaseCloudMusicIntroCard,
        var p when p.StartsWith("微信视频号") || p == "weixinchannels" => SendWeixinChannelsCover,
        var p when p.StartsWith("youtube") => SendYouTubeCover,
        var p when p == "x" || p.StartsWith("x (") || p.StartsWith("twitter") => SendXCover,
        _ => true,
    });
}

public enum PreferredVideoCodec
{
    H265,
    H264,
    AV1
}
