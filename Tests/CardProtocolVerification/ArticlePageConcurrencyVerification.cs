using System.Reflection;
using Avalonia.Controls;
using Shirobot.Plugin.MyParser;
using Shirobot.Plugin.MyParser.Parsing;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Plugin;

internal static class ArticlePageConcurrencyVerification
{
    public static async Task RunAsync()
    {
        var assembly = typeof(MyParserPlugin).Assembly;
        var sharing = typeof(PluginConfig).Assembly;
        var logType = sharing.GetType("Shirobot.Plugin.MyParser.ParseTaskLog", throwOnError: true)!;
        var stageType = sharing.GetType("Shirobot.Plugin.MyParser.ParseTaskStage", throwOnError: true)!;
        var triggerType = sharing.GetType("Shirobot.Plugin.MyParser.ParseTaskTrigger", throwOnError: true)!;
        var beginStage = logType.GetMethod("BeginStage")!;
        var renderStage = Enum.Parse(stageType, "Rendering");
        var logger = new CapturedLog();
        using var loggerScope = BotLog.BeginScope(logger);
        using var taskScope = (IDisposable)Activator.CreateInstance(logType,
            ["qq", Enum.Parse(triggerType, "Auto"), DateTimeOffset.UtcNow.AddSeconds(-1)])!;

        var host = DispatchProxy.Create<IProviderHostServices, PageHost>();
        var fixture = (PageHost)host;
        fixture.BeginRender = () => (IDisposable)beginStage.Invoke(null, [renderStage])!;
        var pagesType = assembly.GetType("Shirobot.Plugin.MyParser.Views.ArticlePages`1", throwOnError: true)!
            .MakeGenericType(typeof(Border));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var media = new ParsedMedia { ProviderId = "test", ProviderName = "test", MediaId = "page" };
        var rendering = (Task<IReadOnlyList<string>>)pagesType.GetMethod("RenderAsync")!
            .Invoke(null, [host, new object(), media, null, timeout.Token])!;

        await fixture.Started[1].Task.WaitAsync(timeout.Token);
        await fixture.Started[2].Task.WaitAsync(timeout.Token);
        if (fixture.Started[3].Task.IsCompleted)
            throw new Exception("Article rendering exceeded two in-flight pages.");
        fixture.Release[2].TrySetResult();
        await fixture.Started[3].Task.WaitAsync(timeout.Token);
        fixture.Release[3].TrySetResult();
        fixture.Release[1].TrySetResult();
        if (!(await rendering).SequenceEqual(["page", "page_2", "page_3", "page_4"]))
            throw new Exception("Out-of-order page completion changed delivery order.");

        logType.GetMethod("Finish")!.Invoke(null, [false]);
        if (logger.Lines is not [var summary] ||
            !summary.Contains("阶段耗时:") || !summary.Contains("渲染卡片=") ||
            !summary.Contains("（4 次）") || !summary.Contains("总耗时="))
            throw new Exception("Page timings were not combined in the task summary.");

        Console.WriteLine("Article pages verified: bounded concurrency, ordered results and one timing summary.");
    }

    public class PageHost : DispatchProxy
    {
        public Func<IDisposable> BeginRender { get; set; } = null!;
        public TaskCompletionSource[] Started { get; } = CreateSignals();
        public TaskCompletionSource[] Release { get; } = CreateSignals();

        protected override object Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name != nameof(IProviderHostServices.RenderCardUriAsync)) throw new NotSupportedException();
            var page = args![0]!;
            if ((string)args[2]! == "page") page.GetType().GetProperty("Count")!.SetValue(page, Started.Length);
            return RenderAsync((int)page.GetType().GetProperty("Index")!.GetValue(page)!,
                (string)args[2]!, (CancellationToken)args[3]!);
        }

        private async Task<string> RenderAsync(int index, string mediaId, CancellationToken token)
        {
            using var render = BeginRender();
            Started[index].TrySetResult();
            if (index > 0) await Release[index].Task.WaitAsync(token);
            return mediaId;
        }

        private static TaskCompletionSource[] CreateSignals() => Enumerable.Range(0, 4)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
    }

    private sealed class CapturedLog : IConsoleLogger
    {
        public List<string> Lines { get; } = [];
        public bool IsEnabled { get; set; } = true;
        public void Log(string message) => Lines.Add(message);
        public void Info(string message) => Log(message);
        public void Success(string message) => Log(message);
        public void Warning(string message) => Log(message);
        public void Error(string message) => Log(message);
    }
}
