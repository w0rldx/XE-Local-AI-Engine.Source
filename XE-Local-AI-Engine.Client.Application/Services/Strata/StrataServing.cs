namespace XE_Local_AI_Engine.Client.Services.Strata;

using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.Strata.Serving;
using XE_Local_AI_Engine.Client.Services.Strata.Store;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.OpenAICompat;
using XE_Local_AI_Engine.Providers.OpenAICompat.Implementation;
using XE_Local_AI_Engine.Providers.Strata.Contracts;

internal sealed class StrataServing : IRuntimeServing
{
    private readonly StrataCoordinator _server;
    private readonly StrataModelFiles _files;
    private readonly IStrataRuntimeService _runtime;
    private readonly TimeProvider _clock;

    public StrataServing(StrataCoordinator server, StrataModelFiles files, IStrataRuntimeService runtime, TimeProvider clock)
    {
        _server = server;
        _files = files;
        _runtime = runtime;
        _clock = clock;
    }

    public string RuntimeId => RuntimeIds.Strata;

    public IChatClient OpenChatClient(string artifactKey, ModelResidencyIntent intent)
    {
        var recipe = StrataModelFiles.Recipe(artifactKey);
        return new ManagedSocketChatClient(_server, StrataModelFiles.RoutingId(recipe), recipe.WireId, async ct =>
        {
            if (await _files.RegistrationAsync(recipe, ct) is not { Proof: not null } record)
            {
                throw new ExternalProviderModelUnavailableException(StrataCoordinator.Unverified);
            }

            return new ExternalProviderModelDescriptor
            {
                WireId = recipe.WireId,
                DisplayName = recipe.Name,
                ContextLength = record.Context,
                SupportsTools = true,
                SupportsReasoning = true,
                ThinkingSwitch = true
            };
        });
    }

    public IEmbeddingGenerator<string, Embedding<float>>? OpenEmbeddingGenerator(string artifactKey, ModelResidencyIntent intent) =>
        null;

    public async Task<RuntimeModelBehaviour?> GetBehaviourAsync(string artifactKey, CancellationToken ct)
    {
        if (StrataRecipe.Find(artifactKey) is not { } recipe
            || await _files.RegistrationAsync(recipe, ct) is not { } record)
        {
            return null;
        }

        var offerable = await _files.VerifiedAsync(recipe, _runtime, ct);
        return new RuntimeModelBehaviour
        {
            MaxContextTokens = record.Context,
            Tools = true,
            Vision = false,
            Reasoning = true,
            NativeReasoning = false,
            ThinkingSwitch = true,
            ReasoningBudgetEnforceable = false,
            ServesEmbeddings = false,
            Offerable = offerable,
            NotOfferableReason = offerable ? null : StrataCoordinator.Unverified
        };
    }

    public async Task<IReadOnlyList<LocalModelDescriptor>> ListOfferableAsync(CancellationToken ct)
    {
        var offered = new List<LocalModelDescriptor>();
        foreach (var recipe in StrataRecipe.All)
        {
            if (!await _files.VerifiedAsync(recipe, _runtime, ct)
                || await _files.RegistrationAsync(recipe, ct) is not { Proof: not null } record
                || StrataModelFiles.Source(recipe, record.Source, await _files.SourcesAsync(ct)) is not { } source)
            {
                continue;
            }

            offered.Add(new LocalModelDescriptor
            {
                ModelName = StrataModelFiles.RoutingId(recipe),
                ProviderName = EngineRuntimeModelProvider.Name,
                RuntimeId = RuntimeId,
                ArtifactKey = recipe.ArtifactKey,
                DisplayName = recipe.Name,
                Origin = source.Origin,
                IsAvailable = true,
                SizeBytes = recipe.DerivedBytes,
                ModifiedAt = record.VerifiedAtUtc,
                MaxContextTokens = record.Context,
                IsToolCapable = true,
                IsReasoningCapable = true,
                ReasoningBudgetEnforceable = false,
                Capabilities = ["completion", "tools", "thinking"]
            });
        }

        return offered;
    }

    public async Task<ModelProviderHealth> CheckHealthAsync(CancellationToken ct)
    {
        var ready = await _runtime.GetEnvironmentAsync(ct) is not null;
        return new ModelProviderHealth
        {
            ProviderName = RuntimeId,
            IsHealthy = ready,
            ObservedAt = _clock.GetUtcNow(),
            Diagnostics = ready ? [] : ["Install a compatible Strata version in Node Settings."]
        };
    }

    public Task WarmAsync(string artifactKey, ModelResidencyIntent intent, CancellationToken ct) =>
        Task.CompletedTask;

    public async Task UnloadAsync(string artifactKey, CancellationToken ct)
    {
        var result = await _server.StopAsync(force: false, ct, artifactKey);
        if (result.Outcome != RuntimeActionOutcome.Completed)
        {
            throw new ModelOperationNotSupportedByProviderException(result.Message ?? StrataModelFiles.InUse);
        }
    }

    public async Task<bool> DeleteAsync(string artifactKey, CancellationToken ct)
    {
        if (StrataRecipe.Find(artifactKey) is not { } recipe)
        {
            return false;
        }

        await UnloadAsync(artifactKey, ct);
        try
        {
            return await _files.RemoveRegistrationAsync(recipe, ct);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new ModelOperationNotSupportedByProviderException(StrataModelFiles.Invalid, ex);
        }
    }

    public async Task<LocalModelRuntimeInfo?> GetRuntimeInfoAsync(string artifactKey, CancellationToken ct)
    {
        if (StrataRecipe.Find(artifactKey) is not { } recipe
            || _server.Status is not { Phase: "Ready", RoutingModelId: { } id } || id != StrataModelFiles.RoutingId(recipe)
            || await _files.RegistrationAsync(recipe, ct) is not { } record)
        {
            return null;
        }

        return new LocalModelRuntimeInfo
        {
            EffectiveContextTokens = record.Context
        };
    }

    public async ValueTask<IManagedExternalLease?> AcquireTurnLeaseAsync(string artifactKey, CancellationToken ct) =>
        await _server.AcquireAsync(StrataModelFiles.Recipe(artifactKey).WireId, ct);
}
