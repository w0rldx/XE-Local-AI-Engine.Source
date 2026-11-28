namespace XE_Local_AI_Engine.Providers.Abstractions.External;

/// <summary>
///     The engine-managed server behind an <see cref="ExternalProviderConnectionDescriptor.EngineManaged" /> connection (ADR 0025):
///     a lease keeps one ready generation of it up, and the transport dials only that generation's socket.
/// </summary>
/// <remarks>Registered only on a node that runs a managed runtime; a managed connection without it fails closed.</remarks>
public interface IManagedExternalEndpoint
{
    /// <summary>A lease on a ready server for <paramref name="wireId" />, starting or switching it when it may; returns once it answers.</summary>
    /// <exception cref="ManagedModelBusyException">The server starts or serves another model for a lease holder.</exception>
    /// <exception cref="InvalidOperationException">The server could not be started; the message is user-safe.</exception>
    ValueTask<IManagedExternalLease> AcquireAsync(string wireId, CancellationToken ct);

    /// <summary>A stream to <paramref name="generation" />'s socket; refused unless that generation is the ready one.</summary>
    /// <exception cref="InvalidOperationException">The generation stopped or was replaced; nothing was sent.</exception>
    ValueTask<Stream> ConnectAsync(long generation, CancellationToken ct);
}
