using System.Diagnostics;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

namespace Shirobot.Plugin.MyParser.Parsing;

public abstract class MyParserProviderModuleBase : IMyParserProviderModule
{
    public abstract string Id { get; }
    public virtual string DisplayName => Id;
    public virtual string? Description => null;
    public virtual IReadOnlyList<string> Tags => [];

    public abstract IReadOnlyList<IParseProvider> CreateProviders(PluginConfig config);
}

public abstract class ProviderMessageHandlerBase(ProviderMessageHandlerContext context) : IProviderMessageHandler
{
    protected IBotContext BotContext { get; } = context.BotContext;
    protected PluginConfig Config { get; } = context.Config;
    protected IParseProvider PrimaryProvider { get; } = context.PrimaryProvider;
    protected IProviderHostServices HostServices { get; } = context.HostServices;
    protected IProviderMediaCardRenderer? CardRenderer { get; } = context.CardRenderer;
    protected virtual string ReactionPlatformName => PrimaryProvider.Id.StartsWith("bilibili", StringComparison.OrdinalIgnoreCase)
        ? "Bilibili"
        : PrimaryProvider.Name;

    public abstract string ProviderId { get; }

    public async Task ParseAndReplyAsync(
        MessageEvent message,
        string text,
        bool silentProviderMismatch = false,
        CancellationToken cancellationToken = default,
        ParseRequestMode mode = ParseRequestMode.Full)
    {
        ParseTaskLog.Info($"开始解析: provider={PrimaryProvider.Id}, mode={mode}, stage=parse");
        await ReactAsync(message, "351", ReactionPlatformName).ConfigureAwait(false);
        var timer = Stopwatch.StartNew();
        var stage = "parse";
        try
        {
            var result = await NetworkRetry.ExecuteAsync(token => PrimaryProvider.ParseWithResultAsync(text, token),
                Config.NetworkRetryCount, cancellationToken, "parse").ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Media is not { } media)
            {
                await ReactAsync(message, "9", ReactionPlatformName).ConfigureAwait(false);
                var reason = string.IsNullOrWhiteSpace(result.FailureReason) ? "no_media" : result.FailureReason;
                await ReportFailureAsync(message, ProviderFailureKind.Parse,
                    diagnosticContext: $"stage=parse, elapsed_ms={timer.ElapsedMilliseconds}, provider_detail={reason}").ConfigureAwait(false);
                return;
            }

            ParseTaskLog.Success($"作品解析成功: provider={media.ProviderId}, kind={media.Kind}, assets={media.Assets.Count}, elapsed_ms={timer.ElapsedMilliseconds}");
            stage = "delivery";
            timer.Restart();
            if (mode == ParseRequestMode.CommentsOnly)
                await PresentCommentsOnlyAsync(message, media, cancellationToken).ConfigureAwait(false);
            else
                await PresentAsync(message, media, silentProviderMismatch, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (silentProviderMismatch && ParseProviderRegistry.IsProviderMismatch(ex))
        {
            await RemoveReactionAsync(message, "351", ReactionPlatformName).ConfigureAwait(false);
            if (Config.LogParseSkipReasons || Config.DevelopmentMode)
            {
                var reason = ParseTaskLog.Reason("provider_mismatch", "链接与已识别的解析平台不匹配");
                ParseTaskLog.Info($"跳过解析: stage={stage}, provider={PrimaryProvider.Id}, {reason}, elapsed_ms={timer.ElapsedMilliseconds}");
            }
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ReactAsync(message, "9", ReactionPlatformName).ConfigureAwait(false);
            var failureKind = ex is IProviderClassifiedException classified
                ? classified.FailureKind
                : ex is TimeoutException or TaskCanceledException
                    ? ProviderFailureKind.Timeout
                    : ex is InvalidOperationException
                        ? ProviderFailureKind.Parse
                        : ProviderFailureKind.Unexpected;
            await ReportFailureAsync(message, failureKind, ex,
                $"stage={stage}, elapsed_ms={timer.ElapsedMilliseconds}").ConfigureAwait(false);
        }
    }

    protected abstract Task PresentAsync(
        MessageEvent message,
        ParsedMedia media,
        bool silentProviderMismatch,
        CancellationToken cancellationToken);

    /// <summary>#评论解析：只发送评论卡片。默认实现提示不支持。</summary>
    protected virtual async Task PresentCommentsOnlyAsync(
        MessageEvent message,
        ParsedMedia media,
        CancellationToken cancellationToken)
    {
        await RemoveReactionAsync(message, "351", ReactionPlatformName).ConfigureAwait(false);
        await ReplyNoticeAsync(message, "暂不支持评论解析", $"{ReactionPlatformName} 暂不支持评论解析。").ConfigureAwait(false);
    }

    protected Task ReactAsync(MessageEvent message, string faceId, string platformName)
    {
        return HostServices.ReactAsync(message, faceId, platformName);
    }

    protected Task RemoveReactionAsync(MessageEvent message, string faceId, string platformName)
    {
        return HostServices.RemoveReactionAsync(message, faceId, platformName);
    }

    protected Task<SentMessage> ReplyAsync(MessageEvent message, string text)
    {
        return HostServices.ReplyTextAsync(Config, message, text);
    }

    protected Task ReplyNoticeAsync(MessageEvent message, string title, string description, string hint = "") =>
        HostServices.ReplyNoticeAsync(Config, message, ReactionPlatformName, title, description, hint);

    protected Task ReportFailureAsync(MessageEvent message, ProviderFailureKind kind,
        Exception? exception = null, string? diagnosticContext = null)
    {
        return HostServices.ReportFailureAsync(Config, message, ReactionPlatformName, kind, exception, diagnosticContext);
    }

    protected Task<SentMessage> SendImageAsync(MessageEvent message, ImageSegment segment)
    {
        return HostServices.SendImageAsync(message, segment);
    }

    protected Task<SentMessage> SendSegmentsAsync(MessageEvent message, IReadOnlyList<MessageSegment> segments)
    {
        return HostServices.SendSegmentsAsync(message, segments);
    }

    protected string ResolveCookiePath(string fileName)
    {
        return HostServices.ResolveCookiePath(fileName);
    }

    protected string GetMessageScene(MessageEvent message)
    {
        return HostServices.GetMessageScene(message);
    }

    public virtual void Dispose()
    {
    }
}
