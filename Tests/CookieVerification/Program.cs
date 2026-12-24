using Shirobot.Plugin.MyParser;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Reflection;

var root = Path.Combine(Path.GetTempPath(), "myparser-cookie-verification-" + Guid.NewGuid());
Directory.CreateDirectory(Path.Combine(root, "cookies"));
try
{
    var files = new CookieFileStore(root);
    files.Write("bilibili.txt", "\ufeff  legacy-bilibili  ");
    files.Write("douyin.txt", "legacy-douyin");
    var cleared = false;
    files.MigrateLegacyConfig(() => new LegacyCookieConfig { DouyinCookie = "configured-douyin" },
        empty => cleared = empty.DouyinCookie == "" && empty.BilibiliCookie is null &&
            empty.Entries().All(entry => string.IsNullOrEmpty(entry.Value)));
    Check(cleared, "Migration must clear the legacy TOML credentials.");
    Check(files.Read("bilibili.txt") == "legacy-bilibili" && files.Read("douyin.txt") == "configured-douyin",
        "File-only credentials and the active TOML value must be preserved.");

    files.Write("douyin.txt", "");
    files.MigrateLegacyConfig(() => throw new Exception("Migration repeated after completion."),
        _ => throw new Exception("Legacy configuration was written after migration."));
    Check(files.Read("douyin.txt") == "", "Cleared credentials must stay cleared after another load.");
    foreach (var name in new[] { "BilibiliCookie", "DouyinCookie", "NetEaseCloudMusicCookie", "HeyboxCookie", "WeixinChannelsYuanbaoCookie" })
        Check(typeof(PluginConfig).GetProperty(name) is null, "Cookie values must be absent from the normal Dashboard schema.");
    Check(typeof(PluginConfig).GetProperty("SignServerBaseUrl") is null,
        "The obsolete signature server address must be absent from the Dashboard schema.");

    var retry = Path.Combine(root, "retry");
    Directory.CreateDirectory(Path.Combine(retry, "data"));
    File.WriteAllText(Path.Combine(retry, "data", ".cookie-toml-imported-v1"), "1");
    var retryFiles = new CookieFileStore(retry);
    retryFiles.Write("bilibili.txt", "obsolete-bilibili");
    try
    {
        retryFiles.MigrateLegacyConfig(() => new LegacyCookieConfig { DouyinCookie = "retry-douyin" },
            _ => throw new IOException("save failed"));
        throw new Exception("Failed config clearing was not propagated.");
    }
    catch (IOException) { }
    Check(retryFiles.Read("bilibili.txt") == "", "Old TXT must not reactivate a previously cleared Cookie.");
    Check(!File.Exists(Path.Combine(retry, "data", ".cookie-files-v2")), "Failed config clearing must not mark migration complete.");
    retryFiles.MigrateLegacyConfig(() => new LegacyCookieConfig { DouyinCookie = "new-value-that-must-not-copy" }, _ => { });
    Check(retryFiles.Read("douyin.txt") == "retry-douyin", "Retrying the final migration step must preserve the migrated credential.");
    if (args.Length > 0)
    {
        var assembly = Assembly.LoadFrom(Path.GetFullPath(args[0]));
        const BindingFlags allInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var configType = assembly.GetType("Shirobot.Plugin.MyParser.PluginConfig", throwOnError: true)!;
        var catalogType = assembly.GetType("Shirobot.Plugin.MyParser.ProviderCatalog", throwOnError: true)!;
        var discover = catalogType.GetMethod("DiscoverProviderModules", BindingFlags.Static | BindingFlags.NonPublic)!;
        var modules = (Array)discover.Invoke(null, null)!;
        var moduleIds = modules.Cast<object>().Select(module => (string)module.GetType().GetProperty("Id")!.GetValue(module)!)
            .Order(StringComparer.Ordinal).ToArray();
        Check(moduleIds.SequenceEqual(["bilibili", "douyin", "heybox", "neteasecloudmusic", "weixinchannels", "x", "youtube"]),
            "Metadata-based discovery must find all seven modules inside the merged plugin.");
        Check(configType.GetProperty("SignServerBaseUrl") is null,
            "The merged plugin still exposes the obsolete signature server setting.");
        Console.WriteLine("Merged plugin metadata discovers all seven provider modules; obsolete signature setting is absent.");
        var runningConfig = Activator.CreateInstance(configType)!;
        var editedConfig = Activator.CreateInstance(configType)!;
        var moduleType = assembly.GetType("MyParser.Provider.BiliBili.BilibiliProviderModule", throwOnError: true)!;
        var descriptors = moduleType.GetProperty("CookieDescriptors")!.GetValue(Activator.CreateInstance(moduleType));
        var monitorType = assembly.GetType("Shirobot.Plugin.MyParser.ProviderSettingsMonitor", throwOnError: true)!;
        var monitor = Activator.CreateInstance(monitorType, allInstance, null, [null, runningConfig], null)!;
        monitorType.GetField("_cookieDescriptors", allInstance)!.SetValue(monitor, descriptors);
        var storeType = assembly.GetType("Shirobot.Plugin.MyParser.CookieFileStore", throwOnError: true)!;
        var store = Activator.CreateInstance(storeType, [root]);
        monitorType.GetField("_cookieFiles", allInstance)!.SetValue(monitor, store);
        var pluginType = assembly.GetType("Shirobot.Plugin.MyParser.MyParserPlugin", throwOnError: true)!;
        var metadata = pluginType.GetCustomAttributesData().Single(attribute => attribute.AttributeType.Name == "BotPluginAttribute");
        var platforms = (IList<CustomAttributeTypedArgument>)metadata.NamedArguments
            .Single(argument => argument.MemberName == "Models").TypedValue.Value!;
        Check(platforms.Select(item => (string)item.Value!).SequenceEqual(["QQ", "Telegram"]),
            "The merged plugin must declare QQ and Telegram for catalog discovery.");
        var metadataVersion = (string)metadata.NamedArguments.Single(argument => argument.MemberName == "Version").TypedValue.Value!;
        var packageVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        Check(metadataVersion == packageVersion,
            $"Plugin metadata version {metadataVersion} differs from package version {packageVersion}.");
        var plugin = Activator.CreateInstance(pluginType)!;
        pluginType.GetField("_config", allInstance)!.SetValue(plugin, runningConfig);
        pluginType.GetField("_settingsMonitor", allInstance)!.SetValue(plugin, monitor);
        var changed = pluginType.GetMethods(allInstance).Single(x => x.Name.EndsWith(".OnConfigChangedAsync"));
        var runtime = assembly.GetType("Shirobot.Plugin.MyParser.MyParserRuntime", throwOnError: true)!;
        void Apply() => ((Task)changed.Invoke(plugin, [runningConfig, editedConfig, CancellationToken.None])!).GetAwaiter().GetResult();
        const string testCookie = "SESSDATA=edited-cookie; bili_jct=test-token";
        var pageType = assembly.GetType("Shirobot.Plugin.MyParser.Dashboard.CookieDashboardPage", throwOnError: true)!;
        var page = Activator.CreateInstance(pageType, [monitor]);
        var handle = pageType.GetMethod("HandleAsync")!;
        JsonNode Call(string action, JsonNode? arguments = null) =>
            ((Task<JsonNode?>)handle.Invoke(page, [action, arguments, CancellationToken.None])!).GetAwaiter().GetResult()!;
        JsonObject Bilibili() => new() { ["provider"] = "bilibili" };
        JsonNode Save(string cookie)
        {
            var arguments = Bilibili();
            arguments["cookie"] = cookie;
            return Call("save", arguments);
        }
        string RuntimeCookie() => (string)runtime.GetProperty("BilibiliCookie")!.GetValue(null)!;
        var saved = Save(testCookie);
        Check(saved["error"] is null && RuntimeCookie() == testCookie && files.Read("bilibili.txt") == testCookie,
            "Dashboard save must update both the TXT file and runtime.");
        var listed = Call("list");
        Check(listed["platforms"]?[0]?["status"]?.GetValue<string>() == "待验证" &&
            !listed.ToJsonString().Contains(testCookie), "The page must report status without prefilling a stored Cookie.");
        Check(Save("invalid-cookie")["error"] is not null && RuntimeCookie() == testCookie && files.Read("bilibili.txt") == testCookie,
            "An invalid value must not replace the active Cookie.");
        files.Write("bilibili.txt", "invalid-cookie");
        Apply();
        Check(RuntimeCookie() == "", "Config reload must read TXT and exclude invalid credentials.");
        var invalid = Call("verify", Bilibili());
        Check(invalid["error"] is not null && invalid["platform"]?["status"]?.GetValue<string>() == "格式无效",
            "The verification action must give feedback on invalid cookies.");
        Check(Call("clear", Bilibili())["error"] is null && RuntimeCookie() == "" && files.Read("bilibili.txt") == "",
            "Clearing the Cookie must clear the runtime and TXT.");
        Check(Call("verify", Bilibili())["error"]?.GetValue<string>() == "请先保存已登录账号的 Cookie。",
            "The verification action must give a save prompt when the Cookie is empty.");

        var verifier = assembly.GetType("Shirobot.Plugin.MyParser.Dashboard.CookieAccountVerifier", throwOnError: true)!;
        var parseProfile = verifier.GetMethod("ParseProfile", BindingFlags.Static | BindingFlags.NonPublic)!;
        (string?, string?) Parse(string provider, string json)
        {
            using var document = JsonDocument.Parse(json);
            return ((string?, string?))parseProfile.Invoke(null, [provider, document.RootElement])!;
        }
        const string avatar = "https://example.test/avatar.png";
        var profiles = new Dictionary<string, string>
        {
            ["bilibili"] = $$$$"""{"code":0,"data":{"isLogin":true,"uname":"Demo","face":"{{{{avatar}}}}"}}""",
            ["douyin"] = $$$$"""{"status_code":0,"user":{"uid":"1","nickname":"Demo","avatar_thumb":{"url_list":["{{{{avatar}}}}"]}}}""",
            ["neteasecloudmusic"] = $$$$"""{"code":200,"profile":{"userId":1,"nickname":"Demo","avatarUrl":"{{{{avatar}}}}"}}""",
            ["heybox"] = $$$$"""{"status":"ok","result":{"account_detail":{"userid":"1"},"profile":{"nickname":"Demo","avatar":"{{{{avatar}}}}"}}}""",
            ["weixinchannels"] = $$$$"""{"userId":"1","nickName":"Demo","avatarUrl":"{{{{avatar}}}}"}""",
        };
        foreach (var (provider, json) in profiles)
        {
            Check(Parse(provider, json) == ("Demo", avatar), $"Account data did not parse for {provider}.");
            Check(Parse(provider, "{}") == default, $"An empty response was treated as a logged-in {provider} account.");
        }
        Check(Parse("weixinchannels", """{"userId":"1","name":"Guest","anonUser":true}""") == default,
            "A visitor session must not be shown as a logged-in account.");

        var douyinType = assembly.GetType("MyParser.Provider.Douyin.Services.DouyinParseService", throwOnError: true)!;
        var workParserType = assembly.GetType("MyParser.Provider.Douyin.Abstractions.IDouyinWorkParser", throwOnError: true)!;
        using var http = new HttpClient();
        runtime.GetProperty("DouyinCookie")!.SetValue(null, "sessionid=initial");
        var douyin = Activator.CreateInstance(douyinType, [http, Array.CreateInstance(workParserType, 0), runningConfig])!;
        var sessionProperty = douyinType.GetProperty("_guestSession", allInstance)!;
        string Header()
        {
            var session = sessionProperty.GetValue(douyin)!;
            return (string)session.GetType().GetMethod("BuildCookieHeader")!.Invoke(session, null)!;
        }
        Check(Header().Contains("sessionid=initial"), "Initial Douyin Cookie was not applied.");
        runtime.GetProperty("DouyinCookie")!.SetValue(null, "sessionid=edited");
        Check(Header().Contains("sessionid=edited") && !Header().Contains("initial"), "Douyin retained stale configured credentials.");
        runtime.GetProperty("DouyinCookie")!.SetValue(null, "");
        Check(Header() == "", "Clearing the Douyin Cookie retained a logged-in session.");
        Console.WriteLine("Merged plugin Dashboard saves, validation, clearing, reload and Douyin session refresh verification passed.");
    }
    Console.WriteLine("Cookie migration, retry, clearing and Dashboard schema verification passed.");
}
finally { Directory.Delete(root, recursive: true); }

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
