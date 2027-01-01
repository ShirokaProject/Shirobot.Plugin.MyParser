using System.Diagnostics;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

namespace Shirobot.Plugin.MyParser;

/// <summary>Keep a parse request and its sent messages tied to the original message, including late send results.</summary>
internal sealed class ParseResponseTracker(MessageEvent source, CancellationTokenSource cancellation)
{
    private static readonly AsyncLocal<ParseResponseTracker?> Current = new();
    private readonly MessageEvent _source = source;
    private readonly Lock _gate = new();
    private readonly Dictionary<MessageReference, IMessageContext> _sent = new();
    private readonly HashSet<MessageReference> _seen = [];
    private readonly CancellationToken _token = cancellation.Token;
    private bool _deleted;
    private bool _completed;
    private Task? _recall;
    private Task? _cancellationTask;

    public CancellationToken Token => _token;

    public IDisposable Enter()
    {
        var previous = Current.Value;
        Current.Value = this;
        return new Scope(previous);
    }

    public static CancellationToken GetCancellationToken(MessageEvent message) =>
        GetCurrent(message)?._token ?? CancellationToken.None;

    private static ParseResponseTracker? GetCurrent(MessageEvent message) =>
        Current.Value is { } tracker && tracker._source.Platform.Equals(message.Platform, StringComparison.OrdinalIgnoreCase)
        && tracker._source.InstanceId == message.InstanceId && tracker._source.SelfId == message.SelfId
        && tracker._source.Channel.Type == message.Channel.Type && tracker._source.Channel.Id == message.Channel.Id
        && tracker._source.MessageId == message.MessageId ? tracker : null;

    public static Task<SentMessage> SendAsync(IMessageContext messages, MessageEvent source,
        Func<CancellationToken, Task<SentMessage>> send, string? mediaType = null)
    {
        Task<SentMessage> Send(CancellationToken token) => SendLoggedAsync(send, mediaType, token);
        return GetCurrent(source) is { } tracker
            ? tracker.SendCoreAsync(messages, Send)
            : Send(CancellationToken.None);
    }

    private static async Task<SentMessage> SendLoggedAsync(Func<CancellationToken, Task<SentMessage>> send,
        string? mediaType, CancellationToken cancellationToken)
    {
        if (!ParseTaskLog.HasTask) return await send(cancellationToken).ConfigureAwait(false);
        if (mediaType is null)
        {
            using var delivery = ParseTaskLog.BeginStage(ParseTaskStage.Delivering);
            return await send(cancellationToken).ConfigureAwait(false);
        }

        using var activity = new Activity("ShiroBot.MediaUpload").Start();
        using var adapterSend = ParseTaskLog.BeginStage(ParseTaskStage.AdapterSend);
        var gate = new Lock();
        ParseTaskLog.Transfer? upload = null;
        IDisposable? deliveryStage = null;
        var closed = false;
        // An in-process adapter can report storage acknowledgements without changing its public send API.
        activity.SetCustomProperty("ShiroBot.MediaUpload.Progress", (Action<long, long, bool>)((bytes, total, completed) =>
        {
            lock (gate)
            {
                if (closed) return;
                adapterSend?.Dispose();
                upload ??= ParseTaskLog.BeginTransfer(ParseTaskStage.Uploading, mediaType, total);
                if (completed)
                {
                    upload.Complete(bytes);
                    deliveryStage = ParseTaskLog.BeginStage(ParseTaskStage.Delivering);
                    closed = true;
                }
                else upload.Report(bytes, total);
            }
        }));
        try
        {
            return await send(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (gate)
            {
                closed = true;
                deliveryStage?.Dispose();
                upload?.Dispose();
            }
        }
    }

    private async Task<SentMessage> SendCoreAsync(IMessageContext messages, Func<CancellationToken, Task<SentMessage>> send)
    {
        ThrowIfCancelled();
        var sent = await send(_token).ConfigureAwait(false);
        if (sent.IsSuccess && !string.IsNullOrWhiteSpace(sent.MessageId))
        {
            var reference = sent.Reference ?? new MessageReference(_source.InstanceId ?? _source.Platform, _source.Channel, sent.MessageId);
            bool recall;
            lock (_gate)
            {
                recall = _seen.Add(reference) && _deleted;
                if (!_deleted) _sent.TryAdd(reference, messages);
            }
            // Some adapters finish an upload even after cancellation. Recall as soon as its ID is known.
            if (recall) await TryRecallAsync(reference, messages).ConfigureAwait(false);
        }
        ThrowIfCancelled();
        return sent;
    }

    private void ThrowIfCancelled()
    {
        lock (_gate)
            if (_deleted) throw new OperationCanceledException("The original message was deleted.", _token);
        _token.ThrowIfCancellationRequested();
    }

    public Task RecallAsync()
    {
        KeyValuePair<MessageReference, IMessageContext>[] sent;
        TaskCompletionSource completion;
        lock (_gate)
        {
            if (_recall is not null) return _recall;
            _deleted = true;
            Cancel();
            sent = _sent.ToArray();
            _sent.Clear();
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _recall = completion.Task;
        }
        _ = RecallAllAsync(sent, completion);
        return completion.Task;
    }

    private async Task RecallAllAsync(KeyValuePair<MessageReference, IMessageContext>[] sent, TaskCompletionSource completion)
    {
        try
        {
            await Task.WhenAll(sent.Select(pair => TryRecallAsync(pair.Key, pair.Value))).ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (Exception ex) { completion.TrySetException(ex); }
    }

    private static async Task TryRecallAsync(MessageReference reference, IMessageContext messages)
    {
        // Cleanup needs its own token: the parse token was cancelled by the same recall event.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await messages.DeleteMessageAsync(reference, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            DiagnosticLog.Info($"MyParser 跟随撤回解析结果: channel={reference.Channel.Id}, message_id={reference.MessageId}");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Warning($"MyParser 跟随撤回失败: channel={reference.Channel.Id}, message_id={reference.MessageId}, error={ex.GetType().Name}");
        }
    }

    public void Cancel()
    {
        lock (_gate)
        {
            if (_completed) return;
            // Adapter callbacks may block or re-enter the task manager. Never run them under either lock.
            _cancellationTask ??= ObserveCancellationAsync(cancellation.CancelAsync());
        }
    }

    private static async Task ObserveCancellationAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception ex) { DiagnosticLog.Warning($"MyParser 解析取消回调失败: {ex.GetBaseException().GetType().Name}"); }
    }

    public async Task CompleteAsync()
    {
        Task? pending;
        lock (_gate)
        {
            _completed = true;
            pending = _cancellationTask;
        }
        if (pending is not null) await pending.ConfigureAwait(false);
        cancellation.Dispose();
    }

    private sealed class Scope(ParseResponseTracker? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
