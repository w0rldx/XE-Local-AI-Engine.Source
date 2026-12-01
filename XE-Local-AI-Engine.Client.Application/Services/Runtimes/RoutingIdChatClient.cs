namespace XE_Local_AI_Engine.Client.Services.Runtimes;

using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

/// <summary>Wraps a runtime chat client so callers name the model by its routing id while the runtime receives its own wire id.</summary>
/// <remarks>
///     Each send hands the inner client a clone of the caller's options with <see cref="ChatOptions.ModelId" /> set to
///     the wire id, so caller-owned options are never mutated, and the response and every stream update report the
///     routing id whatever the inner client named.
/// </remarks>
public sealed class RoutingIdChatClient : DelegatingChatClient
{
    private readonly string _routingId;
    private readonly string _wireId;

    public RoutingIdChatClient(IChatClient innerClient, string routingId, string wireId)
        : base(innerClient)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(routingId);
        ArgumentException.ThrowIfNullOrWhiteSpace(wireId);
        _routingId = routingId;
        _wireId = wireId;
    }

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, WithWireId(options), cancellationToken);
        response.ModelId = _routingId;
        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var update in base.GetStreamingResponseAsync(messages, WithWireId(options), cancellationToken))
        {
            update.ModelId = _routingId;
            yield return update;
        }
    }

    private ChatOptions WithWireId(ChatOptions? options)
    {
        var clone = options?.Clone() ?? new ChatOptions();
        clone.ModelId = _wireId;
        return clone;
    }
}
