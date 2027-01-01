using System.Reflection;
using ShiroBot.SDK.Config;
using Shirobot.Plugin.MyParser.CardRendering;
using Shirobot.Plugin.MyParser.Dashboard;
using Shirobot.Plugin.MyParser.Parsing;
using Shirobot.Plugin.MyParser.Services;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Plugin;

[assembly: ShiroBotApiCompatibility("0.9.2", "0.9.2")]

namespace Shirobot.Plugin.MyParser;

[BotPlugin(id: "MyParser",
    Name = "MyParser",
    Version = "0.9.4",
    Author = "ShirokaProject",
    Category = PluginCategory.Utility,
    Models = [BotPlatform.QQ, BotPlatform.Telegram],
    Description = "解析多平台视频、图文和音乐链接，生成预览卡片并发送视频、图片或音频。",
    GithubRepo = "ShirokaProject/Shirobot.Plugin.MyParser",
    IsPluginSingleFile = true,
    SharedAssemblies = "ShiroBot.Model.QQ")
]
public sealed class MyParserPlugin : PluginBase, IConfigurableComponent<PluginConfig>
{
    private PluginConfig _config = new();
    private ProviderHostServices? _hostServices;
    private ProviderCatalog? _providerCatalog;
    private ProviderSettingsMonitor? _settingsMonitor;
    private IDisposable? _cookiePage;
    private ParseTaskManager? _parseTaskManager;
    private MessageParseCoordinator? _messageCoordinator;

    public override string Name => "MyParser";

    PluginConfig IConfigurableComponent<PluginConfig>.CurrentConfigValue => _config;

    Task IConfigurableComponent<PluginConfig>.OnConfigLoadedAsync(PluginConfig config, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _config = config;
        LogUnconfirmedRiskPlatforms(_config);
        return Task.CompletedTask;
    }

    Task IConfigurableComponent<PluginConfig>.OnConfigChangedAsync(
        PluginConfig previous, PluginConfig current, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var property in typeof(PluginConfig).GetProperties())
            if (property.CanRead && property.CanWrite) property.SetValue(_config, property.GetValue(current));
        _settingsMonitor?.ReloadCookies();
        LogUnconfirmedRiskPlatforms(_config);
        BotLog.Info("MyParser 配置已热重载。");
        return Task.CompletedTask;
    }

    private static void LogUnconfirmedRiskPlatforms(PluginConfig config)
    {
        if (config.AutoParseYouTubeLinks && !config.ConfirmEnableYouTube)
            BotLog.Warning("MyParser YouTube 仍处于关闭状态：请同时开启「【YouTube】确认启用（已知晓风险）」以完成二次确认。");
        if (config.AutoParseXLinks && !config.ConfirmEnableX)
            BotLog.Warning("MyParser X 仍处于关闭状态：请同时开启「【X】确认启用（已知晓风险）」以完成二次确认。");
    }

    protected override void ConfigureRoutes()
    {
        Events.Map<MessageDeletedEvent>(evt =>
            _parseTaskManager?.HandleMessageDeletedAsync(evt) ?? Task.CompletedTask);
        Events.MapPlatform(QEventKinds.GroupMute, evt =>
            _parseTaskManager?.HandleGroupMuteAsync(evt) ?? Task.CompletedTask);
        Events.MapPlatform(QEventKinds.GroupWholeMute, evt =>
            _parseTaskManager?.HandleGroupWholeMuteAsync(evt) ?? Task.CompletedTask);
    }

    protected override Task LoadAsync()
    {
        var version = typeof(MyParserPlugin).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion.Split('+')[0] ?? "未知";
        BotLog.Info($"MyParser 开始加载，当前版本：{version}，卡片渲染 {CardRenderSettings.Dpi} DPI。");
        MyParserRuntime.ResetForLoad();
        ProviderReactionService.ClearCache();

        _hostServices = new ProviderHostServices(Context, _config);
        _settingsMonitor = new ProviderSettingsMonitor(Context, _config);
        _providerCatalog = new ProviderCatalog(Context, _config, _hostServices);

        _providerCatalog.DiscoverModules();
        _settingsMonitor.InitializeRuntimeDirectories();
        _settingsMonitor.LoadCookies(_providerCatalog.CookieDescriptors);
        _providerCatalog.CreateProviders();
        _providerCatalog.LoadRuntimeModules();
        _providerCatalog.LogCapabilities();

        _parseTaskManager = new ParseTaskManager(_config);
        _hostServices.TaskManager = _parseTaskManager;
        _messageCoordinator = new MessageParseCoordinator(Context, _config, _providerCatalog, _parseTaskManager, _hostServices);
        _providerCatalog.CreateMessageHandlers(_messageCoordinator.HandleReplyPreviewAsync);
        foreach (var command in _providerCatalog.CreateCommands())
        {
            DirectCommands.MapWhen(
                message => _messageCoordinator.IsProviderCommand(message, command),
                message => _messageCoordinator.HandleProviderCommandAsync(message, command));
            GroupCommands.MapWhen(
                message => _messageCoordinator.IsProviderCommand(message, command),
                message => _messageCoordinator.HandleProviderCommandAsync(message, command));
        }

        DirectCommands.MapWhen(_messageCoordinator.ShouldAutoParse, _messageCoordinator.HandleAutoParseAsync);
        GroupCommands.MapWhen(_messageCoordinator.ShouldAutoParse, _messageCoordinator.HandleAutoParseAsync);

        var articleReplies = _hostServices.ArticleImageReplies;
        DirectCommands.MapWhen(articleReplies.CanHandle, message => _messageCoordinator.HandleArticleImageReplyAsync(message, articleReplies));
        GroupCommands.MapWhen(articleReplies.CanHandle, message => _messageCoordinator.HandleArticleImageReplyAsync(message, articleReplies));

        _cookiePage = new CookieDashboardPage(_settingsMonitor).Register(Context.Dashboard);
        BotLog.Info("MyParser 已加载：自动检测平台链接，搜索命令：#wyy <歌名/歌手>。");
        return Task.CompletedTask;
    }

    protected override async Task OnUnloadAsync()
    {
        _cookiePage?.Dispose();
        _cookiePage = null;
        _settingsMonitor = null;

        if (_messageCoordinator is not null)
        {
            await _messageCoordinator.StopAsync().ConfigureAwait(false);
            _messageCoordinator = null;
        }
        else
        {
            MyParserRuntime.BeginUnload();
        }

        ProviderReactionService.ClearCache();
        _providerCatalog?.Dispose();
        _providerCatalog = null;
        _hostServices?.Dispose();
        _hostServices = null;
        // Last, once nothing sends requests any more: static and cached HttpClients are never disposed otherwise,
        // and an idle pooled connection keeps the plugin assembly in memory after the host unloads it.
        SafeHttpTransport.DisposeAllHandlers();
        BotLog.Info("MyParser 已卸载。");
    }
}
