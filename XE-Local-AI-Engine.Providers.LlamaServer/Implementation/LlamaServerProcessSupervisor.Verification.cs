namespace XE_Local_AI_Engine.Providers.LlamaServer.Implementation;

using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>Verification half of <see cref="LlamaServerProcessSupervisor" />: the llama load test's spawn through the serving inputs.</summary>
public sealed partial class LlamaServerProcessSupervisor
{
    /// <summary>The refusal of a verification spawn whose binary manager served another variant than the key was computed for.</summary>
    internal const string VerificationVariantChangedMessage = "The llama.cpp runtime variant changed while verification started. Verify again.";

    /// <inheritdoc />
    /// <remarks>
    ///     Same exclusive gate, eviction, pin and tree-kill as profiling; only the inputs differ: the caller's resolved
    ///     arguments with <c>applyLaunchPolicy: true</c>, the inputs <c>SpawnOnceAsync</c> launches with.
    /// </remarks>
    public Task<T> RunExclusiveServingLaunchAsync<T>(string modelName,
        ModelRole role,
        GpuVariant variant,
        ResolvedLaunchArguments resolved,
        Func<LlamaServerProfilingContext, CancellationToken, Task<T>> body,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        return RunExclusiveProfilingCoreAsync(modelName,
            role,
            (served, _) => served == variant ? Task.FromResult(resolved) : throw NonRetryable(VerificationVariantChangedMessage),
            applyLaunchPolicy: true,
            enableMetrics: false,
            body,
            captureVramBeforeSpawn: null,
            benchmarkPolicy: null,
            ct);
    }
}
