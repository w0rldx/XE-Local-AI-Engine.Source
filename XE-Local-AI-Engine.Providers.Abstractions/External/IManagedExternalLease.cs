namespace XE_Local_AI_Engine.Providers.Abstractions.External;

/// <summary>A hold on one ready generation of a managed server; disposing it gives the hold back, and a second disposal does nothing.</summary>
public interface IManagedExternalLease : IAsyncDisposable
{
    /// <summary>The server generation this lease holds; <see cref="IManagedExternalEndpoint.ConnectAsync" /> dials only this one.</summary>
    long Generation { get; }
}
