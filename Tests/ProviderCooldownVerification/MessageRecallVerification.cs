using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;

internal static class MessageRecallVerification
{
    private static readonly Assembly Plugin = typeof(MyParserPlugin).Assembly;
    private static readonly Type Runtime = typeof(PluginConfig).Assembly.GetType("Shirobot.Plugin.MyParser.MyParserRuntime", true)!;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private const string ImageUri = "base64://iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/l9sAAAAASUVORK5CYII=";

    public static async Task VerifyAsync()
    {
        await DeleteDuringParse_CancelsBeforeSendingAsync();
        await DeleteDuringDownload_RecallsCardAndCancelsDownloadAsync();
        await FullVideoPipeline_WithdrawalCancelsAndRecallsAsync();
        await DeleteAfterCompletion_RecallsCardAndVideoAsync();
        await DeleteDuringSend_RecallsLateVideoAndSkipsNextAsync();
        await DeleteFailure_ContinuesAndIsIdempotentAsync();
        await SlowCancellationCallback_DoesNotBlockRecallAsync();
        await DeleteIsolation_AcrossInstanceChannelPlatformAsync();
        await DeleteBeforeQueue_DoesNotStartAsync();
        await ForwardReplies_AreRecalledAsync();
        await SharedDownload_OneWithdrawalKeepsOtherRequestAsync();
        await SharedDownload_LastWithdrawalStopsAndAllowsRetryAsync();
        await SharedDownload_CachesResultWithoutRetainingRequestAsync();
        await ConcurrentParseTasks_KeepSeparateLogScopesAsync();
        Console.WriteLine("Message recall and concurrent parse log scope verification passed.");
    }

    private static async Task ConcurrentParseTasks_KeepSeparateLogScopesAsync()
    {
        await using var env = new Environment();
        var taskLog = typeof(PluginConfig).Assembly.GetType("Shirobot.Plugin.MyParser.ParseTaskLog", true)!;
        void Log(string level, string message) => taskLog.GetMethod(level)!.Invoke(null, [message]);
        var firstStarted = Signal();
        var secondStarted = Signal();
        var first = env.Queue(Message(platform: "qq"), async _ =>
        {
            Log("Info", "first-start");
            firstStarted.SetResult();
            await secondStarted.Task.WaitAsync(Timeout);
            await Task.Run(() => Log("Success", "first-finish"));
        });
        var second = env.Queue(Message(platform: "telegram"), async _ =>
        {
            await firstStarted.Task.WaitAsync(Timeout);
            Log("Info", "second-start");
            secondStarted.SetResult();
            Log("Warning", "second-finish");
        });
        await Task.WhenAll(first, second).WaitAsync(Timeout);

        var entries = env.Logs.ToArray();
        string Prefix(string level, string body) => entries.Single(entry =>
            entry.Level == level && entry.Message.EndsWith(" | " + body, StringComparison.Ordinal)).Message.Split(" | ")[0];

        var firstPrefix = Prefix("Info", "first-start");
        var secondPrefix = Prefix("Info", "second-start");
        Check(firstPrefix == Prefix("Success", "first-finish") && secondPrefix == Prefix("Warning", "second-finish"),
            "Each background task must preserve its log context across awaits and nested work.");
        Check(firstPrefix.Contains(" platform=qq trigger=test") && secondPrefix.Contains(" platform=telegram trigger=test"),
            "The plugin logger must receive the platform and trigger for both tasks.");
        var firstId = firstPrefix.Split(' ')[0];
        var secondId = secondPrefix.Split(' ')[0];
        Check(firstId.StartsWith("task=") && secondId.StartsWith("task=") && firstId != secondId,
            "Concurrent tasks must use distinct task IDs.");
    }

    private static async Task DeleteDuringParse_CancelsBeforeSendingAsync()
    {
        await using var env = new Environment();
        var started = Signal();
        var source = Message();
        var worker = env.Queue(source, async token =>
        {
            started.SetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, token);
            await env.Send(source, new VideoSegment("file:///video.mp4"));
        });
        await started.Task.WaitAsync(Timeout);
        await env.Delete(source);
        await worker.WaitAsync(Timeout);
        Check(env.Sends.IsEmpty && env.Deleted.IsEmpty, "Withdrawing during parsing must stop before any response is sent.");
    }

    private static async Task DeleteDuringDownload_RecallsCardAndCancelsDownloadAsync()
    {
        await using var env = new Environment();
        var downloading = Signal();
        var source = Message();
        CancellationToken downloadToken = default;
        var worker = env.Queue(source, async token =>
        {
            await env.Send(source, new ImageSegment(ImageUri));
            downloadToken = token;
            downloading.SetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, token);
            await env.Send(source, new VideoSegment("file:///video.mp4"));
        });
        await downloading.Task.WaitAsync(Timeout);
        await env.Delete(source);
        await worker.WaitAsync(Timeout);
        Check(downloadToken.IsCancellationRequested && env.Sends.Count == 1
              && env.Deleted.Single() == new MessageReference("one", source.Channel, "sent-1"),
            "A withdrawal must cancel the download and recall the already sent card on its source instance.");
    }

    private static async Task FullVideoPipeline_WithdrawalCancelsAndRecallsAsync()
    {
        await using var env = new Environment();
        var source = Message();
        var downloading = Signal();
        var cardSent = Signal();
        CancellationToken downloadToken = default;
        var host = RecallTestProxy.Create<IProviderHostServices>((method, args) => method.Name switch
        {
            "ReactAsync" or "RemoveReactionAsync" => Task.CompletedTask,
            "SendImageAsync" => SendCard((ImageSegment)args[1]!),
            "DownloadProviderVideoAsync" => DownloadVideo((CancellationToken)args[2]!),
            _ => throw new Exception("Unexpected operation after withdrawal: " + method.Name),
        });
        var type = Plugin.GetType("Shirobot.Plugin.MyParser.MessageHandling.UnifiedMediaMessageHandler", true)!;
        var contextType = Plugin.GetType("Shirobot.Plugin.MyParser.Parsing.ProviderMessageHandlerContext")
            ?? typeof(PluginConfig).Assembly.GetType("Shirobot.Plugin.MyParser.Parsing.ProviderMessageHandlerContext", true)!;
        var context = Activator.CreateInstance(contextType,
            [null, new PluginConfig { NetworkRetryCount = 0 }, new RecallVideoProvider(), host, new RecallVideoCard(), null])!;
        using var handler = (IProviderMessageHandler)Activator.CreateInstance(type, [context])!;
        var worker = env.Queue(source, token => handler.ParseAndReplyAsync(source, "video", cancellationToken: token));
        await Task.WhenAll(downloading.Task, cardSent.Task).WaitAsync(Timeout);
        await env.Delete(source);
        await worker.WaitAsync(Timeout);
        Check(downloadToken.IsCancellationRequested && env.Sends.Count == 1 && env.Deleted.Single().MessageId == "sent-1",
            "The real parse/presentation pipeline must propagate withdrawal to video downloading and recall its already sent card.");

        async Task<SentMessage> SendCard(ImageSegment card)
        {
            var sent = await env.Send(source, card);
            cardSent.TrySetResult();
            return sent;
        }
        async Task<(string FileUri, string LocalPath)> DownloadVideo(CancellationToken token)
        {
            downloadToken = token;
            downloading.TrySetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, token);
            return ("file:///video.mp4", "/video.mp4");
        }
    }

    private sealed class RecallVideoProvider : IParseProvider
    {
        public string Id => "test";
        public string Name => "test";
        public bool CanHandle(string text) => true;
        public Task<ParsedMedia> ParseAsync(string text, CancellationToken cancellationToken = default) => Task.FromResult(new ParsedMedia
        {
            ProviderId = Id, ProviderName = Name, MediaId = "video", Kind = ParsedMediaKind.Video,
            CoverUrl = "https://example.com/cover.png",
            Assets = [new() { Kind = MediaAssetKind.Video, Url = "https://example.com/video.mp4" }],
        });
    }

    private sealed class RecallVideoCard : IProviderMediaCardRenderer
    {
        public Task<string?> RenderAsync(ParsedMedia media, ProviderCardPurpose purpose, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(ImageUri);
    }

    private static async Task DeleteAfterCompletion_RecallsCardAndVideoAsync()
    {
        await using var env = new Environment();
        var source = Message();
        await env.Queue(source, async _ =>
        {
            await env.Send(source, new ImageSegment(ImageUri));
            await env.Send(source, new VideoSegment("file:///video.mp4"));
        }).WaitAsync(Timeout);
        // Deletion events can omit SelfId even when the original event included it.
        await env.Delete(source, omitSelf: true);
        Check(env.Deleted.Select(message => message.MessageId).Order().SequenceEqual(["sent-1", "sent-2"]),
            "Completed requests must retain both card and video IDs for a later withdrawal.");
    }

    private static async Task DeleteDuringSend_RecallsLateVideoAndSkipsNextAsync()
    {
        await using var env = new Environment();
        var sending = Signal();
        var release = new TaskCompletionSource<SentMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken uploadToken = default;
        env.OnSend = (_, segments, token, id) =>
        {
            if (segments.Single() is not VideoSegment) return Task.FromResult(new SentMessage(id));
            uploadToken = token;
            sending.SetResult();
            return release.Task; // Model an adapter that cannot cancel an upload already in flight.
        };
        var source = Message();
        var worker = env.Queue(source, async _ =>
        {
            await env.Send(source, new ImageSegment(ImageUri));
            await env.Send(source, new VideoSegment("file:///video.mp4"));
            await env.Send(source, new ImageSegment(ImageUri));
        });
        await sending.Task.WaitAsync(Timeout);
        await env.Delete(source);
        Check(uploadToken.IsCancellationRequested && env.Deleted.Single().MessageId == "sent-1",
            "In-flight uploads must receive cancellation while the existing card is recalled immediately.");
        release.SetResult(new SentMessage("late-video"));
        await worker.WaitAsync(Timeout);
        Check(env.Sends.Count == 2 && env.Deleted.Select(message => message.MessageId).Order().SequenceEqual(["late-video", "sent-1"]),
            "A late video result must also be recalled, and following comment cards must not be sent.");
    }

    private static async Task DeleteFailure_ContinuesAndIsIdempotentAsync()
    {
        await using var env = new Environment();
        env.OnDelete = reference => reference.MessageId == "sent-1"
            ? Task.FromException(new NotSupportedException("Recall denied by adapter.")) : Task.CompletedTask;
        var source = Message();
        await env.Queue(source, async _ =>
        {
            await env.Send(source, new ImageSegment(ImageUri));
            await env.Send(source, new VideoSegment("file:///video.mp4"));
        }).WaitAsync(Timeout);
        await env.Delete(source);
        await env.Delete(source);
        Check(env.Deleted.Count == 2 && env.Deleted.Any(message => message.MessageId == "sent-2"),
            "One failed recall must not prevent recalling the video; duplicate events must not repeat requests.");
    }

    private static async Task SlowCancellationCallback_DoesNotBlockRecallAsync()
    {
        await using var env = new Environment();
        var source = Message();
        var ready = Signal();
        var callbackStarted = Signal();
        var releaseCallback = Signal();
        var recalled = Signal();
        env.OnDelete = _ => { recalled.TrySetResult(); return Task.CompletedTask; };
        var worker = env.Queue(source, async token =>
        {
            await env.Send(source, new ImageSegment(ImageUri));
            using var registration = token.Register(() =>
            {
                callbackStarted.TrySetResult();
                releaseCallback.Task.GetAwaiter().GetResult();
                throw new InvalidOperationException("Adapter cancellation callback failed.");
            });
            ready.TrySetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, token);
        });
        await ready.Task.WaitAsync(Timeout);
        var deleting = Task.Run(() => env.Delete(source));
        try
        {
            await callbackStarted.Task.WaitAsync(Timeout);
            await recalled.Task.WaitAsync(Timeout);
            Check(env.Deleted.Single().MessageId == "sent-1" && !worker.IsCompleted,
                "A slow cancellation callback must not delay card recall, while task cleanup still waits for the callback.");
        }
        finally { releaseCallback.TrySetResult(); }
        await Task.WhenAll(deleting, worker).WaitAsync(Timeout);
        Check(env.Sends.Count == 1, "A failing cancellation callback must not resume media delivery or fail task cleanup.");
    }

    private static async Task DeleteIsolation_AcrossInstanceChannelPlatformAsync()
    {
        await using var env = new Environment();
        var sources = new[] { Message(), Message(instance: "two"), Message(channel: "other"), Message(platform: "telegram") };
        var release = Signal();
        var started = sources.Select(_ => Signal()).ToArray();
        var tokens = new CancellationToken[sources.Length];
        var workers = sources.Select((source, index) => env.Queue(source, async token =>
        {
            await env.Send(source, new ImageSegment(ImageUri));
            tokens[index] = token;
            started[index].SetResult();
            await release.Task.WaitAsync(token);
        })).ToArray();
        await Task.WhenAll(started.Select(signal => signal.Task)).WaitAsync(Timeout);
        await env.Delete(sources[0]);
        Check(tokens[0].IsCancellationRequested && tokens.Skip(1).All(token => !token.IsCancellationRequested)
              && env.Deleted.Single() is { InstanceId: "one", Channel.Id: "group" },
            "A withdrawal must be isolated by instance, platform and channel even when message IDs match.");
        release.SetResult();
        await Task.WhenAll(workers).WaitAsync(Timeout);
    }

    private static async Task DeleteBeforeQueue_DoesNotStartAsync()
    {
        await using var env = new Environment();
        var source = Message();
        await env.Delete(source);
        var started = false;
        await env.Queue(source, _ => { started = true; return Task.CompletedTask; }).WaitAsync(Timeout);
        Check(!started, "A deletion delivered before the queued parse must prevent that parse from starting.");
    }

    private static async Task ForwardReplies_AreRecalledAsync()
    {
        await using var env = new Environment();
        var source = Message();
        await env.Queue(source, async _ =>
        {
            await env.Messages.ReplyAsync(source, new Shirobot.Plugin.MyParser.Sdk.ForwardOutgoingSegment(
                [new(source.Sender.Id, "author", [new TextSegment("article"), new ImageSegment(ImageUri)])], "article"));
        }).WaitAsync(Timeout);
        await env.Delete(source);
        Check(env.Sends.Single().Single() is RawSegment && env.Deleted.Single().MessageId == "sent-1",
            "Native forwarded results must participate in follow-up recall as well as ordinary image/video messages.");
    }

    private static async Task SharedDownload_OneWithdrawalKeepsOtherRequestAsync()
    {
        Runtime.GetMethod("ResetForLoad")!.Invoke(null, null);
        var file = Path.GetTempFileName();
        try
        {
            using var first = new CancellationTokenSource();
            using var second = new CancellationTokenSource();
            var release = Signal();
            var calls = 0;
            CancellationToken networkToken = default;
            var key = Guid.NewGuid().ToString();
            async Task<(string, string)> Factory(CancellationToken token)
            {
                Interlocked.Increment(ref calls);
                networkToken = token;
                await release.Task.WaitAsync(token);
                return (new Uri(file).AbsoluteUri, file);
            }
            var a = Download(key, Factory, first.Token);
            var b = Download(key, Factory, second.Token);
            first.Cancel();
            await ExpectCancelled(a);
            Check(!networkToken.IsCancellationRequested && !b.IsCompleted, "Withdrawing one shared download must not stop another request.");
            release.SetResult();
            Check((await b.WaitAsync(Timeout)).LocalPath == file && calls == 1, "The remaining request must receive the same completed download.");
            await Download(key, _ => throw new Exception("Completed download was not cached."), CancellationToken.None);
        }
        finally { File.Delete(file); Runtime.GetMethod("BeginUnload")!.Invoke(null, null); }
    }

    private static async Task SharedDownload_LastWithdrawalStopsAndAllowsRetryAsync()
    {
        Runtime.GetMethod("ResetForLoad")!.Invoke(null, null);
        var file = Path.GetTempFileName();
        try
        {
            using var cancellation = new CancellationTokenSource();
            var stopped = Signal();
            var key = Guid.NewGuid().ToString();
            var download = Download(key, async token =>
            {
                try { await Task.Delay(System.Threading.Timeout.Infinite, token); }
                finally { stopped.TrySetResult(); }
                return ("", "");
            }, cancellation.Token);
            cancellation.Cancel();
            await ExpectCancelled(download);
            await stopped.Task.WaitAsync(Timeout);
            Check((await Download(key, _ => Task.FromResult((new Uri(file).AbsoluteUri, file)), CancellationToken.None).WaitAsync(Timeout)).LocalPath == file,
                "A cancelled final waiter must stop network work and evict the entry so a later parse can retry.");
        }
        finally { File.Delete(file); Runtime.GetMethod("BeginUnload")!.Invoke(null, null); }
    }

    private static async Task SharedDownload_CachesResultWithoutRetainingRequestAsync()
    {
        Runtime.GetMethod("ResetForLoad")!.Invoke(null, null);
        var file = Path.GetTempFileName();
        try
        {
            var key = Guid.NewGuid().ToString();
            var (request, download) = StartDownload(key, file);
            await download;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Check(!request.IsAlive, "A cached download should not keep the request captured by its factory alive.");
            var hit = await Download(key, _ => throw new Exception("Lost cached file."), CancellationToken.None);
            Check(hit.LocalPath == file, "Releasing the request changed the cached download.");
        }
        finally { File.Delete(file); Runtime.GetMethod("BeginUnload")!.Invoke(null, null); }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (WeakReference Request, Task DownloadTask) StartDownload(string key, string path)
        {
            var request = new { Path = path };
            return (new WeakReference(request), Download(key,
                _ => Task.FromResult((new Uri(request.Path).AbsoluteUri, request.Path)), CancellationToken.None));
        }
    }

    private static Task<(string FileUri, string LocalPath)> Download(string key,
        Func<CancellationToken, Task<(string FileUri, string LocalPath)>> factory, CancellationToken token) =>
        (Task<(string FileUri, string LocalPath)>)Runtime.GetMethod("GetOrAddVideoDownloadAsync")!.Invoke(null, [key, factory, token])!;

    private static async Task ExpectCancelled(Task task)
    {
        try { await task.WaitAsync(Timeout); }
        catch (OperationCanceledException) { return; }
        throw new Exception("The withdrawn request did not cancel.");
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static MessageEvent Message(string instance = "one", string channel = "group", string platform = "qq") => new()
    {
        Platform = platform, InstanceId = instance, SelfId = "bot", MessageId = "source", Channel = Channel.Group(channel),
        Sender = new User("user"), Segments = [new TextSegment("#解析 https://example.com/video")],
    };

    private sealed class Environment : IAsyncDisposable
    {
        private readonly object _manager;
        private readonly IConsoleLogger _logger;
        private readonly Type _managerType = Plugin.GetType("Shirobot.Plugin.MyParser.ParseTaskManager", true)!;
        private readonly object _sender;
        private readonly Type _senderType = Plugin.GetType("Shirobot.Plugin.MyParser.Services.ProviderMessageSender", true)!;
        private int _sentCount;
        public ConcurrentQueue<IReadOnlyList<MessageSegment>> Sends { get; } = new();
        public ConcurrentQueue<MessageReference> Deleted { get; } = new();
        public ConcurrentQueue<(string Level, string Message)> Logs { get; } = new();
        public Func<MessageReference, Task>? OnDelete { get; set; }
        public Func<MessageEvent?, IReadOnlyList<MessageSegment>, CancellationToken, string, Task<SentMessage>>? OnSend { get; set; }
        public IMessageContext Messages { get; }

        public Environment()
        {
            Runtime.GetMethod("ResetForLoad")!.Invoke(null, null);
            _logger = RecallTestProxy.Create<IConsoleLogger>((method, args) =>
            {
                if (args is [string text]) Logs.Enqueue((method.Name, text));
                return method.Name == "get_IsEnabled" ? true : null;
            });
            _manager = Activator.CreateInstance(_managerType, [new PluginConfig()])!;
            Messages = RecallTestProxy.Create<IMessageContext>((method, args) =>
            {
                if (method.Name == "DeleteMessageAsync")
                {
                    var reference = (MessageReference)args[0]!;
                    Check(!((CancellationToken)args[1]!).IsCancellationRequested, "Recall used the cancelled parse token.");
                    Deleted.Enqueue(reference);
                    return OnDelete?.Invoke(reference) ?? Task.CompletedTask;
                }
                if (method.Name is "ReplyAsync" or "SendMessageAsync" or "QuoteReplyAsync")
                {
                    var segments = (IReadOnlyList<MessageSegment>)args[1]!;
                    Sends.Enqueue(segments);
                    var id = "sent-" + Interlocked.Increment(ref _sentCount);
                    var token = args.Length > 2 ? (CancellationToken)args[2]! : CancellationToken.None;
                    return OnSend?.Invoke(args[0] as MessageEvent, segments, token, id) ?? Task.FromResult(new SentMessage(id));
                }
                throw new Exception("Unexpected messaging call: " + method.Name);
            });
            var bot = RecallTestProxy.Create<IBotContext>((method, _) => method.Name switch
            {
                "get_Message" => Messages,
                "GetAdapterExtension" => null,
                _ => throw new Exception(method.Name),
            });
            var preparationType = Plugin.GetType("Shirobot.Plugin.MyParser.Services.ImageUploadPreparation", true)!;
            var imageUpload = Activator.CreateInstance(preparationType,
                [(Func<Uri, string?>)(_ => null),
                 (Func<byte[], string, Task<string>>)((bytes, _) => Task.FromResult("base64://" + Convert.ToBase64String(bytes))), null])!;
            _sender = Activator.CreateInstance(_senderType, [bot, imageUpload])!;
        }

        public Task Queue(MessageEvent source, Func<CancellationToken, Task> action)
        {
            using var scope = BotLog.BeginScope(_logger);
            var outcome = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Func<CancellationToken, Task> observed = async token =>
            {
                try { await action(token); outcome.TrySetResult(); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { outcome.TrySetResult(); throw; }
                catch (Exception ex) { outcome.TrySetException(ex); throw; }
            };
            ((Task)_managerType.GetMethod("QueueAsync")!.Invoke(_manager, [source, "test", observed])!).GetAwaiter().GetResult();
            var gate = (Lock)_managerType.GetField("_backgroundTasksLock", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_manager)!;
            lock (gate)
            {
                var workers = ((HashSet<Task>)_managerType.GetField("_backgroundTasks", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_manager)!).ToArray();
                if (workers.Length == 0) return outcome.Task.IsCompleted ? outcome.Task : Task.CompletedTask;
                return Task.WhenAll(workers.Append(outcome.Task));
            }
        }

        public Task<SentMessage> Send(MessageEvent source, MessageSegment segment) =>
            (Task<SentMessage>)_senderType.GetMethod("SendSegmentsAsync")!.Invoke(_sender, [source, new MessageSegment[] { segment }])!;

        public Task Delete(MessageEvent source, bool omitSelf = false) => (Task)_managerType.GetMethod("HandleMessageDeletedAsync")!.Invoke(_manager,
            [new MessageDeletedEvent { Platform = source.Platform, InstanceId = source.InstanceId, SelfId = omitSelf ? null : source.SelfId,
                Channel = source.Channel, MessageId = source.MessageId, SenderId = source.Sender.Id, OperatorId = source.Sender.Id }])!;

        public async ValueTask DisposeAsync() => await ((Task)_managerType.GetMethod("StopAsync")!.Invoke(_manager, null)!).WaitAsync(Timeout);
    }
}

public class RecallTestProxy : DispatchProxy
{
    private Func<MethodInfo, object?[], object?> _invoke = null!;
    internal static T Create<T>(Func<MethodInfo, object?[], object?> invoke) where T : class
    {
        var proxy = DispatchProxy.Create<T, RecallTestProxy>();
        ((RecallTestProxy)(object)proxy)._invoke = invoke;
        return proxy;
    }
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _invoke(targetMethod!, args ?? []);
}
