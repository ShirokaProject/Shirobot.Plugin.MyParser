using System.Reflection;
using MyParser.Provider.NetEaseCloudMusic;
using MyParser.Provider.NetEaseCloudMusic.Models;
using MyParser.Provider.NetEaseCloudMusic.Parsing;
using MyParser.Provider.NetEaseCloudMusic.Views;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;

var assembly = typeof(NetEaseParser).Assembly;
var urls = assembly.GetType("MyParser.Provider.NetEaseCloudMusic.Parsing.NetEaseUrlParser", true)!;
object? Url(string method, string text) => urls.GetMethod(method)!.Invoke(null, [text]);

foreach (var url in new[]
{
    "https://music.163.com/album?id=12345&tracking=ignored",
    "https://music.163.com/#/album?id=12345",
    "https://music.163.com/m/album?id=12345",
    "https://music.163.com/#/m/album?id=12345",
    "分享专辑 https://music.163.com/album?id=12345 试听",
})
{
    Check(Equals(Url("ExtractAlbumId", url), 12345L), "Album ID extraction");
    Check(Equals(Url("NormalizeParseText", url), "https://music.163.com/album?id=12345"), "Canonical album URL");
    Check(Url("ExtractSongId", url) is null, "Album is not a song");
}
foreach (var url in new[]
{
    "https://example.com/album?id=12345",
    "https://music.163.com.evil.example/album?id=12345",
    "https://music.163.com/album-extra?id=12345",
    "https://music.163.com/#/album-extra?id=12345",
    "https://music.163.com/album?id=0",
    "https://music.163.com/album?id=-1",
    "https://music.163.com/album?id=not-a-number",
    "https://music.163.com/song?id=12345",
})
    Check(Url("ExtractAlbumId", url) is null, "Invalid album URL rejected");
Check(Equals(Url("NormalizeParseText", "https://music.163.com/song?id=98765"), "https://music.163.com/song?id=98765"),
    "Single-song behavior preserved");

const string json = """
{
  "code": 200,
  "album": {
    "id": 12345, "name": "Test Album", "artists": [{"name": "Album Artist"}],
    "picUrl": "https://example.com/cover.jpg", "description": "Test description",
    "publishTime": 1000000000000, "company": "Test Company", "type": "EP", "subType": "Studio",
    "songs": [{"id": 99999, "name": "Wrong nested list"}]
  },
  "songs": [
    {"id": 98765, "name": "Track One", "ar": [{"name": "Artist A"}, {"name": "Artist B"}], "dt": 123000, "no": 1, "cd": "01"},
    {"id": 98766, "name": "Track Two", "artists": [{"name": "Artist C"}], "duration": 234000, "no": 2, "cd": "01"},
    {"id": 98767, "name": "Track Three", "dt": 345000},
    {"id": 98765, "name": "Duplicate"},
    {"id": 0, "name": "Invalid"}
  ]
}
""";
var parse = typeof(NetEaseParser).GetMethod("ParseAlbumResponse", BindingFlags.NonPublic | BindingFlags.Static)!;
NetEaseAlbumResult Parse(string data) => (NetEaseAlbumResult)parse.Invoke(null, [data, 12345L])!;
var album = Parse(json);
Check(album.AlbumId == 12345 && album.Title == "Test Album" && album.Artists == "Album Artist", "Album metadata");
Check(album.Company == "Test Company" && album.PublishTime == 1000000000000, "Publication metadata");
Check(album.Songs.Select(song => song.Id).SequenceEqual([98765L, 98766L, 98767L]), "Top-level ordered, unique valid song IDs");
Check(album.Songs[0].Artists == "Artist A/Artist B" && album.Songs[1].Artists == "Artist C", "Modern and legacy artist fields");
Check(album.Songs[1].DurationMs == 234000 && album.Songs[0].TrackNumber == 1, "Duration and track number");
Check(album.Songs[2].Artists == "Album Artist" && album.Songs[2].CoverUrl == album.CoverUrl, "Album metadata fallback");
Check(Parse("""{"code":200,"album":{"id":12345},"songs":[]}""").Songs.Count == 0, "Empty album supported");
foreach (var invalid in new[]
{
    """{"code":404}""",
    """{"code":200,"album":{"id":54321},"songs":[]}""",
    """{"code":200,"album":{"id":12345,"songs":[]}}""",
    """{"code":200,"album":{"id":12345},"songs":null}""",
})
{
    try { Parse(invalid); throw new Exception("Invalid response accepted"); }
    catch (TargetInvocationException ex) when (ex.InnerException is NetEaseParseException) { }
}

using var provider = new NetEaseParseProvider(new NetEaseParser(new PluginConfig()));
Check(provider.CanHandle(album.SourceUrl), "Provider recognizes albums");
Check(provider.CanHandle("https://music.163.com/song?id=98765"), "Provider still recognizes songs");
var media = (ParsedMedia)typeof(NetEaseParseProvider)
    .GetMethod("FromAlbum", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(provider, [album])!;
Check(media.Kind == ParsedMediaKind.Collection && media.MediaId == "album:12345", "Collection kind and distinct identity");
Check(media.Content.Count == 3 && media.Assets.Count == 0 && media.MusicUrl is null, "Metadata only; no fake audio URLs");
Check(media.Content[0].Attributes["song_id"] == "98765"
      && media.Content[0].Attributes["duration_ms"] == "123000"
      && media.Content[0].Url == "https://music.163.com/song?id=98765", "Structured song data for future cards");
var presentationType = assembly.GetType("Shirobot.Plugin.MyParser.MessageHandling.IProviderMediaPresentation", true)!;
var presentation = presentationType.GetMethod("Describe")!.Invoke(new NetEaseCloudMusicProviderModule(), [media, new PluginConfig()])!;
object? Property(object target, string name) => target.GetType().GetProperty(name)!.GetValue(target);
Check(Property(presentation, "CoverMode")?.ToString() == "RenderWithoutImage" && Equals(Property(presentation, "SuppressCollectionLinks"), true),
     "Album renders a card even without cover artwork");
var selection = Property(presentation, "Selection") ?? throw new Exception("Missing selection");
Check(Equals(Property(selection, "RegisterOnCover"), true), "Album card supports replying with a track number");
var text = (string?)Property(selection, "FallbackText") ?? throw new Exception("Missing text list");
Check(text.Contains("1. Track One") && text.Contains("3. Track Three") && text.Contains("回复序号"), "Text song selection");
Check(new NetEaseCloudMusicProviderModule().IsDeferredParseText(text), "Album list reuses deferred song selection");
var card = NetEaseSearchCardViewModel.ForAlbum(media, null);
Check(card.IsAlbum && card.Title == "Test Album" && card.Subtitle.Contains("Album Artist") && !card.HasAlbumCover,
     "Album card uses the parsed album metadata");
Check(card.Songs.Select(row => (row.Number, row.Name, row.Duration))
    .SequenceEqual([(1, "Track One", "2:03"), (2, "Track Two", "3:54"), (3, "Track Three", "5:45")]),
    "Album card preserves selection order and formats track durations");
Console.WriteLine("NetEase album verification passed.");

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
