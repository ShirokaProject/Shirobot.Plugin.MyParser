namespace Shirobot.Plugin.MyParser;

internal sealed class CookieFileStore(string pluginDirectory)
{
    private readonly string _cookieDirectory = Path.Combine(pluginDirectory, "cookies");

    internal static string Normalize(string? value) => (value ?? string.Empty).Trim().TrimStart('\ufeff').Trim();

    public string Read(string fileName)
    {
        var path = Path.Combine(_cookieDirectory, fileName);
        try { return Normalize(File.ReadAllText(path)); }
        catch (FileNotFoundException) { return string.Empty; }
        catch (DirectoryNotFoundException) { return string.Empty; }
    }

    public void Write(string fileName, string value)
    {
        Directory.CreateDirectory(_cookieDirectory);
        var path = Path.Combine(_cookieDirectory, fileName);
        var temporaryPath = Path.Combine(_cookieDirectory, $".{fileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var writer = new StreamWriter(temporaryPath, new System.Text.UTF8Encoding(false), options))
                writer.Write(value);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    public void MigrateLegacyConfig(Func<LegacyCookieConfig> loadConfig, Action<LegacyCookieConfig> clearConfig)
    {
        var dataDirectory = Path.Combine(pluginDirectory, "data");
        var completed = Path.Combine(dataDirectory, ".cookie-files-v2");
        if (File.Exists(completed)) return;

        // Keep a checkpoint before clearing TOML so a retry cannot restore an obsolete file or clear a moved Cookie.
        var prepared = completed + ".prepared";
        var legacy = loadConfig();
        if (!File.Exists(prepared))
        {
            var configWasAuthoritative = File.Exists(Path.Combine(dataDirectory, ".cookie-toml-imported-v1"));
            foreach (var (fileName, legacyValue) in legacy.Entries())
            {
                var value = Normalize(legacyValue);
                if (value.Length > 0 || (configWasAuthoritative && Read(fileName).Length > 0))
                    Write(fileName, value);
            }
            Directory.CreateDirectory(dataDirectory);
            File.WriteAllText(prepared, "1");
        }

        if (legacy.Entries().Any(entry => !string.IsNullOrEmpty(entry.Value)))
            clearConfig(legacy.ClearValues());
        File.Move(prepared, completed);
    }
}

// Only used during migration. It is separate from the normal Dashboard configuration schema.
internal sealed class LegacyCookieConfig
{
    public string? BilibiliCookie { get; set; }
    public string? DouyinCookie { get; set; }
    public string? NetEaseCloudMusicCookie { get; set; }
    public string? HeyboxCookie { get; set; }
    public string? WeixinChannelsYuanbaoCookie { get; set; }

    public IEnumerable<(string FileName, string? Value)> Entries()
    {
        yield return ("bilibili.txt", BilibiliCookie);
        yield return ("douyin.txt", DouyinCookie);
        yield return ("netease.txt", NetEaseCloudMusicCookie);
        yield return ("heybox.txt", HeyboxCookie);
        yield return ("weixinchannels-yuanbao.txt", WeixinChannelsYuanbaoCookie);
    }

    public LegacyCookieConfig ClearValues() => new()
    {
        BilibiliCookie = Cleared(BilibiliCookie),
        DouyinCookie = Cleared(DouyinCookie),
        NetEaseCloudMusicCookie = Cleared(NetEaseCloudMusicCookie),
        HeyboxCookie = Cleared(HeyboxCookie),
        WeixinChannelsYuanbaoCookie = Cleared(WeixinChannelsYuanbaoCookie),
    };

    private static string? Cleared(string? value) => string.IsNullOrEmpty(value) ? null : string.Empty;
}
