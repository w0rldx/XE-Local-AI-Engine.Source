namespace XE_Local_AI_Engine.Client.Services.Vllm;

using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The managed vLLM runtime's verification facet: the per-node load test, which decides whether a model is offered.</summary>
public sealed class VllmVerification : IRuntimeVerification
{
    private readonly VllmLoadTest _loadTest;
    private readonly VllmModelStore _models;
    private readonly VllmFacade _vllm;

    public VllmVerification(VllmFacade vllm, VllmModelStore models, VllmLoadTest loadTest)
    {
        ArgumentNullException.ThrowIfNull(vllm);
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(loadTest);
        _vllm = vllm;
        _models = models;
        _loadTest = loadTest;
    }

    public string RuntimeId => RuntimeIds.Vllm;

    /// <inheritdoc />
    /// <remarks>An unknown key answers not verified.</remarks>
    public Task<RuntimeVerificationStatus> GetAsync(string artifactKey, CancellationToken ct)
    {
        var row = _models.GetStatus().Rows.FirstOrDefault(row => string.Equals(row.Entry.Id, artifactKey, StringComparison.Ordinal));
        return Task.FromResult(new RuntimeVerificationStatus
        {
            Verified = row?.Verified ?? false,
            VerifiedAtUtc = row is { Verified: true } ? row.VerifiedAtUtc : null,
            Running = _loadTest.Verifying.Contains(artifactKey, StringComparer.Ordinal),
            BudgetSupported = row?.BudgetSupported ?? false,
            LastFailure = row?.LastFailure
        });
    }

    /// <inheritdoc />
    /// <remarks>Runs detached; <c>NotFound</c> for an unknown key, <c>Unsupported</c> on a node that cannot run the runtime.</remarks>
    public async Task<RuntimeActionResult> StartAsync(string artifactKey, CancellationToken ct)
    {
        if (_models.FindEntry(artifactKey) is null)
        {
            return new RuntimeActionResult
            {
                Outcome = RuntimeActionOutcome.NotFound,
                Message = "This vLLM model is not on this node."
            };
        }

        var status = await _vllm.GetStatusAsync(ct);
        return status.State == VllmRuntimeState.Unsupported
            ? new RuntimeActionResult
            {
                Outcome = RuntimeActionOutcome.Unsupported,
                Message = status.Reason
            }
            : VllmManagement.ToRuntimeResult(await _loadTest.StartAsync(artifactKey, ct));
    }
}
