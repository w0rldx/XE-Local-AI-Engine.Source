namespace XE_Local_AI_Engine.Client.Services.Eval.Implementation;

using System.Globalization;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>
///     Default <see cref="IEvalModelIdentityResolver" />, resolving a model's weight identity from the GGUF registry.
/// </summary>
/// <remarks>
///     A GGUF resolves from the on-disk registry: the verified content hash when the LFS OID is exposed, else
///     revision, size and download-time, all of which move on a same-name re-download. Anything else yields
///     <see cref="EvalModelIdentity.Unverified" />, an explicit sentinel logged as a Warning. The identity for the SAME
///     weights is stable across reads, since the source is persisted rather than "now", and a lookup failure never throws.
/// </remarks>
internal sealed class EvalModelIdentityResolver : IEvalModelIdentityResolver
{
    private readonly IGgufModelRegistry _ggufRegistry;
    private readonly ILogger<EvalModelIdentityResolver> _logger;

    public EvalModelIdentityResolver(IGgufModelRegistry ggufRegistry,
        ILogger<EvalModelIdentityResolver> logger)
    {
        ArgumentNullException.ThrowIfNull(ggufRegistry);
        ArgumentNullException.ThrowIfNull(logger);
        _ggufRegistry = ggufRegistry;
        _logger = logger;
    }

    public async Task<EvalModelIdentity> ResolveAsync(string modelName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modelName) || ExternalModelId.HasExternalScheme(modelName))
        {
            return EvalModelIdentity.Unverified;
        }

        // The registry indexes bare artifact keys. Keep the full routing ID in the evaluation fingerprint.
        var key = modelName;
        if (RuntimeModelId.HasRuntimeScheme(modelName)
            && (!RuntimeModelId.TryParse(modelName, out var runtimeId, out key) || !string.Equals(runtimeId, RuntimeIds.LlamaCpp, StringComparison.Ordinal)))
        {
            return EvalModelIdentity.Unverified;
        }

        try
        {
            var entry = await _ggufRegistry.FindAsync(key, cancellationToken);
            if (entry is not null)
            {
                var token = !string.IsNullOrEmpty(entry.Sha256)
                    ? $"gguf-sha256:{entry.Sha256}"
                    : string.Create(CultureInfo.InvariantCulture,
                        $"gguf-rev:{entry.SourceRevision}:size:{entry.SizeBytes}:dl:{entry.DownloadedAtUtc.ToUnixTimeMilliseconds()}");
                return new EvalModelIdentity
                {
                    Token = token,
                    IsVerified = true
                };
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "GGUF registry weight-identity lookup failed for eval model {ModelName}.", modelName);
        }

        _logger.LogWarning("Weight identity unavailable for eval model {ModelName}. Two unverified evaluations cannot distinguish same-name weight changes.", modelName);
        return EvalModelIdentity.Unverified;
    }
}
