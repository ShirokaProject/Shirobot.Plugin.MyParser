using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using Shirobot.Plugin.MyParser.Services;

namespace Shirobot.Plugin.MyParser.MessageHandling;

/// <summary>一次语音投递最终走的是哪一级。</summary>
internal enum VoiceDeliveryLevel
{
    /// <summary>1. 原音频直接作为语音发送。</summary>
    Original,
    /// <summary>2. 编码成 Silk 后作为语音发送（QQ）。</summary>
    Silk,
    /// <summary>3. 都发不了，上传原音频文件（MP3）。</summary>
    File,
}

/// <summary>要发的一段音频。</summary>
/// <param name="LocalPath">下载好的原音频（MP3）。</param>
/// <param name="PreparedSilk">提前开始的 Silk 编码；null 时需要时再编码。</param>
/// <param name="OnVoiceSent">每条语音发出后的回调（例如登记「回复 mp3 获取文件」）。</param>
internal sealed record VoicePackage(
    string ProviderId,
    string ProviderName,
    string MediaId,
    string LocalPath,
    string FileNamePrefix,
    Task<IReadOnlyList<RecordOutgoingSegment>>? PreparedSilk = null,
    Action<string>? OnVoiceSent = null);

/// <summary>
/// 多平台语音兜底发送。按顺序尝试：
/// 1. 原音频直接发语音（平台支持语音且不需要 Silk 时）；
/// 2. 官方 QQ 分段编码 Silk；其他 QQ 按配置编码，或在原音频被拒绝后编码；
/// 3. 都发不了时上传原 MP3 文件。
/// </summary>
internal sealed class VoiceFallbackSender(IMessageContext? messages, IProviderHostServices host, PluginConfig config)
{
    // QQ OpenAPI 的语音按短段发送，避免整首音频触发时长限制。
    internal const int OfficialQqSegmentSeconds = 300;

    /// <summary>官方 QQ 使用分段 Silk；其他 QQ 会话遵循编码开关。</summary>
    public bool NeedsSilk(MessageEvent message, bool preferFileInQqGroups = false) =>
        !PrefersGroupFile(message, preferFileInQqGroups)
        && (IsOfficialQq(message) || config.EnableSilkEncoding && IsQq(message)) && SupportsVoice(message);

    public bool SupportsVoice(MessageEvent message) =>
        MessageCapabilityProbe.Get(messages, message) is not { } capabilities
        || capabilities.NativeFeatures.HasFlag(MessageFeatures.Audio);

    /// <summary>按三级兜底发送；全部失败时抛出最后一次的异常，由调用方上报。</summary>
    public async Task<VoiceDeliveryLevel> SendAsync(MessageEvent message, VoicePackage package, CancellationToken cancellationToken,
        bool preferFileInQqGroups = false)
    {
        Exception? lastError = null;
        if (!PrefersGroupFile(message, preferFileInQqGroups) && SupportsVoice(message))
        {
            // QQ 可能接受原音频但无法播放。启用 Silk 时，失败后直接上传文件。
            VoiceDeliveryLevel[] levels = IsOfficialQq(message) || IsQq(message) && config.EnableSilkEncoding
                ? [VoiceDeliveryLevel.Silk]
                : !IsQq(message) ? [VoiceDeliveryLevel.Original]
                : [VoiceDeliveryLevel.Original, VoiceDeliveryLevel.Silk];
            foreach (var level in levels)
            {
                try
                {
                    IReadOnlyList<RecordOutgoingSegment> records = level == VoiceDeliveryLevel.Silk
                        ? await (package.PreparedSilk ?? EncodeSilkAsync(message, package, cancellationToken)).ConfigureAwait(false)
                        : [new RecordOutgoingSegment(await host.BuildRecordUriAsync(package.LocalPath, cancellationToken).ConfigureAwait(false))];
                    await SendVoiceAsync(message, package, records, cancellationToken).ConfigureAwait(false);
                    return Log(package, level);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (MediaDeliveryFailure ex) when (ex.IsUnconfirmed) { throw; }
                catch (Exception ex)
                {
                    lastError = ex;
                    BotLog.Warning($"MyParser {package.ProviderName} 语音发送失败: media_id={package.MediaId}, variant={level}, error={ex.Message}");
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            BotLog.Info($"MyParser {package.ProviderName} 原音频文件上传中: media_id={package.MediaId}");
            var upload = await host.UploadLocalFileAsync(config, message, package.LocalPath,
                package.ProviderName, package.MediaId, preferBase64: config.FileProtocol == 0).ConfigureAwait(false);
            BotLog.Info($"MyParser {package.ProviderName} 原音频文件上传完成: media_id={package.MediaId}, {upload}");
            return Log(package, VoiceDeliveryLevel.File);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            BotLog.Warning($"MyParser {package.ProviderName} 音频文件上传失败: media_id={package.MediaId}, error={ex.Message}");
            throw lastError is null ? ex : new AggregateException("语音和文件都发送失败。", lastError, ex);
        }
    }

    /// <summary>编码 Silk 语音（可能分成多段）。</summary>
    public async Task<IReadOnlyList<RecordOutgoingSegment>> EncodeSilkAsync(
        MessageEvent message, VoicePackage package, CancellationToken cancellationToken)
    {
        BotLog.Info($"MyParser {package.ProviderName} 语音编码中: media_id={package.MediaId}, max_segment_seconds={(IsOfficialQq(message) ? OfficialQqSegmentSeconds : 0)}");
        var variants = await host.BuildSilkRecordVariantsAsync(config,
            new ProviderRecordBuildRequest(package.ProviderId, package.ProviderName, package.MediaId, package.LocalPath, package.FileNamePrefix)
            {
                MaxSegmentSeconds = IsOfficialQq(message) ? OfficialQqSegmentSeconds : null,
            },
            cancellationToken).ConfigureAwait(false);
        var records = new List<RecordOutgoingSegment>();
        foreach (var variant in variants)
        {
            var record = new RecordOutgoingSegment(await host.BuildRecordUriAsync(variant.Path, cancellationToken).ConfigureAwait(false));
            records.Add(IsOfficialQq(message) ? record with { FileName = variant.DisplayName + ".silk" } : record);
        }
        BotLog.Info($"MyParser {package.ProviderName} 语音编码完成: media_id={package.MediaId}, segments={records.Count}");
        return records;
    }

    private async Task SendVoiceAsync(MessageEvent message, VoicePackage package,
        IReadOnlyList<RecordOutgoingSegment> records, CancellationToken cancellationToken)
    {
        if (records.Count == 0) throw new InvalidOperationException("没有可发送的语音。");
        if (records.Count > MediaDeliveryLimits.MaxVoiceSegments)
            throw new InvalidOperationException("语音分段过多，改用文件投递。");
        var delivered = 0;
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                BotLog.Info($"MyParser {package.ProviderName} 语音上传并发送中: media_id={package.MediaId}, segment={delivered + 1}/{records.Count}");
                var sent = await host.SendSegmentsAsync(message, [record]).ConfigureAwait(false);
                if (!sent.IsSuccess)
                    throw new InvalidOperationException(sent.ErrorMessage ?? "适配器拒绝发送语音。");
                if (string.IsNullOrWhiteSpace(sent.MessageId)) throw MediaDeliveryFailure.Unconfirmed();
                BotLog.Info($"MyParser {package.ProviderName} 语音已发送: media_id={package.MediaId}, segment={delivered + 1}/{records.Count}");
                package.OnVoiceSent?.Invoke(sent.MessageId);
                delivered++;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && delivered == 0 && NetworkRetry.IsTransient(ex))
            {
                throw MediaDeliveryFailure.Unconfirmed(ex);
            }
            // 已经发出一段时不再往下兜底，免得同一首歌又以文件形式发一遍。
            catch (Exception ex) when (delivered > 0 && ex is not OperationCanceledException)
            {
                BotLog.Warning($"MyParser {package.ProviderName} 分段语音部分发送失败: media_id={package.MediaId}, sent={delivered}/{records.Count}, error={ex.Message}");
                return;
            }
        }
    }

    private static bool IsOfficialQq(MessageEvent message) =>
        string.Equals(message.Platform, "qq-official", StringComparison.OrdinalIgnoreCase);

    private static bool PrefersGroupFile(MessageEvent message, bool preferFileInQqGroups) =>
        preferFileInQqGroups && message.Channel.Type == ChannelType.Group && IsQq(message);

    private static bool IsQq(MessageEvent message) =>
        IsOfficialQq(message) || string.Equals(message.Platform, "qq", StringComparison.OrdinalIgnoreCase);

    private static VoiceDeliveryLevel Log(VoicePackage package, VoiceDeliveryLevel level)
    {
        global::Shirobot.Plugin.MyParser.DiagnosticLog.Info($"MyParser 语音投递: media_id={package.MediaId}, level={level}");
        return level;
    }
}
