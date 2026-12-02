namespace XE_Local_AI_Engine.Client.Services.Vllm.Serving;

using XE_Local_AI_Engine.Providers.Abstractions.External;

/// <summary>A hold on one ready generation of the managed vLLM server; disposing it (once) gives the hold back.</summary>
/// <remarks>
///     While any lease is held the server is busy: GPU waits refuse at once and the idle timer is disarmed. It releases once, so
///     a turn that hands its lease back early and again at its end is safe.
/// </remarks>
public sealed class VllmServerLease : IManagedExternalLease
{
    private Func<ValueTask>? _release;

    internal VllmServerLease(long generation, string? launchKey, Func<ValueTask> release)
    {
        Generation = generation;
        LaunchKey = launchKey;
        _release = release;
    }

    /// <summary>The server generation this lease holds; <see cref="VllmServerCoordinator.ConnectAsync" /> dials only this one.</summary>
    public long Generation { get; }

    /// <summary>The verification key of the launch this generation runs, or <see langword="null" /> when it had none: what a load test of it records.</summary>
    public string? LaunchKey { get; }

    public ValueTask DisposeAsync() =>
        Interlocked.Exchange(ref _release, null)?.Invoke() ?? ValueTask.CompletedTask;
}
