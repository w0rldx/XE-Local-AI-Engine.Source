namespace XE_Local_AI_Engine.Client.Services.Strata;

using System.Globalization;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.Strata.Serving;
using XE_Local_AI_Engine.Client.Services.Strata.Store;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Strata.Contracts;

internal sealed class StrataOptions : IRuntimeLaunchOptions, IRuntimeFit
{
    private const string Context = "max-context";
    private readonly StrataModelFiles _files;
    private readonly StrataCoordinator _server;
    private readonly IHardwareProfiler _hardware;

    public StrataOptions(StrataModelFiles files, StrataCoordinator server, IHardwareProfiler hardware)
    {
        _files = files;
        _server = server;
        _hardware = hardware;
    }

    public string RuntimeId => RuntimeIds.Strata;

    public LaunchOptionSchema SchemaFor(string artifactKey)
    {
        var recipe = StrataRecipe.Find(artifactKey);
        return new LaunchOptionSchema
        {
            Fields =
            [
                new LaunchOptionField
                {
                    Key = Context,
                    Kind = LaunchOptionKind.Enum,
                    Nullable = false,
                    Choices = recipe is null ? [] : [.. recipe.Contexts.Select(static size => size.ToString(CultureInfo.InvariantCulture))]
                }
            ]
        };
    }

    public async Task<LaunchOptionValues> GetAsync(string artifactKey, CancellationToken ct)
    {
        var recipe = Find(artifactKey);
        var record = await ReadAsync(recipe, ct);
        var status = _server.Status;
        return new LaunchOptionValues
        {
            Values = new Dictionary<string, LaunchOptionValue>(StringComparer.Ordinal)
            {
                [Context] = new()
                {
                    Choice = record.Context.ToString(CultureInfo.InvariantCulture)
                }
            },
            Editable = record.State == RuntimeArtifactState.Downloaded && (status.RoutingModelId != StrataModelFiles.RoutingId(recipe)
                                                                           || status is { Phase: "Ready", Leases: 0 })
        };
    }

    public async Task<LaunchOptionValidation> SetAsync(string artifactKey, LaunchOptionValues values, CancellationToken ct)
    {
        var recipe = Find(artifactKey);
        if (values.Values.Count != 1 || !values.Values.TryGetValue(Context, out var value)
                                     || value is not { Choice: { } choice, WholeNumber: null, DecimalNumber: null, Choices: null, Boolean: null }
                                     || !int.TryParse(choice, NumberStyles.None, CultureInfo.InvariantCulture, out var size) || !recipe.SupportsContext(size)
                                     || choice != size.ToString(CultureInfo.InvariantCulture))
        {
            return Error("Choose a supported context size for this model.");
        }

        try
        {
            await SaveAsync(recipe, size, ct);
            return new LaunchOptionValidation
            {
                Errors = [],
                Warnings = []
            };
        }
        catch (ModelOperationNotSupportedByProviderException ex)
        {
            return Error(ex.Message);
        }

        static LaunchOptionValidation Error(string message) =>
            new()
            {
                Errors =
                [
                    new LaunchOptionMessage
                    {
                        Key = Context,
                        Message = message
                    }
                ],
                Warnings = []
            };
    }

    public Task ResetAsync(string artifactKey, CancellationToken ct) =>
        SaveAsync(Find(artifactKey), StrataRecipe.DefaultContext, ct);

    private async Task SaveAsync(StrataRecipe recipe, int context, CancellationToken ct)
    {
        await _server.YieldIdleAsync(recipe, ct);
        await using (var hold = _files.Hold(recipe, exclusive: true))
        {
            var record = await ReadAsync(recipe, ct);
            if (record.State != RuntimeArtifactState.Downloaded)
            {
                throw new ModelOperationNotSupportedByProviderException("Finish preparing the model first.");
            }

            if (record.Context == context)
            {
                return;
            }

            await _files.SaveAsync(recipe, record with
            {
                Context = context,
                Proof = null,
                VerifiedAtUtc = null,
                Error = null
            }, ct);
        }

        await _files.SyncToolsAsync(ct);
    }

    private static StrataRecipe Find(string artifactKey) =>
        StrataRecipe.Find(artifactKey)
        ?? throw new ArgumentException("Unknown Strata model.", nameof(artifactKey));

    private async Task<StrataRegistration> ReadAsync(StrataRecipe recipe, CancellationToken ct) =>
        await _files.RegistrationAsync(recipe, ct) ?? throw new ArgumentException("Prepare the model first.", nameof(recipe));

    public async Task<RuntimeFitEstimate> EstimateAsync(RuntimeFitRequest request, CancellationToken ct)
    {
        if (StrataRecipe.Find(request.ArtifactKey) is not { } recipe
            || request.ContextTokens is { } requested && !recipe.SupportsContext(requested))
        {
            return new RuntimeFitEstimate
            {
                Verdict = RuntimeFitVerdict.Unsupported,
                Reason = "Choose a qualified Strata model and context."
            };
        }

        var context = request.ContextTokens ?? (await _files.RegistrationAsync(recipe, ct))?.Context ?? StrataRecipe.DefaultContext;
        var profile = await _hardware.GetProfileAsync(forceRefresh: true, ct);
        var resident = _server.Status is { Phase: "Ready", RoutingModelId: { } id } && id == StrataModelFiles.RoutingId(recipe);
        var verdict = profile switch
        {
            _ when resident => RuntimeFitVerdict.Fits,
            { GpuProbeIndeterminate: true } => RuntimeFitVerdict.Unknown,
            { GpuVendor: not GpuVendor.Nvidia } => RuntimeFitVerdict.Unsupported,
            { AvailableVramBytes: null } => RuntimeFitVerdict.Unknown,
            _ when profile.AvailableVramBytes < recipe.RequiredVramBytes || profile.AvailableRamBytes < StrataGpuAdmission.RequiredRam => RuntimeFitVerdict.WontFit,
            _ => RuntimeFitVerdict.Fits
        };
        return new RuntimeFitEstimate
        {
            Verdict = verdict,
            EstimatedBytes = recipe.RequiredVramBytes,
            AvailableBytes = profile.AvailableVramBytes,
            ContextTokens = context,
            Reason = verdict == RuntimeFitVerdict.Fits ? null : "Strata needs exclusive access to a compatible NVIDIA GPU and enough free RAM and VRAM."
        };
    }
}
