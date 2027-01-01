using MyParser.Provider.BiliBili.Parsing;
using MyParser.Provider.Douyin.Parsing;
using MyParser.Provider.Heybox.Parsing;
using MyParser.Provider.NetEaseCloudMusic.Parsing;
using MyParser.Provider.WeixinChannels.Parsing;
using MyParser.Provider.X.Parsing;
using MyParser.Provider.YouTube;

namespace Shirobot.Plugin.MyParser;

internal static class ProviderWorkIdentity
{
    public static string Normalize(string providerId, string parseText)
    {
        var value = parseText.Trim();
        var identity = providerId switch
        {
            "bilibili" or "bilibili-article" or "bilibili-bangumi" or "bilibili-live" => NormalizeBilibili(value),
            "douyin" => NormalizeDouyin(value),
            "heybox" => HeyboxUrlParser.ExtractLinkId(value),
            "neteasecloudmusic" => NormalizeNetEase(value),
            "weixinchannels" when WeixinChannelsUrlParser.TryExtractShareUrl(value, out var share) =>
                WeixinChannelsUrlParser.ExtractSphId(share),
            "x" when XUrlExtractor.TryExtractStatusId(value, out var statusId) => statusId,
            "youtube" => YouTubeParseProvider.TryExtractVideoId(value),
            _ => null,
        };

        // An unrecognized selector may identify the work itself. Keep it verbatim instead of gambling on a match.
        return identity ?? value;
    }

    private static string? NormalizeBilibili(string value)
    {
        switch (BilibiliUrlParser.ClassifyLink(value))
        {
            case BilibiliLinkKind.Video:
                var bvid = BilibiliUrlParser.ExtractBvid(value);
                var aid = bvid is null ? BilibiliUrlParser.ExtractAid(value) : null;
                var id = bvid is not null ? "BV" + bvid[2..] : aid is { } av ? $"av{av}" : null;
                var page = BilibiliUrlParser.ExtractVideoPage(value);
                return id is null ? null : $"https://www.bilibili.com/video/{id}" + (page is { } part ? $"?p={part}" : "");
            case BilibiliLinkKind.Article:
                if (BilibiliUrlParser.ExtractOpusId(value) is { } opus) return $"opus:{opus}";
                return BilibiliUrlParser.ExtractCvid(value) is { } cv ? $"cv:{cv}" : null;
            case BilibiliLinkKind.Bangumi:
                var bangumi = BilibiliUrlParser.ExtractBangumiIds(value);
                if (bangumi.EpId is { } episode) return $"ep:{episode}";
                if (bangumi.SeasonId is { } season) return $"ss:{season}";
                return bangumi.MediaId is { } media ? $"md:{media}" : null;
            case BilibiliLinkKind.Live:
                return BilibiliUrlParser.ExtractLiveRoomId(value);
            default:
                return null;
        }
    }

    private static string? NormalizeDouyin(string value)
    {
        var share = DouyinUrlParser.ExtractDouyinUrl(value);
        if (share is null) return DouyinUrlParser.ExtractBareAwemeId(value);
        var uri = new Uri(share);
        if (DouyinUrlParser.ExtractLiveLink(uri) is { } live)
            return live.IsWebRoom ? $"room:{live.Id}" : $"live:{live.Id}";
        if (DouyinUrlMatcher.ExtractMusicId(uri) is { } music) return $"music:{music}";
        return DouyinUrlParser.ExtractAwemeId(share);
    }

    private static string? NormalizeNetEase(string value)
    {
        // A pick can try a list of songs, so it is distinct from sending a single song URL.
        if (NetEaseUrlParser.TryParseInternalPickUri(value, out _, out _)) return value;
        if (NetEaseUrlParser.ExtractAlbumId(value) is { } album) return NetEaseUrlParser.BuildAlbumUrl(album);
        return NetEaseUrlParser.ExtractSongId(value) is { } song ? NetEaseUrlParser.BuildSongUrl(song) : null;
    }
}
