namespace XE_Local_AI_Engine.Client.Services.ExternalProviders;

/// <summary>
///     The one write path for external connections: the encrypted store plus every side effect a save owes the rest of
///     the node.
/// </summary>
/// <remarks>
///     Endpoints call THIS, never <see cref="IExternalProviderStore" /> directly. A bare store write would leave the
///     model unroutable (no provider-map row), possibly not tool-capable (no allow-list entry), and — after an API-key
///     edit — still being sent to with the previous key from a cached chat client.
/// </remarks>
public interface IExternalProviderAdministrationService
{
    /// <summary>
    ///     Saves one connection and reconciles the derived state. On
    ///     <see cref="ExternalProviderWriteResult.Superseded" /> nothing is reconciled, because nothing was written.
    /// </summary>
    /// <exception cref="ExternalProviderValidationException">The request violates the stored shape's contract.</exception>
    Task<ExternalProviderWriteResult> SaveConnectionAsync(ExternalProviderConnectionSaveRequest request, CancellationToken cancellationToken = default);

    /// <summary>Deletes one connection, its models' routing, its allow-list entries, and — when it was selected — the node default.</summary>
    Task<ExternalProviderWriteResult> DeleteConnectionAsync(string connectionId, string? expectedRevision, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Re-projects the engine-managed models after a verify, delete or runtime change: drops the registry snapshot and
    ///     reconciles. Never clears the chat-client cache, which would dispose clients serving unrelated turns.
    /// </summary>
    Task RefreshManagedAsync(CancellationToken cancellationToken = default);

    /// <summary>
    ///     After an operator deleted the engine-managed model <paramref name="wireId" />: drops the registry snapshot and removes
    ///     exactly that model's routing, allow-list entry and node default (<see cref="IExternalProviderReconciler.ForgetManagedModelAsync" />).
    /// </summary>
    Task<ManagedModelForgetOutcome> ForgetManagedModelAsync(string wireId, CancellationToken cancellationToken = default);
}
