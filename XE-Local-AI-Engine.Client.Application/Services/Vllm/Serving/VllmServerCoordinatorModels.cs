namespace XE_Local_AI_Engine.Client.Services.Vllm.Serving;

/// <summary>Where the node's one managed vLLM server stands (ADR 0025 §6).</summary>
public enum VllmServerPhase
{
    Stopped = 0,

    /// <summary>Taking its holds, waiting for the load ticket, or loading; a turn that asked for it is waiting.</summary>
    Starting = 1,

    /// <summary>Answering on its socket; idle when no lease is held.</summary>
    Ready = 2,

    /// <summary>Being stopped: idle timeout, an explicit GPU wait, a model switch, a delete or the operator.</summary>
    Draining = 3,

    /// <summary>Its process group was not confirmed gone: the GPU hold stays and new starts are refused until a Stop verifies it.</summary>
    StopUnverified = 4
}

/// <summary>A snapshot of the managed vLLM server for the status route and the card.</summary>
public sealed class VllmServerState
{
    public required VllmServerPhase Phase { get; init; }

    /// <summary>The catalog id the server starts or serves; null when stopped.</summary>
    public string? ModelId { get; init; }

    public long? Generation { get; init; }

    /// <summary>Turns (and load tests) holding the server.</summary>
    public int Leases { get; init; }

    /// <summary>When the current generation began starting, so the card can show the elapsed start.</summary>
    public DateTimeOffset? StartedAtUtc { get; init; }

    /// <summary>The last start failure or unexpected exit, user-safe.</summary>
    public string? LastFailure { get; init; }

    /// <summary>The sanitized output tail of that failure, when the process wrote one.</summary>
    public string? LastFailureTail { get; init; }
}
