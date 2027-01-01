using System.Collections.Concurrent;
using MyParser.Provider.NetEaseCloudMusic.Models;
using MyParser.Provider.NetEaseCloudMusic.Parsing;
using MyParser.Provider.NetEaseCloudMusic.Views;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.MessageHandling;

namespace MyParser.Provider.NetEaseCloudMusic;

[MyParserProvider("neteasecloudmusic")]
public sealed class NetEaseCloudMusicProviderModule : MyParserProviderModuleBase, IProviderTextNormalizer, IIncomingProviderTextNormalizer, ICookieValidator, IProviderCookieStore, IProviderAutoParsePolicy, IProviderAvailabilityPolicy, IProviderResultMessageClassifier, IProviderCommandContributor, IProviderReplyParseTextBuilder, IProviderMediaCardRendererFactory, IProviderMediaPresentation
{
    private static readonly ConcurrentDictionary<string, IReadOnlyList<long>> SearchReplySongIds = new(StringComparer.Ordinal);

    public override string Id => "neteasecloudmusic";
    public override string DisplayName => "网易云音乐";

    public IProviderMediaCardRenderer CreateMediaCardRenderer(ProviderCardRenderContext context) => new NetEaseMediaCardRenderer(context);

    MediaPresentation IProviderMediaPresentation.Describe(ParsedMedia media, PluginConfig config) =>
        new()
        {
            CoverMode = media.Kind == ParsedMediaKind.Collection ? CoverMode.RenderWithoutImage : CoverMode.Default,
            SuppressCollectionLinks = media.Kind == ParsedMediaKind.Collection,
            Selection = media.Kind == ParsedMediaKind.Collection ? CreateAlbumSelection(media) : null,
            PreferAudioFileInQqGroups = !config.PreferNetEaseCloudMusicGroupVoice,
            AudioReply = new AudioReplyPresentation(RefreshMissingAudio: false, AllowCoverVideo: false,
                MissingAudioHint: "请重新解析歌曲后再回复 mp3。"),
        };

    private static SelectionPresentation CreateAlbumSelection(ParsedMedia media)
    {
        var songs = NetEaseParseProvider.GetAlbumTracks(media).ToArray();
        var songIds = songs.Select(song => long.Parse(song.Attributes["song_id"])).ToArray();
        var lines = new List<string> { $"网易云音乐专辑：{media.Title} - {media.AuthorName}" };
        for (var index = 0; index < songs.Length; index++)
            lines.Add($"{index + 1}. {songs[index].Text} - {songs[index].Caption} [id:{songIds[index]}]");
        lines.Add(songs.Length == 0 ? "专辑暂无曲目。" : "回复序号即可发送歌曲。");
        return new SelectionPresentation(string.Join(Environment.NewLine, lines), RegisterOnCover: true,
            (source, messageId, _, _) =>
            {
                if (songIds.Length > 0)
                    SearchReplySongIds[BuildSearchReplyCacheKey(source, messageId)] = songIds;
            });
    }

    public IReadOnlyList<ProviderCookieDescriptor> CookieDescriptors =>
    [
        new(
            Id,
            DisplayName,
            "netease.txt",
            cookie => MyParserRuntime.NetEaseCloudMusicCookie = cookie,
            LooksLikeCookie,
            EmptyHint: "请在插件的 Cookie 管理页面填写网易云音乐 Cookie，保存后自动重载；无 Cookie 仍可搜索，VIP/高音质通常不可用。",
            InvalidHint: "请填入网易云网页请求中的完整 Cookie，建议包含 MUSIC_U/__csrf/NMTID。")
    ];

    public override IReadOnlyList<IParseProvider> CreateProviders(PluginConfig config)
    {
        if (!config.EnableNetEaseCloudMusic)
        {
            return [];
        }

        return [new NetEaseParseProvider(new NetEaseParser(config))];
    }

    public string? NormalizeParseText(string text) => NetEaseUrlParser.NormalizeParseText(text);

    public string? NormalizeParseText(IncomingMessage message)
    {
        var text = GetPlainText(message);
        if (NetEaseUrlParser.ContainsNetEaseSongUrl(text) || NetEaseUrlParser.ExtractAlbumId(text) is not null)
        {
            return NetEaseUrlParser.NormalizeParseText(text);
        }

        return NetEaseLightAppUrlExtractor.ExtractParseText(message);
    }

    public bool LooksLikeCookie(string cookie) => NetEaseParser.LooksLikeCookie(cookie);

    public bool IsAutoParseEnabled(PluginConfig config) => config.EnableNetEaseCloudMusic && config.AutoParseNetEaseCloudMusicLinks;

    public bool IsProviderEnabled(PluginConfig config) => config.EnableNetEaseCloudMusic;

    public bool IsPluginResultMessage(string text) => text.StartsWith("网易云音乐解析", StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<ProviderCommandDescriptor> CreateCommands(ProviderCommandContext context)
    {
        if (!context.Config.EnableNetEaseCloudMusic)
        {
            return [];
        }

        return
        [
            new ProviderCommandDescriptor("#wyy", message => HandleSearchCommandAsync(context, message)),
        ];
    }

    public string? TryBuildParseText(IncomingMessage message)
    {
        var text = GetPlainText(message).Trim();
        if (!int.TryParse(text, out var index) || index <= 0) return null;
        var reply = message.GetQqReply();
        if (reply is null) return null;
        var repliedText = reply.GetPlainText().Trim();
        var ids = TryPickDeferredSongIds(repliedText, index)
                  ?? TryGetCachedSearchReplySongIds(message, reply.MessageId, index);
        return ids is null ? null : NetEaseUrlParser.BuildInternalPickUri(ids, index - 1);
    }

    public bool IsDeferredParseText(string text) => TryPickDeferredSongIds(text, 1) is not null;

    private static async Task HandleSearchCommandAsync(ProviderCommandContext context, IncomingMessage message)
    {
        if (!context.Config.EnableNetEaseCloudMusic)
        {
            await ReplyWithSearchCardAsync(context, message, NetEaseSearchCardViewModel.ForNotice("网易云音乐解析已关闭。"));
            return;
        }

        var keyword = GetPlainText(message).TrimStart();
        if (keyword.StartsWith("#wyy", StringComparison.OrdinalIgnoreCase)) keyword = keyword[4..].Trim();
        if (string.IsNullOrWhiteSpace(keyword))
        {
            await ReplyWithSearchCardAsync(context, message, NetEaseSearchCardViewModel.Usage);
            return;
        }

        if (context.PrimaryProvider is not NetEaseParseProvider provider)
        {
            await ReplyWithSearchCardAsync(context, message, NetEaseSearchCardViewModel.ForNotice("网易云音乐解析器尚未初始化。"));
            return;
        }

        IReadOnlyList<NetEaseSearchSong> songs;
        try
        {
            using var parsing = ParseTaskLog.BeginStage(ParseTaskStage.Parsing);
            songs = await provider.Parser.SearchAsync(keyword, 10).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            ParseTaskLog.Fail($"provider=neteasecloudmusic, error={exception.GetType().Name}");
            ParseTaskLog.Warning($"网易云音乐搜索失败：{exception.Message}");
            await ReplyWithSearchCardAsync(context, message, NetEaseSearchCardViewModel.ForNotice("暂时无法搜索歌曲，请稍后重试。"));
            return;
        }

        var coverTasks = songs.Select(song => song.CoverUrl).OfType<string>()
            .Where(url => !string.IsNullOrWhiteSpace(url)).Distinct(StringComparer.Ordinal)
            .ToDictionary(url => url, url => NetEaseMediaCardRenderer.LoadOptionalCoverAsync(
                context.HostServices, url, "https://music.163.com/", NetEaseSearchCardRow.CoverSize), StringComparer.Ordinal);
        try
        {
            await Task.WhenAll(coverTasks.Values).ConfigureAwait(false);
            var covers = coverTasks.ToDictionary(pair => pair.Key, pair => pair.Value.Result, StringComparer.Ordinal);
            var card = NetEaseSearchCardViewModel.ForResults(keyword, songs, covers);
            var messageId = await ReplyWithSearchCardAsync(context, message, card);
            if (songs.Count > 0 && !string.IsNullOrWhiteSpace(messageId))
            {
                SearchReplySongIds[BuildSearchReplyCacheKey(message, messageId)] = songs.Select(song => song.Id).ToArray();
            }
        }
        finally
        {
            foreach (var task in coverTasks.Values)
                if (task.IsCompletedSuccessfully) task.Result?.Dispose();
        }
    }

    private static async Task<string?> ReplyWithSearchCardAsync(
        ProviderCommandContext context, IncomingMessage message, NetEaseSearchCardViewModel card)
    {
        try
        {
            var uri = await context.HostServices.RenderCardUriAsync<NetEaseSearchCard>(
                card, "neteasecloudmusic", card.IsUsage ? "search_usage" : "search_results").ConfigureAwait(false);
            var sent = await context.HostServices.SendImageAsync(message,
                new ImageSegment(uri) { Summary = $"网易云音乐 · {card.Title}" }).ConfigureAwait(false);
            if (sent.IsSuccess) return sent.MessageId;

            BotLog.Warning($"网易云音乐搜索卡发送失败：{sent.ErrorMessage}");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            BotLog.Warning($"网易云音乐搜索卡发送失败：{exception.Message}");
        }

        return null;
    }

    private static IReadOnlyList<long>? TryGetCachedSearchReplySongIds(IncomingMessage message, string replyMessageId, int index)
    {
        if (string.IsNullOrWhiteSpace(replyMessageId)) return null;
        return SearchReplySongIds.TryGetValue(BuildSearchReplyCacheKey(message, replyMessageId), out var ids)
               && index > 0
               && index <= ids.Count
            ? ids
            : null;
    }

    private static string BuildSearchReplyCacheKey(IncomingMessage message, string messageId) =>
        $"{message.Channel.Type}:{message.Channel.Id}:{messageId}";

    private static IReadOnlyList<long>? TryPickDeferredSongIds(string text, int index)
    {
        if (!text.StartsWith("网易云音乐搜索结果：", StringComparison.OrdinalIgnoreCase)
            && !text.StartsWith("网易云音乐专辑：", StringComparison.OrdinalIgnoreCase)) return null;
        var ids = new List<long>();
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var marker = "[id:";
            var start = line.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (start < 0) continue;
            start += marker.Length;
            var end = line.IndexOf(']', start);
            var idText = end < 0 ? line[start..] : line[start..end];
            if (long.TryParse(idText, out var id) && id > 0)
            {
                ids.Add(id);
            }
        }

        return index > 0 && index <= ids.Count ? ids : null;
    }

    private static string GetPlainText(IncomingMessage message) => message.GetPlainText();
}
