namespace XE_Local_AI_Engine.Client.Services.Auth;

/// <summary>
///     Represents node auth rate limits.
/// </summary>
public static class NodeAuthRateLimits
{
    public const string SwarmUploads = "SwarmUploadRateLimit";

    public const string AuthPolicy = "AuthRateLimit";

    /// <summary>Bounds <c>auth/refresh</c>, apart from <see cref="AuthPolicy" />.</summary>
    /// <remarks>
    ///     Every full SPA load and every tab spends one refresh, so on the password endpoints' 10/min a handful of reloads
    ///     locked the operator out behind a 429. A refresh presents a high-entropy, rotated cookie, not a guessable password,
    ///     so the password-guessing cap does not apply; this one only bounds a runaway client.
    /// </remarks>
    public const string RefreshPolicy = "RefreshRateLimit";

    /// <summary>Guards the inbound MCP endpoint against offline-speed guessing of the bearer key.</summary>
    /// <remarks>
    ///     Separate from <see cref="AuthPolicy" /> and deliberately far more permissive: an authenticated MCP client
    ///     makes many legitimate calls per minute (tools/list on connect, then a call per delegated task), so the auth
    ///     endpoints' 10/min would break normal use. The cap exists to bound BRUTE FORCE, not to shape traffic.
    /// </remarks>
    public const string McpPolicy = "McpRateLimit";

    /// <summary>Bounds a runaway or misbehaving client on the inbound model-proxy endpoints.</summary>
    /// <remarks>
    ///     Deliberately far more permissive than every other policy here, and NOT a key-guessing defense: the 256-bit key is uncrackable
    ///     regardless of the cap, and a single authenticated client doing RAG/document indexing legitimately issues thousands of embedding
    ///     calls per minute, so shaping that traffic would break normal use. Real per-model compute is already bounded by the loaded-model
    ///     cap and inference leases; this only stops one local process from hammering the node unbounded.
    /// </remarks>
    public const string LocalModelProxyPolicy = "LocalModelProxyRateLimit";

    /// <summary>
    ///     The COARSE PER-IP ABUSE CEILING on the external integration API, not a fairness control — do not "tighten"
    ///     it back down to <c>IntegrationOptions.RateLimitPerMinute</c>.
    /// </summary>
    /// <remarks>
    ///     It runs before authentication and partitions by remote IP, and the surface is loopback-only, so every key and every local process
    ///     share one bucket; sized at the per-principal budget it would be a denial of service against the node's own integrators. Fairness
    ///     lives in <c>IntegrationPrincipalRateLimiter</c>, consulted inside the handler where a principal exists.
    /// </remarks>
    public const string IntegrationApiPolicy = "IntegrationApiRateLimit";
}
