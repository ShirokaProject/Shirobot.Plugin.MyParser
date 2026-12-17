using System.Diagnostics;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using ShiroBot.Model.QQ;
using Shirobot.Plugin.MyParser.Media;
using Shirobot.Plugin.MyParser.MessageHandling;

namespace Shirobot.Plugin.MyParser.Services;

internal sealed class ProviderLocalFileService(IBotContext context, ProviderMessageSender messageSender)
{
    public Task RunLoggedBackgroundAsync(string description, Func<Task> action) => Task.Run(async () =>
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            BotLog.Warning($"MyParser {description} 未完成: {ex.Message}");
        }
    });

    public string ResolveCookiePath(string fileName)
    {
        var cookieDirectory = Path.Combine(context.PluginDirectory, "cookies");
        Directory.CreateDirectory(cookieDirectory);
        return Path.Combine(cookieDirectory, Path.GetFileName(fileName));
    }

    public Task<string> UploadLocalVideoFileAsync(
        PluginConfig config,
        MessageEvent message,
        string? localVideoPath,
        string platformName,
        string mediaId) => UploadLocalFileAsync(config, message, localVideoPath, platformName, mediaId);

    public async Task<string> UploadLocalFileAsync(
        PluginConfig config,
        MessageEvent message,
        string? localFilePath,
        string platformName,
        string mediaId,
        bool preferBase64 = false)
    {
        var cancellationToken = ParseResponseTracker.GetCancellationToken(message);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(localFilePath) || !File.Exists(localFilePath))
            throw new InvalidOperationException("本地文件不存在。");

        if (message.Channel.Type is not (ChannelType.Group or ChannelType.Direct))
            throw new NotSupportedException("当前消息类型不支持文件上传。");

        var peerId = message.Channel.Id;
        if (string.IsNullOrWhiteSpace(peerId))
            throw new NotSupportedException("当前消息缺少渠道 ID，无法上传文件。");

        var fileApi = context.GetAdapterExtension<IQFileApi>();
        if (fileApi is null
            && MessageCapabilityProbe.Get(context.Message, message)?.NativeFeatures.HasFlag(MessageFeatures.File) != true)
            throw new NotSupportedException("当前适配器不支持文件上传或文件消息。");

        var localPath = Path.GetFullPath(localFilePath);
        var fileSize = new FileInfo(localPath).Length;
        var uploadMode = preferBase64 ? "base64" : "file";
        var fileUri = preferBase64
            ? await MediaUriFormatter.FileToBase64UriAsync(localPath, cancellationToken).ConfigureAwait(false)
            : new Uri(localPath).AbsoluteUri;
        var fileName = Path.GetFileName(localPath);
        var stopwatch = Stopwatch.StartNew();
        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser {platformName} 文件上传开始: media_id={mediaId}, mode={uploadMode}, file_mb={fileSize / 1024d / 1024d:F2}, file={localPath}");

        if (fileApi is null)
        {
            // QQ 官方适配器等通过文件消息投递，不提供 QQ 群文件管理接口。
            var sent = await messageSender.SendSegmentsAsync(message,
                [new FileSegment(fileUri) { FileName = fileName, FileSize = fileSize }]).ConfigureAwait(false);
            if (!sent.IsSuccess || string.IsNullOrWhiteSpace(sent.MessageId))
                throw new InvalidOperationException("文件消息发送没有返回消息 ID。");
            return $"MessageId={sent.MessageId} Mode={uploadMode} elapsed={stopwatch.Elapsed:mm\\:ss}";
        }

        var isGroup = message.Channel.Type == ChannelType.Group;
        var fileId = isGroup
            ? await fileApi.UploadGroupFileAsync(peerId, fileUri, fileName, cancellationToken: cancellationToken).ConfigureAwait(false)
            : await fileApi.UploadPrivateFileAsync(peerId, fileUri, fileName, cancellationToken: cancellationToken).ConfigureAwait(false);
        var scene = isGroup ? "group" : "friend";
        if (string.IsNullOrWhiteSpace(fileId))
            BotLog.Warning($"MyParser 文件上传返回空 FileId；不再按失败处理。scene={scene}, mode={uploadMode}");
        return $"{scene} FileId={fileId} Mode={uploadMode} elapsed={stopwatch.Elapsed:mm\\:ss}";
    }

    public string GetMessageScene(MessageEvent message) => message.Channel.Type switch
    {
        ChannelType.Group => "group",
        ChannelType.Direct => "friend",
        ChannelType.Thread => "thread",
        ChannelType.Other => "other",
        _ => "unknown",
    };
}
