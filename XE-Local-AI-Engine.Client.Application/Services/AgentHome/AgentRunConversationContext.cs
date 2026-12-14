namespace XE_Local_AI_Engine.Client.Services.AgentHome;

/// <summary>
///     Per-root-invocation conversation context, flowed implicitly through the agent tool loop as an
///     <see cref="AsyncLocal{T}" />.
/// </summary>
/// <remarks>
///     The MAF tool surface carries no per-invocation context, and the <c>run_in_agent_home</c> request is
///     deserialized from model-supplied JSON, so threading the active conversation id — which decides whether
///     uploaded attachments are staged into the sandbox — through the tool args would make it model-forgeable. The
///     chat send seeds it here when the root tool loop begins and the gateway forwards <see cref="Current" /> into
///     the internal prepare request. Default-safe: a null <see cref="Current" /> stages no attachments.
/// </remarks>
/// <seealso cref="XE_Local_AI_Engine.Client.Services.Capacity.SpawnContext" />
public static class AgentRunConversationContext
{
    private static readonly AsyncLocal<Scope?> Ambient = new();

    public static Guid? Current => Ambient.Value?.ConversationId;

    // A nested tool loop must keep the rerun's selection, including an explicit empty selection.
    internal static IReadOnlySet<Guid>? AttachmentFileIds => Ambient.Value?.SelectedFileIds;

    public static IDisposable BeginScope(Guid conversationId) =>
        new Scope(conversationId, AttachmentFileIds);

    internal static IDisposable BeginAttachmentScope(Guid conversationId, IReadOnlyList<Guid>? fileIds) =>
        new Scope(conversationId, fileIds?.ToHashSet() ?? []);

    private sealed class Scope : IDisposable
    {
        private readonly Scope? _previous;

        public Scope(Guid conversationId, IReadOnlySet<Guid>? attachmentFileIds)
        {
            ConversationId = conversationId;
            SelectedFileIds = attachmentFileIds;
            _previous = Ambient.Value;
            Ambient.Value = this;
        }

        public Guid ConversationId { get; }

        public IReadOnlySet<Guid>? SelectedFileIds { get; }

        public void Dispose()
        {
            Ambient.Value = _previous;
        }
    }
}
