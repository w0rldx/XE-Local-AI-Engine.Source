namespace XE_Local_AI_Engine.Client.Services.Vllm.Serving;

using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>
///     What a start of one model proved before it may drain another model or begin: its launch, that launch's key, and the use lock
///     and model lock it holds until the start begins. Disposing it gives back what the start did not take.
/// </summary>
internal sealed class VllmPreparedStart : IDisposable
{
    private const long Mib = 1024 * 1024;
    private const long Gib = 1024 * Mib;

    /// <summary>The CUDA context a vLLM process allocates beyond its <c>--gpu-memory-utilization</c> share.</summary>
    private const long CudaContextBytes = Gib;

    private IDisposable? _modelLock;
    private IDisposable? _useLock;

    private VllmPreparedStart(VllmStartLaunch launch, ResourceFootprint footprint, IDisposable useLock, IDisposable modelLock)
    {
        Launch = launch;
        Footprint = footprint;
        _useLock = useLock;
        _modelLock = modelLock;
    }

    public VllmStartLaunch Launch { get; }

    public ResourceFootprint Footprint { get; }

    /// <summary>
    ///     Every refusal a start of <paramref name="modelId" /> can make for a reason of its own: the runtime use lock and readiness, the
    ///     catalog entry, the model lock, the fresh-GPU start request with its key, and its footprint. The result holds both locks.
    /// </summary>
    /// <exception cref="VllmServerStartException">Refused or busy; the message is user-safe and nothing was started.</exception>
    public static async Task<VllmPreparedStart> PrepareAsync(IVllmRuntimeService runtime,
        VllmModelStore models,
        string modelId,
        long generation,
        CancellationToken ct)
    {
        var useLock = runtime.AcquireUseLockOrNull();
        if (useLock is null)
        {
            throw runtime.GetStatus().BlockedReason is { } reason
                ? VllmServerCoordinator.Refusal(reason)
                : VllmServerCoordinator.Busy("The vLLM runtime is being installed, updated or removed. Try again when it finishes.");
        }

        IDisposable? modelLock = null;
        try
        {
            var status = runtime.GetStatus();
            if (!VllmModelStore.IsRuntimeReady(status))
            {
                throw VllmServerCoordinator.Refusal(status.BlockedReason ?? "The vLLM runtime is not installed, or this build needs an update of it. Install it in Node Settings.");
            }

            var entry = models.FindEntry(modelId) ?? throw VllmServerCoordinator.Refusal("Not a vLLM catalog model.");
            modelLock = await AcquireModelLockAsync(models, modelId, ct);
            VllmStartLaunch launch;
            try
            {
                launch = await models.CreateStartRequestAsync(modelId, generation, ct);
            }
            catch (InvalidOperationException exception)
            {
                throw new VllmServerStartException(exception.Message, exception)
                {
                    Failure = VllmServerStartFailure.Refused
                };
            }

            var prepared = new VllmPreparedStart(launch, Reservation(launch.Request, entry), useLock, modelLock);
            useLock = null;
            modelLock = null;
            return prepared;
        }
        finally
        {
            modelLock?.Dispose();
            useLock?.Dispose();
        }
    }

    /// <summary>Hands the runtime use lock to the start, which releases it at a verified stop.</summary>
    public IDisposable? TakeUseLock() =>
        Interlocked.Exchange(ref _useLock, null);

    public void Dispose()
    {
        Interlocked.Exchange(ref _modelLock, null)?.Dispose();
        Interlocked.Exchange(ref _useLock, null)?.Dispose();
    }

    /// <summary>The model lock the start check and the start's hand-over run under, so no delete, download, edit or verify record interleaves.</summary>
    private static async Task<IDisposable> AcquireModelLockAsync(VllmModelStore models, string modelId, CancellationToken ct)
    {
        // A missing root is an offline models volume, not a busy model: the start is refused with that reason and nothing is created.
        if (await models.AcquireModelLockOrNullAsync(modelId, TimeSpan.Zero, ct) is { } modelLock)
        {
            return modelLock;
        }

        if (Directory.Exists(models.Root))
        {
            throw VllmServerCoordinator.Busy("A download, verification or delete of this model is running. Try again when it finishes.");
        }

        // The store's own rescan never runs on this path: without it the registry keeps offering the model until a poll or record write.
        _ = await models.RescanMissingAsync(ct);
        throw VllmServerCoordinator.Busy(VllmModelStore.ModelsOffline);
    }

    /// <summary>The reservation: the share vLLM is told to take, as the builder rounds it, plus the CUDA context; and the host RAM need.</summary>
    private static ResourceFootprint Reservation(VllmServerStartRequest request, VllmCatalogEntry entry)
    {
        var utilization = VllmGpuMemoryUtilization.ComputeOrNull(request.GpuMemoryGiB, request.GpuMemoryTotalMiB)
                          ?? throw VllmServerCoordinator.Refusal($"{entry.DisplayName} needs more than {VllmGpuMemoryUtilization.Maximum:P0} of this GPU's memory, so it cannot be served here.");
        return new ResourceFootprint((long)Math.Ceiling(utilization * request.GpuMemoryTotalMiB * Mib) + CudaContextBytes,
            (long)Math.Ceiling(entry.HostRamGiB * Gib));
    }
}
