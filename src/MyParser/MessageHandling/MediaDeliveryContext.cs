using ShiroBot.Model.QQ;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.Parsing;

namespace Shirobot.Plugin.MyParser.MessageHandling;

internal sealed class MediaDeliveryContext(ProviderMessageHandlerContext handler, string platformName,
    ReplyDownloadSubscriptions contentReplies)
{
    private ForwardFallbackSender? _forwardSender;

    public PluginConfig Config => handler.Config;
    public IProviderHostServices HostServices => handler.HostServices;
    public ForwardFallbackSender ForwardSender => _forwardSender ??= new ForwardFallbackSender(
        handler.BotContext?.Message, HostServices, contentReplies,
        () => handler.BotContext?.GetAdapterExtension<IQMessageApi>() is not null);

    public Task ReactAsync(MessageEvent message, string faceId) => HostServices.ReactAsync(message, faceId, platformName);

    public Task RemoveReactionAsync(MessageEvent message, string faceId) => HostServices.RemoveReactionAsync(message, faceId, platformName);

    public Task<SentMessage> ReplyAsync(MessageEvent message, string text) => HostServices.ReplyTextAsync(Config, message, text);

    public void RegisterContentReply(MessageEvent source, string messageId, Func<MessageEvent, Task> send, Func<string, bool> matches)
    {
        if (Config.DevelopmentMode || handler.BotContext?.Message is not { } messages) return;
        try
        {
            contentReplies.Register(messages, source, messageId, ReplyDownloadSubscriptions.Lifetime, send, matches);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            ParseTaskLog.Warning($"文章取图监听注册失败: message_id={messageId}, {Services.FailureLogDetails.Describe(ex)}");
        }
    }

    public Task ReplyNoticeAsync(MessageEvent message, string title, string description, string hint = "") =>
        HostServices.ReplyNoticeAsync(Config, message, platformName, title, description, hint);

    public Task ReportFailureAsync(MessageEvent message, ProviderFailureKind kind, Exception exception, string diagnosticContext) =>
        HostServices.ReportFailureAsync(Config, message, platformName, kind, exception, diagnosticContext);
}
