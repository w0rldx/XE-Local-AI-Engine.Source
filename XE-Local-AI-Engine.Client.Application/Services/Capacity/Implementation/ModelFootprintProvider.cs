namespace XE_Local_AI_Engine.Client.Services.Capacity.Implementation;

using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>Projects the shared process allocation onto the capacity admission contract.</summary>
public sealed class ModelFootprintProvider : IModelFootprintProvider
{
    private readonly IProcessContextAllocationResolver _allocationResolver;
    private readonly IInferenceProfileResolver _profileResolver;
    private readonly IGpuVariantSelector _variantSelector;
    private readonly IGgufModelStore _modelStore;

    public ModelFootprintProvider(IGpuVariantSelector variantSelector,
        IInferenceProfileResolver profileResolver,
        IProcessContextAllocationResolver allocationResolver,
        IGgufModelStore modelStore)
    {
        ArgumentNullException.ThrowIfNull(allocationResolver);
        ArgumentNullException.ThrowIfNull(modelStore);
        ArgumentNullException.ThrowIfNull(profileResolver);
        ArgumentNullException.ThrowIfNull(variantSelector);
        _allocationResolver = allocationResolver;
        _modelStore = modelStore;
        _profileResolver = profileResolver;
        _variantSelector = variantSelector;
    }

    /// <inheritdoc />
    /// <remarks>
    ///     The estimate a read asks for (the companion reserve under model-fit recommendations): it resolves like a verification, so a read never
    ///     demotes a drifted frozen profile and never follows a pressure bypass. The capacity gate calls the context-aware overload, which resolves
    ///     exactly as the spawn will.
    /// </remarks>
    public async Task<ModelFootprint> ResolveFootprintAsync(string modelName,
        ModelRole role,
        HardwareProfile profile,
        CancellationToken ct)
    {
        return await ResolveFootprintCoreAsync(modelName, role, profile, requiredContextTokens: null, kvCacheType: null, forRead: true, ct);
    }

    public async Task<ModelFootprint> ResolveFootprintAsync(string modelName,
        ModelRole role,
        HardwareProfile profile,
        int? requiredContextTokens,
        string? kvCacheType,
        CancellationToken ct)
    {
        return await ResolveFootprintCoreAsync(modelName, role, profile, requiredContextTokens, kvCacheType, forRead: false, ct);
    }

    private async Task<ModelFootprint> ResolveFootprintCoreAsync(string modelName,
        ModelRole role,
        HardwareProfile profile,
        int? requiredContextTokens,
        string? kvCacheType,
        bool forRead,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        ArgumentNullException.ThrowIfNull(profile);

        var variant = await _variantSelector.SelectVariantAsync(ct);
        // A replay or a read is pressure-free already; only a serving explore may be standing in for a frozen profile. The gate takes both from one
        // profile read, so a profile replaced while the allocation is awaited below cannot pass for the one this decision was made under.
        var arguments = forRead
            ? AdmissionLaunchArguments.Unpressured(await _profileResolver.ResolveForVerificationAsync(modelName, role, variant, ct))
            : await _profileResolver.ResolveForAdmissionAsync(modelName, role, variant, ct);
        var resolved = arguments.Serving;
        var allocation = await _allocationResolver.ResolveAsync(modelName, role, variant, resolved, kvCacheType, ct);
        if (allocation is null)
        {
            // Only this failure path pays for the lookup (a registry read and a file check, no header read), so an admitted model adds no I/O under the decision gate.
            return string.IsNullOrWhiteSpace(await _modelStore.ResolveModelFilePathAsync(modelName, ct)) ? ModelFootprint.NotInstalled : ModelFootprint.Unknown;
        }

        if (requiredContextTokens is <= 0)
        {
            return ModelFootprint.Unknown;
        }

        if (requiredContextTokens > allocation.ProcessContextTokens)
        {
            return ModelFootprint.ContextTooLarge;
        }

        // The free-VRAM reading rides along on the admission purely as a receipt: the gate force-refreshed the profile immediately before this call,
        // so it is "free VRAM as of just before the load" at zero extra cost. Nothing downstream may branch on it — the fit arithmetic stays in the gate.
        return ModelFootprint.Known(new ProcessLaunchAdmission
        {
            ModelName = modelName,
            Role = role,
            Variant = variant,
            ResolvedArguments = resolved,
            PressureFreeArguments = arguments.PressureFree,
            Allocation = allocation,
            GlobalFreeVramBytesAtAdmission = profile.AvailableVramBytes
        });
    }

    public bool TryDownTierForAdmission(ModelFootprint current, out ModelFootprint downTiered)
    {
        ArgumentNullException.ThrowIfNull(current);
        downTiered = current;
        if (current.Admission is null
            || !_allocationResolver.TryDownTierForAdmission(current.Admission.Allocation, out var adjusted))
        {
            return false;
        }

        downTiered = ModelFootprint.Known(current.Admission with
        {
            Allocation = adjusted
        });
        return true;
    }

    public bool TryPlaceWithinLiveBudget(ModelFootprint current, LiveBudget live, PlacementStage stage, out ModelFootprint placed)
    {
        ArgumentNullException.ThrowIfNull(current);
        placed = current;
        if (current.Admission is null
            || !_allocationResolver.TryPlaceWithinLiveBudget(current.Admission.Allocation, live, stage, out var allocation))
        {
            return false;
        }

        placed = ModelFootprint.Known(current.Admission with
        {
            Allocation = allocation
        });
        return true;
    }

    public bool TryCommitAdmissionFootprint(ModelFootprint candidate, out ModelFootprint committed)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        committed = candidate;
        if (candidate.Admission is null)
        {
            return candidate.IsKnown;
        }

        if (!_allocationResolver.TryCommitAdmissionAllocation(candidate.Admission.Allocation, out var allocation))
        {
            return false;
        }

        committed = ModelFootprint.Known(candidate.Admission with
        {
            Allocation = allocation
        });
        return true;
    }
}
