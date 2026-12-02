using System.Reflection;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;

internal static class FailureNotificationVerification
{
    public static async Task RunAsync()
    {
        var config = new PluginConfig();
        if (!config.SendProviderFailureMessagesToGroups || !config.SendProviderFailureCards)
            throw new Exception("Group errors and failure cards must be enabled by default.");

        var context = DispatchProxy.Create<IBotContext, FailureNotificationContext>();
        var capture = (FailureNotificationContext)context;
        var assembly = typeof(MyParserPlugin).Assembly;
        Type Service(string name) => assembly.GetType($"Shirobot.Plugin.MyParser.Services.{name}", true)!;
        var sender = Activator.CreateInstance(Service("ProviderMessageSender"), [context])!;
        var reporterType = Service("ProviderFailureReporter");
        var reporter = Activator.CreateInstance(reporterType, [sender, null])!;
        var stage = Enum.Parse(Service("MediaDeliveryStage"), "Prepare");
        var error = Activator.CreateInstance(Service("MediaDeliveryFailure"), [stage, new InvalidDataException(), false])!;

        config.SendProviderFailureMessagesToGroups = false;
        await Report(ChannelType.Group);
        await Report(ChannelType.Thread);
        if (capture.Replies.Count != 0) throw new Exception("Group and thread error notices were not suppressed.");

        config.SendProviderFailureCards = false;
        await Report(ChannelType.Direct);
        config.SendProviderFailureMessagesToGroups = true;
        await Report(ChannelType.Group);
        if (capture.Replies.Count != 2 || capture.Replies.Any(text => !text.Contains("MEDIA-PREPARE", StringComparison.Ordinal)))
            throw new Exception("Text notices must preserve the media diagnostic code.");

        config.SendProviderFailureMessages = false;
        await Report(ChannelType.Direct);
        await Report(ChannelType.Group);
        if (capture.Replies.Count != 2) throw new Exception("The global switch must silence all notices.");
        Console.WriteLine("Failure notifications: card defaults, text diagnostics and group/global suppression verified.");

        Task Report(ChannelType type) => (Task)reporterType.GetMethod("ReportAsync")!.Invoke(reporter,
            [config, new MessageEvent
            {
                Platform = "qq", InstanceId = "one", SelfId = "bot", MessageId = "source",
                Channel = new Channel("test", type), Sender = new User("user"), Segments = [],
            }, "抖音", ProviderFailureKind.MediaDelivery, error, null])!;
    }
}

public class FailureNotificationContext : DispatchProxy
{
    public List<string> Replies { get; } = [];

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == "get_Message")
        {
            var messages = DispatchProxy.Create<IMessageContext, FailureNotificationMessages>();
            ((FailureNotificationMessages)messages).Replies = Replies;
            return messages;
        }
        throw new InvalidOperationException("Unexpected context call: " + method.Name);
    }
}

public class FailureNotificationMessages : DispatchProxy
{
    public List<string> Replies { get; set; } = [];

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == "ReplyAsync" && args![1] is string text)
        {
            Replies.Add(text);
            return Task.FromResult(new SentMessage("notice"));
        }
        throw new InvalidOperationException("Unexpected message call: " + method.Name);
    }
}
