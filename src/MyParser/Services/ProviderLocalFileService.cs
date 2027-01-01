using System.Diagnostics;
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
            ParseTaskLog.Warning($"{description} 未完成: stage=background, {FailureLogDetails.Describe(ex, includeStack: true)}");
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
        if (string.IsNullOrWhiteSpace(localFilePath))
            throw new FileNotFoundException("未提供待上传的本地文件。");
        var localPath = Path.GetFullPath(localFilePath);
        var fileSize = new FileInfo(localPath).Length;

        if (message.Channel.Type is not (ChannelType.Group or ChannelType.Direct))
            throw new NotSupportedException("当前消息类型不支持文件上传。");

        var peerId = message.Channel.Id;
        if (string.IsNullOrWhiteSpace(peerId))
            throw new NotSupportedException("当前消息缺少渠道 ID，无法上传文件。");

        var fileApi = context.GetAdapterExtension<IQFileApi>();
        if (fileApi is null
            && MessageCapabilityProbe.Get(context.Message, message)?.NativeFeatures.HasFlag(MessageFeatures.File) != true)
            throw new NotSupportedException("当前适配器不支持文件上传或文件消息。");

        var uploadMode = preferBase64 ? "base64" : "file";
        var fileUri = preferBase64
            ? await MediaUriFormatter.FileToBase64UriAsync(localPath, cancellationToken).ConfigureAwait(false)
            : new Uri(localPath).AbsoluteUri;
        var fileName = Path.GetFileName(localPath);
        var stopwatch = Stopwatch.StartNew();
        var scene = GetMessageScene(message);
        var route = fileApi is null ? "file_message" : "qq_file_api";
        var contextText = $"provider={platformName}, media_id={mediaId}, stage=upload, route={route}, scene={scene}, mode={uploadMode}, bytes={fileSize}";

        if (fileApi is null)
        {
            // QQ 官方适配器等通过文件消息投递，不提供 QQ 群文件管理接口。
            var sent = await messageSender.SendSegmentsAsync(message,
                [new FileSegment(fileUri) { FileName = fileName, FileSize = fileSize }]).ConfigureAwait(false);
            DeliveryResponseException.EnsureAccepted(sent, "file_message");
            if (string.IsNullOrWhiteSpace(sent.MessageId))
            {
                if (sent.UploadedFile is { IsPublished: true } published)
                {
                    ParseTaskLog.Success($"文件已发布到会话: {contextText}, elapsed_ms={stopwatch.ElapsedMilliseconds}");
                    return $"{scene} FileId={published.FileId} Mode={uploadMode} elapsed={stopwatch.Elapsed:mm\\:ss}";
                }
                var detail = sent.UploadedFile is { IsPublished: false }
                    ? "平台只返回了上传凭据，未确认文件发布到会话。"
                    : "文件消息未返回消息 ID 或文件发布回执，无法确认是否送达。";
                throw new DeliveryResponseException("file_message", detail, unconfirmed: true);
            }
            ParseTaskLog.Success($"文件消息已发送: {contextText}, elapsed_ms={stopwatch.ElapsedMilliseconds}");
            return $"MessageId={sent.MessageId} Mode={uploadMode} elapsed={stopwatch.Elapsed:mm\\:ss}";
        }

        using var upload = ParseTaskLog.BeginTransfer(ParseTaskStage.Uploading, $"文件, provider={platformName}, media_id={mediaId}", fileSize);
        var fileId = message.Channel.Type == ChannelType.Group
            ? await fileApi.UploadGroupFileAsync(peerId, fileUri, fileName, cancellationToken: cancellationToken).ConfigureAwait(false)
            : await fileApi.UploadPrivateFileAsync(peerId, fileUri, fileName, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(fileId))
        {
            var reason = ParseTaskLog.Reason("delivery_unconfirmed", "上传接口没有返回文件 ID，无法确认是否上传");
            ParseTaskLog.Warning($"文件上传未确认: {contextText}, {reason}, elapsed_ms={stopwatch.ElapsedMilliseconds}");
            return $"{scene} Mode={uploadMode} status=unconfirmed (no FileId) elapsed={stopwatch.Elapsed:mm\\:ss}";
        }
        upload.Complete(null); // This file API does not report transferred bytes.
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
