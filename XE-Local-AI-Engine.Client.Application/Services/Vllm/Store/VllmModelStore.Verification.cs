namespace XE_Local_AI_Engine.Client.Services.Vllm.Store;

using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

// Verification keys: the key a launch would be verified under, the stored passed key the coordinator grants against, and the start request.
public sealed partial class VllmModelStore
{
    /// <summary>
    ///     The verification key for <paramref name="modelId" /> as it would be checked now, after a fresh GPU probe;
    ///     <see langword="null" /> unless the model is downloaded and the runtime is ready with this build's lockfile.
    /// </summary>
    public async Task<string?> CurrentVerificationKeyAsync(string modelId, CancellationToken ct)
    {
        if (FindEntry(modelId) is not { } entry || RecordOf(entry.Id) is not { } record)
        {
            return null;
        }

        _ = await RefreshGpuAsync(ct);
        return CurrentKeyOrNull(entry, record);
    }

    internal string? CurrentLaunchKeyOrNull(string modelId) =>
        FindEntry(modelId) is { } entry && RecordOf(modelId) is { } record ? CurrentKeyOrNull(entry, record) : null;

    /// <summary>The key of the model's stored passed verification, or <see langword="null" />; in memory only, so it may be read under the coordinator's lock.</summary>
    public string? VerifiedLaunchKeyOrNull(string modelId) =>
        RecordOf(modelId)?.Verification?.Key;

    /// <summary>The serving declarations (sampling, thinking switch, proven budget) of the model's stored verification, or <see langword="null" />.</summary>
    /// <remarks>Read per send under a lease, which already proved the verification matches the leased launch.</remarks>
    public ExternalProviderModelDescriptor? ServingDescriptorOrNull(string modelId) =>
        FindEntry(modelId) is { } entry && MatchingVerification(entry) is { } verification ? ToDescriptor(entry, verification) : null;

    /// <summary>
    ///     The start request for <paramref name="modelId" /> on the bound GPU, after a fresh GPU probe and the start check
    ///     (<see cref="ResolveServingDirectory" />), with the verification key of exactly that launch. The caller holds the model lock.
    /// </summary>
    /// <exception cref="InvalidOperationException">The model is not downloaded, its files changed, or no supported GPU is bound; the message is user-safe.</exception>
    /// <exception cref="VllmServerStartException">The GPU query failed or the model's files are missing: <see cref="VllmServerStartFailure.Busy" />, retried like a busy GPU.</exception>
    public async Task<VllmStartLaunch> CreateStartRequestAsync(string modelId, long generation, CancellationToken ct)
    {
        var entry = FindEntry(modelId) ?? throw new InvalidOperationException("Not a vLLM catalog model.");
        var report = await RefreshGpuAsync(ct);

        // Retried like a busy GPU: absent files may be an offline volume, so a verify keeps its earlier pass.
        if (MissingReasonOrNull(entry.Id) is { } missing)
        {
            throw new VllmServerStartException(missing)
            {
                Failure = VllmServerStartFailure.Busy
            };
        }

        if (InvalidReasonOrNull(entry.Id) is { } invalid)
        {
            throw new InvalidOperationException(invalid);
        }

        if (VllmLaunchIdentity.UnsupportedReason(entry, report) is { } unsupported)
        {
            // A failed query proves nothing: retried like a busy GPU, so a verify keeps an earlier pass.
            throw report.GpuQueryFailed
                ? new VllmServerStartException(unsupported)
                {
                    Failure = VllmServerStartFailure.Busy
                }
                : new InvalidOperationException(unsupported);
        }

        return new VllmStartLaunch
        {
            Request = VllmLaunchIdentity.StartRequest(entry, ResolveServingDirectory(modelId), report.Gpu!, generation),
            LaunchKey = RecordOf(entry.Id) is { } record ? CurrentKeyOrNull(entry, record, report.Gpu) : null
        };
    }

    /// <param name="probed">The GPU a start request was built for; the cached one otherwise.</param>
    private string? CurrentKeyOrNull(VllmCatalogEntry entry, VllmModelRecord record, VllmGpu? probed = null)
    {
        VllmGpu? gpu;
        bool usable;
        lock (_state)
        {
            gpu = probed ?? _gpu;
            usable = _loaded && _recordsError is null && !_missing.Contains(entry.Id) && !_invalid.ContainsKey(entry.Id);
        }

        if (!usable || gpu is null || record.State != VllmModelState.Downloaded || record.ArtifactDigest is null)
        {
            return null;
        }

        // The launch description refuses a share the GPU cannot give; such a model has no key and is not offered.
        if (!VllmLaunchIdentity.FitsGpu(entry, gpu))
        {
            return null;
        }

        var runtime = _runtime.GetStatus();
        if (!IsRuntimeReady(runtime) || ProfileRefusal(entry, runtime, gpu) is not null)
        {
            return null;
        }

        // The generation only names the socket, which the description replaces by a placeholder, as it does the model directory.
        var launch = _supervisor.DescribeLaunch(VllmLaunchIdentity.StartRequest(entry, _layout.ModelDirectory(entry), gpu, generation: 0));
        return VllmLaunchIdentity.ComputeVerificationKey(entry, launch, record.ArtifactDigest, VllmLaunchIdentity.ExecutionIdentity(runtime, gpu), gpu.Uuid);
    }

    private static string? ProfileRefusal(VllmCatalogEntry entry, VllmRuntimeStatus runtime, VllmGpu? gpu) =>
        runtime.BlockedReason ?? runtime.Target?.Blocked(gpu) ?? VllmSupportSnapshot.For(runtime).Refusal(entry);
}
