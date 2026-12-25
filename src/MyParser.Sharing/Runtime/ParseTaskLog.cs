using ShiroBot.SDK.Abstractions;

namespace Shirobot.Plugin.MyParser;

internal sealed class ParseTaskLog : IDisposable
{
    private static readonly AsyncLocal<string?> CurrentPrefix = new();
    private readonly string? _previousPrefix = CurrentPrefix.Value;

    public ParseTaskLog(string platform, string trigger)
    {
        CurrentPrefix.Value = $"task={Guid.NewGuid():N} platform={platform} trigger={trigger} | ";
    }

    public void Dispose() => CurrentPrefix.Value = _previousPrefix;

    public static string Reason(string code, string description) => $"原因：{description} [reason={code}]";

    public static void Info(string message) => BotLog.Info(CurrentPrefix.Value + message);
    public static void Success(string message) => BotLog.Success(CurrentPrefix.Value + message);
    public static void Warning(string message) => BotLog.Warning(CurrentPrefix.Value + message);
    public static void Error(string message) => BotLog.Error(CurrentPrefix.Value + message);
}
