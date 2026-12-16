using MyParser.Provider.Douyin.Parsing;

const string id = "1234567890123456789";
const string slides = $"https://www.iesdouyin.com/share/slides/{id}/";
const string note = $"https://www.douyin.com/note/{id}";
const string video = $"https://www.douyin.com/video/{id}";
foreach (var url in new[] { slides, slides + "?is_slides=1&schema_type=37", note, video,
             $"https://www.iesdouyin.com/share/note/{id}/",
             $"https://www.iesdouyin.com/share/video/{id}/" })
{
    Check(DouyinUrlMatcher.ContainsDouyinUrl(url), $"URL recognized: {url}");
    Check(DouyinUrlParser.ExtractAwemeId(url) == id, $"Work ID extracted: {url}");
}

Check(DouyinUrlParser.ExtractAwemeId($"https://example.com/share/slides/{id}/") is null, "Foreign host rejected");
Check(!DouyinUrlMatcher.ContainsDouyinUrl($"https://example.com/share/slides/{id}/"), "Foreign share URL rejected");
Check(!DouyinUrlMatcher.ContainsDouyinUrl("https://www.iesdouyin.com/share/slides/123/"), "Invalid ID rejected");
Check(DouyinUrlParser.ExtractAwemeId("https://www.iesdouyin.com/share/slides/123/") is null, "Invalid ID not extracted");

foreach (var url in new[] { slides, note, slides + "?is_slides=1" })
{
    var candidates = DouyinUrlParser.GetSharePageUrls(id, url).ToArray();
    Check(candidates[0] == slides, "Gallery prioritizes slides endpoint");
    Check(candidates.Contains(url), "Original URL and query preserved");
    Check(candidates.Distinct(StringComparer.OrdinalIgnoreCase).Count() == candidates.Length, "Endpoints deduplicated");
}
Check(DouyinUrlParser.GetSharePageUrls(id, video).First() == $"https://www.iesdouyin.com/share/video/{id}/",
    "Video retains video endpoint priority");

Console.WriteLine("Douyin URL verification passed.");

static void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
}
