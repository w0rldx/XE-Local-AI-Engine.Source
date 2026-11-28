namespace XE_Local_AI_Engine.Client.Services.ExternalProviders.Implementation;

/// <summary>
///     The node's one gate around a full external reconciliation and a managed model's forget. A singleton, since the reconciler is
///     scoped: a pass holds it from its snapshot through its settings write, so a forget never lands inside a pass.
/// </summary>
public sealed class ExternalProviderReconciliationGate : IDisposable
{
    private readonly SemaphoreSlim _gate = new(initialCount: 1, maxCount: 1);

    public Task WaitAsync(CancellationToken cancellationToken) =>
        _gate.WaitAsync(cancellationToken);

    public void Release() =>
        _ = _gate.Release();

    public void Dispose() =>
        _gate.Dispose();
}
