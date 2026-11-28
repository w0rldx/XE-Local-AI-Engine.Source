namespace XE_Local_AI_Engine.Client.Services.ExternalProviders;

using System.Text;
using XE_Local_AI_Engine.Providers.Abstractions.External;

/// <summary>
///     The whole persisted external-provider configuration: the schema version the payload was written at, an opaque
///     revision for compare-and-swap saves, and the operator's connections.
/// </summary>
/// <remarks>
///     Versioned from the first release rather than retrofitted, because this file holds API keys: a shape change that
///     cannot be recognized has to be distinguishable from a decryption failure, and only the former is safe to lift
///     rather than discard.
/// </remarks>
public sealed record StoredExternalProviderConfig
{
    /// <summary>The schema this payload was written at. Bumped only for a shape change the reader must branch on.</summary>
    public int SchemaVersion { get; init; } = ExternalProviderStoreSchema.CurrentVersion;

    /// <summary>
    ///     Opaque revision of the whole file, regenerated on every successful write.
    /// </summary>
    /// <remarks>
    ///     A caller that read the config, built an edit from it and saves with a stale revision is rejected rather than
    ///     silently overwriting the concurrent edit — the same compare-and-swap discipline the provider map uses for
    ///     its rows.
    /// </remarks>
    public string Revision { get; init; } = string.Empty;

    /// <summary>The configured connections, in the order the operator's edits produced.</summary>
    public IReadOnlyList<StoredExternalProviderConnection> Connections { get; init; } = [];
}

/// <summary>
///     One persisted connection. This is the ONLY type in the feature that carries the API key; everything downstream
///     consumes the key-free <see cref="ExternalProviderConnectionDescriptor" /> and fetches the key by itself when it
///     genuinely needs to authenticate.
/// </summary>
public sealed record StoredExternalProviderConnection
{
    /// <summary>The immutable canonical connection slug (<see cref="ExternalModelId.ConnectionIdPattern" />).</summary>
    public required string Id { get; init; }

    /// <summary>The operator's label for the connection.</summary>
    public required string DisplayName { get; init; }

    /// <summary>
    ///     The base address, ALREADY normalized by <c>OpenAICompatibleBaseAddress</c> at save time.
    /// </summary>
    /// <remarks>
    ///     Stored as a string because a <see cref="Uri" /> round-trips through JSON less predictably than the canonical
    ///     spelling the normalizer produced; readers parse it back without re-normalizing.
    /// </remarks>
    public required string BaseUrl { get; init; }

    /// <summary>The decrypted API key, or <see langword="null" /> for a keyless connection. Never leaves this type.</summary>
    public string? ApiKey { get; init; }

    /// <summary>The operator-declared trust locality driving every downstream gate.</summary>
    public required ExternalProviderLocality Locality { get; init; }

    /// <summary>
    ///     The operator's cloud-permission grants. Absent in a file written before them, so <see langword="null" /> reads
    ///     <see cref="ExternalProviderCloudGrants.None" />; the save stores None for a Local connection.
    /// </summary>
    public ExternalProviderCloudGrants? CloudGrants { get; init; }

    /// <summary>Per-connection network timeout in seconds, or <see langword="null" /> for the transport default.</summary>
    public int? TimeoutSeconds { get; init; }

    /// <summary>
    ///     The operator's explicit opt-in to a plain-http, non-loopback address (<see cref="ExternalProviderTransportPolicy" />).
    ///     Absent in a file written before the rule, so it reads <see langword="false" />.
    /// </summary>
    public bool AllowInsecureHttp { get; init; }

    /// <summary>The models the operator registered on this connection.</summary>
    public IReadOnlyList<StoredExternalProviderModel> Models { get; init; } = [];

    // The sealed-record PrintMembers signature is private; it redacts the key from ToString.
    private bool PrintMembers(StringBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Append("Id = ").Append(Id);
        builder.Append(", DisplayName = ").Append(DisplayName);
        builder.Append(", BaseUrl = ").Append(BaseUrl);
        builder.Append(", ApiKey = ").Append(ApiKey is null ? "null" : "[REDACTED]");
        builder.Append(", Locality = ").Append(Locality);
        builder.Append(", CloudGrants = ").Append(CloudGrants);
        builder.Append(", TimeoutSeconds = ").Append(TimeoutSeconds);
        builder.Append(", AllowInsecureHttp = ").Append(AllowInsecureHttp);
        builder.Append(", Models = ").Append(Models.Count);
        return true;
    }
}

/// <summary>
///     One persisted model registration.
/// </summary>
/// <remarks>
///     Deliberately FLAT rather than grouping the capability and reasoning flags into nested objects: it maps
///     one-to-one onto <see cref="ExternalProviderModelDescriptor" />, so the store's projection onto the registry read
///     model is a field copy with nowhere for a group to be half-populated.
/// </remarks>
public sealed record StoredExternalProviderModel
{
    /// <summary>The backing model id sent on the wire verbatim.</summary>
    public required string WireId { get; init; }

    public string? DisplayName { get; init; }

    /// <summary>The declared context window in tokens, or <see langword="null" /> when the operator declared none.</summary>
    public int? ContextLength { get; init; }

    /// <summary>
    ///     Whether the model may be offered tools: <see langword="true" /> supported, <see langword="false" /> unsupported,
    ///     <see langword="null" /> unknown. The same tri-state holds for the three flags below.
    /// </summary>
    /// <remarks>
    ///     Collapsed to a plain <see langword="bool" /> (<c>== true</c>) at the registry projection, so Unknown fails closed
    ///     exactly like Unsupported everywhere past the store. A schema-1 file never told the two apart, so its
    ///     <see langword="false" /> reads back as <see langword="null" />.
    /// </remarks>
    public bool? SupportsTools { get; init; }

    /// <summary>Whether the model accepts image input.</summary>
    public bool? SupportsVision { get; init; }

    /// <summary>Whether the model produces a reasoning channel.</summary>
    public bool? SupportsReasoning { get; init; }

    /// <summary>Whether the endpoint honors a top-level <c>reasoning_effort</c> body field.</summary>
    public bool? SupportsReasoningEffort { get; init; }

    /// <summary>The effort applied when the turn selects none, in the canonical lowercase vocabulary.</summary>
    public string? DefaultReasoningEffort { get; init; }

    /// <summary>The API surface the model is sent on. Absent in a file written before it, so it reads Chat Completions.</summary>
    public ExternalProviderApiSurface ApiSurface { get; init; }

    /// <summary>Whether the chat template reads <c>chat_template_kwargs.enable_thinking</c>; tri-state, absent in an older file.</summary>
    public bool? ThinkingSwitch { get; init; }

    /// <summary>Whether the server enforces a <c>thinking_token_budget</c> body field; tri-state, absent in an older file.</summary>
    public bool? ThinkingBudget { get; init; }

    /// <summary>Declared default sampling, or <see langword="null" /> for none.</summary>
    public ExternalProviderSamplingDefaults? Sampling { get; init; }
}

/// <summary>Schema constants for the encrypted external-provider store.</summary>
public static class ExternalProviderStoreSchema
{
    /// <summary>
    ///     The schema version this build writes. Version 2 made the model capability flags tri-state (a version-1 file is
    ///     lifted on read); version 3 added per-connection custom headers, since removed.
    /// </summary>
    /// <remarks>
    ///     A stored <c>headers</c> member is ignored on read and dropped by the next save, so the removal needs no bump.
    ///     Cloud grants added no version: an older build ignores them, which only withholds more. The API surface added
    ///     no version: an older build ignores it and sends Chat Completions, which fails loudly for a Responses-only model
    ///     and never widens what is sent. The thinking and sampling declarations added no version: an older build ignores
    ///     them and sends the request it always sent.
    /// </remarks>
    public const int CurrentVersion = 3;

    /// <summary>Upper bound on configured connections — a guard against a hand-edited or corrupted payload, not a product limit.</summary>
    public const int MaxConnections = 32;

    /// <summary>Upper bound on registered models per connection.</summary>
    public const int MaxModelsPerConnection = 128;

    /// <summary>Upper bound on a connection's display name.</summary>
    public const int MaxDisplayNameLength = 100;

    /// <summary>Lower bound on a per-connection timeout, in seconds.</summary>
    public const int MinTimeoutSeconds = 5;

    /// <summary>
    ///     Upper bound on a per-connection timeout, in seconds.
    /// </summary>
    /// <remarks>
    ///     Generous by design: a self-hosted runtime paying a cold model load legitimately takes minutes before its
    ///     first token, so this is an outer floor against a wedged socket, never a generation deadline.
    /// </remarks>
    public const int MaxTimeoutSeconds = 3600;
}
