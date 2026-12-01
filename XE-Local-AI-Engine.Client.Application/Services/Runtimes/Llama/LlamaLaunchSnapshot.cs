namespace XE_Local_AI_Engine.Client.Services.Runtimes.Llama;

using XE_Local_AI_Engine.Client.Services.Inference;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>
///     Every input of one llama verification launch, each read exactly once by <see cref="LlamaCppLoadTest.CaptureAsync" />:
///     the key, the probe spawn and the readiness check all derive from the same values.
/// </summary>
public sealed class LlamaLaunchSnapshot
{
    public required string ArtifactKey { get; init; }

    public required ModelRole Role { get; init; }

    /// <summary>The variant the binary manager serves for the selected one.</summary>
    public required GpuVariant Variant { get; init; }

    /// <summary>That variant's <c>llama-server</c> executable, which the launch stamp identifies on every badge read.</summary>
    public required string ExecutablePath { get; init; }

    /// <summary>The SHA-256 of that variant's <c>llama-server</c> executable.</summary>
    public required string ExecutableSha256 { get; init; }

    /// <summary>The chat role's vision projector (<c>--mmproj</c>); null for another role or a model without one.</summary>
    public string? ProjectorFilePath { get; init; }

    /// <summary>The serving profile resolver's one verification result (no pressure bypass, no stale demotion), with the per-model thread pair it read and validated with.</summary>
    public required ResolvedLaunchArguments Resolved { get; init; }

    /// <summary>The KV-cache type a GPU explore launch uses after the backend's fallback verdict; null on CPU and on a replay.</summary>
    public required string? ExploreKvCacheType { get; init; }

    /// <summary>The launch-policy fingerprint, captured with the thread pair <see cref="Resolved" /> carries.</summary>
    public required LaunchPolicyFingerprint Fingerprint { get; init; }

    /// <summary>The verification key of this launch.</summary>
    public string Key => LlamaVerificationKey.Compute(this);
}
