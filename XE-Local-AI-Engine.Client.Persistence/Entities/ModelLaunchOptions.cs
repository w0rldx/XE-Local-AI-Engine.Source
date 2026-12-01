namespace XE_Local_AI_Engine.Client.Persistence.Entities;

/// <summary>
///     The typed per-model llama.cpp launch options an operator set, keyed by the GGUF artifact key (<c>NOCASE</c>).
///     A <see langword="null" /> value means automatic.
/// </summary>
/// <remarks>Ranges are the runtime's to check, on write and again on every read; the row stores what was written.</remarks>
internal sealed record class ModelLaunchOptions
{
    /// <summary>Artifact key (primary key, <c>NOCASE</c> collation).</summary>
    public string ModelName { get; set; } = string.Empty;

    /// <summary>Generation threads (<c>-t</c>).</summary>
    public int? Threads { get; set; }

    /// <summary>Prompt-batch threads (<c>-tb</c>).</summary>
    public int? ThreadsBatch { get; set; }

    /// <summary>Unix ms of the last row write.</summary>
    public long UpdatedAtUtc { get; set; }
}
