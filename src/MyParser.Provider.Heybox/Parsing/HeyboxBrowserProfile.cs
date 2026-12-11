namespace MyParser.Provider.Heybox.Parsing;

/// <summary>
/// Fixed browser measurements captured from CloakBrowser on the Heybox share page.
/// This is a snapshot, not a live browser session or a device token.
/// </summary>
internal static class HeyboxBrowserProfile
{
    internal const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/146.0.0.0 Safari/537.36";
    internal const string Canvas = "965cd663";
    // Explicitly use UTC+8; other measurements come from the captured browser.
    internal const int Timezone = -480;
    internal const string Platform = "Win32";
    internal const string Url = "https://www.xiaoheihe.cn/";
    internal const string Referer = "";
    internal const string Resolution = "1920_1080_24_1";
    // screenLeft, screenTop, body width/height, screen width/height, available width/height.
    internal const string ClientSize = "523_203_1280_1584_1920_1080_1920_1032";
    internal const string Plugins =
        "PDF ViewerPortable Document Formatinternal-pdf-viewer2," +
        "Chrome PDF ViewerPortable Document Formatinternal-pdf-viewer2," +
        "Chromium PDF ViewerPortable Document Formatinternal-pdf-viewer2," +
        "Microsoft Edge PDF ViewerPortable Document Formatinternal-pdf-viewer2," +
        "WebKit built-in PDFPortable Document Formatinternal-pdf-viewer2";
}
