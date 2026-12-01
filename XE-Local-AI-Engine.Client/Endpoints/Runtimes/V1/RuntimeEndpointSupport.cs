namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1;

using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>What every runtimes route shares: the routing-id resolution with its stale refusal, and the refusal bodies.</summary>
/// <remarks>
///     A refused action is a 409 <c>application/problem+json</c> body whose <c>outcome</c> member names the
///     <see cref="RuntimeActionOutcome" />; a stale model id is the <c>ModelStaleReference</c> conflict envelope. Both fit the
///     declared <c>ConflictProblemDetails</c> schema, whose members are optional and which admits extension members.
/// </remarks>
internal static class RuntimeEndpointSupport
{
    /// <summary>What the shared stale text tells the operator to re-select the model for.</summary>
    internal const string StaleSurface = "the Models page";

    /// <summary>Resolves <paramref name="modelId" /> to its registered runtime and artifact key.</summary>
    /// <exception cref="StaleModelReferenceException">The id names no model of a registered runtime; the text names the installed id it most likely meant.</exception>
    internal static async Task<RuntimeModelTarget> ResolveModelAsync(InferenceRuntimeRegistry registry, string modelId, CancellationToken ct)
    {
        if (registry.TryFindForModel(modelId, out var runtime, out var artifactKey))
        {
            return new RuntimeModelTarget(runtime, artifactKey);
        }

        throw new StaleModelReferenceException(StaleSurface, modelId, await SuggestAsync(registry, modelId, ct));
    }

    /// <summary>
    ///     The runtime's setup status, <see langword="null" /> for a runtime without setup, or a <see cref="RuntimeSetupState.Failed" /> status
    ///     naming the unreadable status when the read throws: one runtime never fails a listing of all of them. Cancellation propagates.
    /// </summary>
    internal static async Task<RuntimeSetupStatus?> ReadSetupAsync(RuntimeHandle runtime, ILogger logger, CancellationToken ct)
    {
        if (!runtime.TryGet<IRuntimeSetup>(out var setup))
        {
            return null;
        }

        try
        {
            return await setup.GetStatusAsync(ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Runtime {RuntimeId} could not report its setup status.", runtime.RuntimeId);
            return new RuntimeSetupStatus
            {
                State = RuntimeSetupState.Failed,
                Reason = $"The {runtime.Descriptor.DisplayName} status could not be read. Try again.",
                DiskFootprint = string.Empty,
                Supported = true,
                CanInstall = false,
                Prerequisites = [],
                Install = new RuntimeInstallProgress
                {
                    Phase = string.Empty,
                    IsRunning = false,
                    LogLines = []
                },
                InstalledComponents = [],
                Mismatches = [],
                ProbeIndeterminate = true
            };
        }
    }

    /// <summary>
    ///     True for a launch-options facet's "no such model" answer: an <see cref="ArgumentException" /> naming its <c>artifactKey</c>
    ///     parameter. Any other argument error is a fault, never a 404.
    /// </summary>
    internal static bool IsUnknownModel(ArgumentException exception) =>
        string.Equals(exception.ParamName, "artifactKey", StringComparison.Ordinal);

    /// <summary>The 404 for <see cref="RuntimeActionOutcome.NotFound" />, the 409 for any other refusal, or <see langword="null" /> when the runtime accepted.</summary>
    internal static IResult? RefusedOrNull(RuntimeActionOutcome outcome, string? message) =>
        outcome switch
        {
            RuntimeActionOutcome.Completed or RuntimeActionOutcome.Started => null,
            RuntimeActionOutcome.NotFound => Results.NotFound(),
            _ => Results.Problem(statusCode: StatusCodes.Status409Conflict,
                detail: message ?? "The runtime refused the action.",
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["outcome"] = outcome.ToString()
                })
        };

    /// <summary>The 409 for a runtime that lacks what the route needs.</summary>
    internal static IResult Unsupported(RuntimeHandle runtime, string what) =>
        RefusedOrNull(RuntimeActionOutcome.Unsupported, $"The {runtime.Descriptor.DisplayName} runtime does not {what}.")!;

    /// <summary>The routing id of the listed model whose artifact key equals the stale value ignoring case (the retired vLLM slug's record on vLLM); text only, never applied.</summary>
    private static async Task<string?> SuggestAsync(InferenceRuntimeRegistry registry, string modelId, CancellationToken ct)
    {
        var key = modelId.Trim();
        string? runtimeId = null;
        if (StaleModelReference.IsRetiredSlug(key, out var recordId))
        {
            key = recordId;
            runtimeId = RuntimeIds.Vllm;
        }

        foreach (var runtime in registry.All)
        {
            if ((runtimeId is not null && !string.Equals(runtime.RuntimeId, runtimeId, StringComparison.Ordinal)) || !runtime.TryGet<IRuntimeArtifacts>(out var artifacts))
            {
                continue;
            }

            var match = (await artifacts.ListAsync(ct)).Models.FirstOrDefault(row => string.Equals(row.ArtifactKey, key, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return RuntimeModelId.Format(runtime.RuntimeId, match.ArtifactKey);
            }
        }

        return null;
    }

    /// <summary>A resolved routing id: the runtime that owns the model and the key it knows the model by.</summary>
    internal sealed class RuntimeModelTarget
    {
        public RuntimeModelTarget(RuntimeHandle runtime, string artifactKey)
        {
            Runtime = runtime;
            ArtifactKey = artifactKey;
        }

        public RuntimeHandle Runtime { get; }

        public string ArtifactKey { get; }
    }
}
