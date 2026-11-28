namespace XE_Local_AI_Engine.Client.Services.ExternalProviders.Implementation;

using XE_Local_AI_Engine.Providers.Abstractions.External;

/// <summary>
///     The ONE place a <see cref="StoredExternalProviderConfig" /> becomes registrations and connection keys.
/// </summary>
/// <remarks>
///     It is shared rather than duplicated because two callers must agree on the answer for exactly the same
///     configuration: the registry projects the cached read model the node routes from, and the reconciler — which
///     DELETES every <c>ext:</c> map row, allow-list entry and node default the configuration does not list — projects
///     the authoritative load it took itself. Reading the second answer back through the registry instead would let an
///     unreadable store surface as an empty registration list, and an empty list is a mandate to erase everything.
/// </remarks>
internal static class ExternalProviderConfigProjection
{
    /// <summary>The reserved slug of the engine-managed connection (ADR 0025); refused for a new stored connection.</summary>
    public const string ManagedConnectionId = "xe-vllm";

    /// <summary>
    ///     The engine-managed connection: node-local, no grants, no key, and a placeholder address that never resolves (RFC 6761),
    ///     so a send that bypasses the managed socket fails closed.
    /// </summary>
    private static readonly ExternalProviderConnectionDescriptor ManagedConnection = new()
    {
        Id = ManagedConnectionId,
        DisplayName = "vLLM (this node)",
#pragma warning disable S1075, S5332 // A placeholder that never resolves: the managed transport dials a node-private socket and sends no byte to this host.
        BaseUrl = new Uri("http://xe-vllm.invalid/v1/"),
#pragma warning restore S1075, S5332
        Locality = ExternalProviderLocality.Local,
        CloudGrants = ExternalProviderCloudGrants.None,
        EngineManaged = true
    };

    /// <summary>
    ///     Projects <paramref name="config" /> onto the ordered registrations and the per-connection keys, followed by the
    ///     <paramref name="managed" /> models on the engine-managed connection.
    /// </summary>
    /// <remarks>
    ///     A stored connection whose base URL no longer parses is DROPPED rather than allowed to fault every lookup:
    ///     one hand-edited connection must not take the operator's other connections offline with it. Its models then
    ///     resolve to null, which every consumer already treats as fail-closed. A stored connection that already uses the
    ///     reserved slug wins with its key: the managed models are then not projected (<see cref="Projection.ManagedSuppressed" />).
    /// </remarks>
    public static Projection Project(StoredExternalProviderConfig config, IReadOnlyList<ExternalProviderModelDescriptor> managed)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(managed);

        var registrations = new List<ExternalProviderModelRegistration>();
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var connection in config.Connections)
        {
            ExternalProviderConnectionDescriptor descriptor;
            try
            {
                descriptor = ExternalProviderStore.ToDescriptor(connection);
            }
            catch (Exception exception) when (exception is UriFormatException or ArgumentException)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(connection.ApiKey))
            {
                keys[descriptor.Id] = connection.ApiKey;
            }

            registrations.AddRange(connection.Models.Select(model =>
                new ExternalProviderModelRegistration
                {
                    Connection = descriptor,
                    Model = ExternalProviderStore.ToDescriptor(model)
                }));
        }

        var suppressed = HoldsReservedId(config);
        if (!suppressed)
        {
            registrations.AddRange(managed.Select(static model =>
                new ExternalProviderModelRegistration
                {
                    Connection = ManagedConnection,
                    Model = model
                }));
        }

        return new Projection
        {
            Registrations = registrations,
            KeysByConnectionId = keys,
            ManagedSuppressed = suppressed && managed.Count > 0
        };
    }

    /// <summary>Whether a stored connection uses the reserved slug, which then wins over the managed models.</summary>
    public static bool HoldsReservedId(StoredExternalProviderConfig config) =>
        config.Connections.Any(static connection =>
            string.Equals(ExternalModelId.CanonicalizeConnectionId(connection.Id), ManagedConnectionId, StringComparison.Ordinal));

    /// <summary>The projected registrations and API keys; a class, so no generated ToString can print a secret.</summary>
    public sealed class Projection
    {
        public required IReadOnlyList<ExternalProviderModelRegistration> Registrations { get; init; }

        public required IReadOnlyDictionary<string, string> KeysByConnectionId { get; init; }

        /// <summary>Managed models exist but are not projected, because a stored connection holds the reserved slug.</summary>
        public bool ManagedSuppressed { get; init; }
    }
}
