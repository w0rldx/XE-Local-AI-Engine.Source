namespace XE_Local_AI_Engine.Client.Services.Runtimes.Llama;

using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The llama.cpp verification facet: an optional badge, "verified" while the launch stamp stored with the pass equals a fresh one.</summary>
/// <remarks>The load test is resolved per call: it reaches the profile resolver and the supervisor, which the registry must not build eagerly.</remarks>
public sealed class LlamaCppVerification : IRuntimeVerification
{
    private readonly Func<LlamaCppLoadTest> _loadTest;
    private readonly LlamaVerificationStore _store;

    public LlamaCppVerification(Func<LlamaCppLoadTest> loadTest, LlamaVerificationStore store)
    {
        ArgumentNullException.ThrowIfNull(loadTest);
        ArgumentNullException.ThrowIfNull(store);
        _loadTest = loadTest;
        _store = store;
    }

    /// <inheritdoc />
    public string RuntimeId => RuntimeIds.LlamaCpp;

    /// <inheritdoc />
    /// <remarks>
    ///     A model never verified answers without reading any launch input; a stored pass is checked by
    ///     <see cref="LlamaCppLoadTest.IsPassCurrentAsync" />, which reads cheap launch inputs only. Running means a Verify is running.
    /// </remarks>
    public async Task<RuntimeVerificationStatus> GetAsync(string artifactKey, CancellationToken ct)
    {
        var loadTest = _loadTest();
        var entry = await _store.GetAsync(artifactKey, ct);
        var verified = entry?.Key is not null && await loadTest.IsPassCurrentAsync(entry, ct);
        return new RuntimeVerificationStatus
        {
            Verified = verified,
            VerifiedAtUtc = verified ? entry!.VerifiedAtUtc : null,
            Running = loadTest.Verifying.Contains(artifactKey, StringComparer.Ordinal),
            BudgetSupported = false,
            LastFailure = entry?.LastFailure
        };
    }

    /// <inheritdoc />
    public Task<RuntimeActionResult> StartAsync(string artifactKey, CancellationToken ct)
    {
        return _loadTest().StartAsync(artifactKey, ct);
    }
}
