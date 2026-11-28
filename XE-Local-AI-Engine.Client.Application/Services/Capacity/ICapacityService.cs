namespace XE_Local_AI_Engine.Client.Services.Capacity;

using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>
///     The single admission gate before any local sub-agent model loads: provider class (cloud or llama.cpp), the running-models
///     snapshot, the footprint estimate, the byte budget and the process cap fold into one <see cref="CapacityDecision" /> per model+role.
/// </summary>
/// <remarks>
///     A cloud model bypasses the byte and process probe entirely (no local cost); a local model already running for the same
///     <c>(model, role)</c> queues on that process rather than loading a second one. Otherwise it is admitted only when it fits the free
///     byte budget (VRAM, or RAM) AND leaves process-count headroom, and an admitted local model reserves its footprint in the
///     pending-footprint ledger and publishes its exact llama.cpp launch identity — both released by the caller on child exit via
///     <see cref="CapacityDecision.Reservation" />. An unknown footprint or budget with no RAM fallback rejects: conservative on uncertainty.
/// </remarks>
public interface ICapacityService
{
    /// <summary>
    ///     Decides whether a sub-agent bound to <paramref name="modelName" /> in <paramref name="role" /> may be
    ///     spawned. The local read-decide-reserve runs under the process-wide ledger gate so concurrent different-model
    ///     spawns cannot both pass on the same snapshot. Flows <paramref name="ct" /> to every probe.
    /// </summary>
    Task<CapacityDecision> DecideAsync(string modelName, ModelRole role, CancellationToken ct);

    /// <summary>
    ///     Decides capacity for a caller that must launch with a specific context window. Existing callers use the
    ///     model/role overload and retain the current automatic-context behavior.
    /// </summary>
    Task<CapacityDecision> DecideAsync(CapacityRequest request, CancellationToken ct) =>
        DecideAsync(request.ModelName, request.Role, ct);

    /// <summary>
    ///     Reserves a runtime's fixed <paramref name="footprint" /> (the managed vLLM server's, ADR 0005 amendment 2026-11-28) when it
    ///     fits the bound NVIDIA GPU's live free memory and the free RAM, less every pending reservation; refuses otherwise.
    /// </summary>
    /// <remarks>
    ///     The read and the reservation are one step under the pending-footprint ledger's decision gate, against the RAW hardware
    ///     profile force-refreshed there: the effective profile would erase the GPU after a llama CPU fallback. An indeterminate
    ///     probe, a non-NVIDIA GPU or an unknown free figure refuses. Nothing is evicted and nothing waits under the gate. An
    ///     implementation that cannot measure the GPU refuses.
    /// </remarks>
    Task<FixedFootprintReservation> TryReserveFixedFootprintAsync(ResourceFootprint footprint, CancellationToken ct) =>
        Task.FromResult(FixedFootprintReservation.Refused("The free GPU memory cannot be measured on this node."));
}

/// <summary>Context-aware capacity request used by frozen benchmark execution.</summary>
public sealed record CapacityRequest
{
    public required string ModelName { get; init; }

    public required ModelRole Role { get; init; }

    public int? RequiredContextTokens { get; init; }

    /// <summary>Whether an llama.cpp Allow also publishes a launch admission the next spawn is expected to CONSUME.</summary>
    /// <remarks>
    ///     A caller that launches its own process from frozen arguments (a benchmark replay) must say <see langword="false" />: the admission
    ///     it never consumes is exactly what the supervisor refuses to launch against. The ledger reservation is unaffected either way, so
    ///     the bytes are still booked.
    /// </remarks>
    public bool PublishLaunchAdmission { get; init; } = true;

    /// <summary>
    ///     The llama.cpp KV-cache element type (<c>q8_0</c>/<c>q4_0</c>) the caller will ACTUALLY launch with, so the ledger reservation
    ///     sizes its KV term against that instead of the conservative fp16 default.
    /// </summary>
    /// <remarks>
    ///     <see langword="null" /> — every caller but a benchmark run — keeps the fp16 sizing, and so does an f16 or unrecognized value. It
    ///     can only ever reserve LESS: the context window is still chosen against the fp16 estimate, and only the returned allocation's
    ///     bytes are re-sized.
    /// </remarks>
    public string? KvCacheType { get; init; }

    /// <summary>Whether a local byte-budget miss is still admitted: the bytes are booked and the verdict is Allow.</summary>
    /// <remarks>
    ///     Set only for the knowledge embedder, which ingestion depends on and which launched unbooked before it was gated. An unknown
    ///     footprint then allows with no reservation, and a launch admission the registry refuses is dropped, so the launch goes unbound.
    /// </remarks>
    public bool NeverRejectOnBudget { get; init; }

    /// <summary>Whether a chat model that does not fit at its tier may be admitted at a smaller context window.</summary>
    /// <remarks>
    ///     <see langword="true" /> keeps every existing caller's behavior. The supervisor's own chat admission asks first with
    ///     <see langword="false" />, so unloading an idle model is tried before the window shrinks.
    /// </remarks>
    public bool AllowAdmissionDownTier { get; init; } = true;

    /// <summary>Whether the process-count check is left to the supervisor, which enforces its loaded cap at spawn with its own eviction.</summary>
    /// <remarks>
    ///     Set by the supervisor's own chat admission, which runs below every caller exactly like a pooled role: refusing on the count here
    ///     would pre-empt the cap eviction that lets an idle embedder or reranker yield to a chat load.
    /// </remarks>
    public bool SupervisorEnforcesProcessCap { get; init; }
}
