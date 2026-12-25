using ShiroBot.SDK.Models;

namespace Shirobot.Plugin.MyParser.Services;

internal sealed class DeliveryResponseException(string operation, string? error, bool unconfirmed = false)
    : Exception(string.IsNullOrWhiteSpace(error)
        ? unconfirmed ? "适配器未返回确认 ID。" : "适配器拒绝了请求，但没有提供原因。"
        : error)
{
    public string Operation { get; } = operation;
    public bool IsUnconfirmed { get; } = unconfirmed;

    public static void EnsureAccepted(SentMessage sent, string operation)
    {
        if (!sent.IsSuccess)
            throw new DeliveryResponseException(operation, sent.ErrorMessage);
    }
}
