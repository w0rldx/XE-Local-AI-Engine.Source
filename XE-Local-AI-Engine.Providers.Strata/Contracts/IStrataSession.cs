namespace XE_Local_AI_Engine.Providers.Strata.Contracts;

/// <summary>One isolated preparation or server generation. The owner serializes lifecycle calls and holds all resources until StopAsync verifies exit.</summary>
public interface IStrataSession : IAsyncDisposable
{
    bool IsRunning { get; }
    Task Exited { get; }
    Task GuardAsync(CancellationToken ct);
    Task PrepareAsync(Action<string> progress, CancellationToken ct);
    Task StartAsync(int context, CancellationToken ct);
    ValueTask<Stream> ConnectAsync(CancellationToken ct);
    Task<bool> StopAsync();
}

public interface IStrataSessionFactory
{
    bool RequiresRecovery { get; }
    void RecoverAfterReaping();
    IStrataSession Create(StrataRuntimeLease runtime, StrataRecipe recipe, string source, string output);
}
