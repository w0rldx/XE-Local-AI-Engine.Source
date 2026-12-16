namespace XE_Local_AI_Engine.Client.Services.Chat.Implementation;

using System.Threading.Channels;
using XE_Local_AI_Engine.Client.Services.Events;

/// <summary>
///     Fans the worker dispatcher's per-invocation events into ONE turn's stream: state snapshots to the pump's
///     channel, tool-call, notice, approval and question payloads straight to the SSE sink.
/// </summary>
/// <remarks>
///     Every handler filters on the turn's own <c>requestId</c>, so a concurrent turn's events are never mixed in.
///     Ordered <c>parts[]</c> accumulation happens HERE for tool calls and notices, part of the reload render source,
///     and not for approvals or questions, which the resolve endpoint clears; a question still pending on reconnect
///     is replayed from <c>InvocationState.PendingQuestion</c>. Subscription happens in the constructor so it covers
///     every pre-ownership exit, and <see cref="Dispose" /> is idempotent.
/// </remarks>
internal sealed class ChatStreamEventForwarder : IDisposable
{
    private readonly NodeChatMessageCorrelation _correlation;
    private readonly IWorkerEventDispatcher _dispatcher;
    private readonly IChatStreamEventSink _eventSink;
    private readonly NodeChatPartAccumulator _parts;
    private readonly Guid _requestId;
    private readonly NodeChatStreamSequence _sequence;
    private readonly ChannelWriter<InvocationState> _stateWriter;
    private readonly TimeProvider _timeProvider;

    private int _disposed;

    public ChatStreamEventForwarder(IWorkerEventDispatcher dispatcher,
        NodeChatMessageCorrelation correlation,
        Guid requestId,
        ChannelWriter<InvocationState> stateWriter,
        IChatStreamEventSink eventSink,
        NodeChatStreamSequence sequence,
        NodeChatPartAccumulator parts,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        _dispatcher = dispatcher;
        ArgumentNullException.ThrowIfNull(correlation);
        _correlation = correlation;
        _requestId = requestId;
        ArgumentNullException.ThrowIfNull(stateWriter);
        _stateWriter = stateWriter;
        ArgumentNullException.ThrowIfNull(eventSink);
        _eventSink = eventSink;
        ArgumentNullException.ThrowIfNull(sequence);
        _sequence = sequence;
        ArgumentNullException.ThrowIfNull(parts);
        _parts = parts;
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;

        _dispatcher.InvocationStateChanged += OnInvocationStateChanged;
        _dispatcher.ToolCallLifecycleChanged += OnToolCallLifecycleChanged;
        _dispatcher.ToolCallOutputChanged += OnToolCallOutputChanged;
        _dispatcher.TurnNoticeChanged += OnTurnNoticeChanged;
        _dispatcher.ApprovalRequestedChanged += OnApprovalRequestedChanged;
        _dispatcher.UserQuestionRequestedChanged += OnUserQuestionRequestedChanged;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _dispatcher.InvocationStateChanged -= OnInvocationStateChanged;
        _dispatcher.ToolCallLifecycleChanged -= OnToolCallLifecycleChanged;
        _dispatcher.ToolCallOutputChanged -= OnToolCallOutputChanged;
        _dispatcher.TurnNoticeChanged -= OnTurnNoticeChanged;
        _dispatcher.ApprovalRequestedChanged -= OnApprovalRequestedChanged;
        _dispatcher.UserQuestionRequestedChanged -= OnUserQuestionRequestedChanged;
    }

    private void OnInvocationStateChanged(object? sender, InvocationStateChangedEventArgs args)
    {
        // A caller can supply a request id matching a private turn while waiting for the dispatcher.
        if (args.State.InvocationId == _requestId && !args.State.ExcludeFromChatStreaming)
        {
            _stateWriter.TryWrite(args.State);
        }
    }

    private void OnToolCallLifecycleChanged(object? sender, ToolCallLifecycleChangedEventArgs args)
    {
        if (args.Payload.InvocationId == _requestId)
        {
            var toolSequence = _sequence.Next();
            ChatStreamEventMapper.AccumulateToolPart(_parts, args.Payload, toolSequence);
            _eventSink.TryWrite(ChatStreamEventMapper.ToolCallEvent(_correlation.ConversationId, _correlation.MessageId, _correlation.RequestId, args.Payload, NowUnixMilliseconds(),
                toolSequence));
        }
    }

    // Coalesced and bounded at the source, so frames reach the sink already batched; like its siblings, a frame the sink drops keeps
    // its number and the sink's reconcile repairs the gap. Never accumulated into parts[]: the completed phase carries the tail.
    private void OnToolCallOutputChanged(object? sender, ToolCallOutputChangedEventArgs args)
    {
        if (args.Payload.InvocationId == _requestId)
        {
            _eventSink.TryWrite(ChatStreamEventMapper.ToolCallOutputEvent(_correlation.ConversationId, _correlation.MessageId, _correlation.RequestId, args.Payload,
                NowUnixMilliseconds(), _sequence.Next()));
        }
    }

    private void OnTurnNoticeChanged(object? sender, TurnNoticeChangedEventArgs args)
    {
        if (args.Payload.InvocationId == _requestId)
        {
            var noticeSequence = _sequence.Next();
            ChatStreamEventMapper.AccumulateNotice(_parts, args.Payload, noticeSequence);
            _eventSink.TryWrite(ChatStreamEventMapper.NoticeEvent(_correlation.ConversationId, _correlation.MessageId, _correlation.RequestId, args.Payload, NowUnixMilliseconds(),
                noticeSequence));
        }
    }

    private void OnApprovalRequestedChanged(object? sender, ApprovalRequestedChangedEventArgs args)
    {
        if (args.Payload.InvocationId == _requestId)
        {
            _eventSink.TryWrite(ChatStreamEventMapper.ApprovalRequestedEvent(_correlation.ConversationId, _correlation.MessageId, _correlation.RequestId, args.Payload,
                NowUnixMilliseconds(), _sequence.Next()));
        }
    }

    private void OnUserQuestionRequestedChanged(object? sender, UserQuestionRequestedChangedEventArgs args)
    {
        if (args.Payload.InvocationId == _requestId)
        {
            _eventSink.TryWrite(ChatStreamEventMapper.QuestionRequestedEvent(_correlation.ConversationId, _correlation.MessageId, _correlation.RequestId, args.Payload,
                NowUnixMilliseconds(), _sequence.Next()));
        }
    }

    private long NowUnixMilliseconds()
    {
        return _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
    }
}
