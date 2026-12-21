namespace XE_Local_AI_Engine.Client.Services.Strata;

using XE_Local_AI_Engine.Client.Services.Strata.Serving;
using XE_Local_AI_Engine.Client.Services.Strata.Store;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Strata.Contracts;

internal sealed class StrataArtifacts : IRuntimeArtifacts, IRuntimeVerification
{
    private const string LocalOnly = "Prepare a compatible local GGUF from the Models page. Strata does not download the original.";
    private readonly StrataCoordinator _server;
    private readonly StrataModelFiles _files;
    private readonly IStrataRuntimeService _runtime;

    public StrataArtifacts(StrataCoordinator server, StrataModelFiles files, IStrataRuntimeService runtime)
    {
        _server = server;
        _files = files;
        _runtime = runtime;
    }

    public string RuntimeId => RuntimeIds.Strata;

    public Task<RuntimeSearchResult> SearchAsync(string query, CancellationToken ct) =>
        Task.FromResult(new RuntimeSearchResult
        {
            Hits = []
        });

    public Task<RuntimeInspection> InspectAsync(RuntimeInspectRequest request, CancellationToken ct) =>
        Task.FromResult(new RuntimeInspection
        {
            Repo = request.Repo,
            IsGated = false,
            IsTrustedPublisher = false,
            HasProjector = false,
            Variants = [],
            DetectedCapabilities = [],
            Warnings = [],
            Refusals =
            [
                new RuntimeInspectionIssue
                {
                    Code = "localOnly",
                    Message = LocalOnly
                }
            ]
        });

    public Task<RuntimeActionResult> DownloadAsync(string artifactKey, CancellationToken ct) =>
        Task.FromResult(StrataCoordinator.Result(RuntimeActionOutcome.Unsupported, LocalOnly));

    public Task<RuntimeActionResult> CancelDownloadAsync(string artifactKey, CancellationToken ct) =>
        _server.StopAsync(force: true, ct, artifactKey, preparationOnly: true);

    public async Task<RuntimeAddResult> AddAsync(RuntimeAddRequest request, CancellationToken ct)
    {
        if (request is not
            {
                SourceArtifactKey: { } key, ConfirmedDerivedBytes: { } bytes, ManifestDigest: { } consent, Repo: null, Revision: null, CatalogModelId: null, VariantId: null,
                ConfirmedDownloadBytes: null, ConfirmUnverifiedPublisher: false, Role: RuntimeArtifactRole.Unspecified
            })
        {
            return Refused(LocalOnly);
        }

        try
        {
            var source = (await _files.SourcesAsync(ct)).FirstOrDefault(entry => entry.ModelName == key);
            if (source is null || StrataRecipe.All.FirstOrDefault(recipe => StrataModelFiles.Matches(recipe, source)) is not { } recipe
                               || recipe.DerivedBytes != bytes || await _runtime.GetEnvironmentAsync(ct) is not { } environment)
            {
                return Refused(StrataModelFiles.Stale);
            }

            var item = await _files.PublishedAsync(recipe, ct);
            if (StrataModelFiles.Consent(recipe, source, item, environment) != consent)
            {
                return Refused(StrataModelFiles.Stale);
            }

            if (item?.Prepared != true && await _server.CheckSpaceAsync(recipe, ct) is { } refusal)
            {
                return new RuntimeAddResult
                {
                    Outcome = refusal.Outcome,
                    Message = refusal.Message
                };
            }

            var result = await _server.BeginPreparationAsync(recipe, source, consent, ct);
            return new RuntimeAddResult
            {
                Outcome = result.Outcome,
                Message = result.Message,
                RoutingModelId = result.Outcome == RuntimeActionOutcome.Started ? StrataModelFiles.RoutingId(recipe) : null
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return Refused(StrataModelFiles.Invalid);
        }

        static RuntimeAddResult Refused(string message) =>
            new()
            {
                Outcome = RuntimeActionOutcome.Refused,
                Message = message
            };
    }

    public async Task<RuntimeModelList> ListAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
        {
            return new RuntimeModelList
            {
                Models = [],
                UnrecordedDirectories = []
            };
        }

        var sources = await _files.SourcesAsync(ct);
        var environment = sources.Count == 0 ? null : await _runtime.GetEnvironmentAsync(ct);
        var preparations = new List<RuntimeLocalPreparation>();
        var rows = new List<RuntimeModelRow>();
        var published = new HashSet<string>(StringComparer.Ordinal);
        string? error = null;
        foreach (var recipe in StrataRecipe.All)
        {
            try
            {
                var item = await _files.PublishedAsync(recipe, ct);
                if (item is not null)
                {
                    published.Add(_files.DirectoryFor(item));
                }

                var originals = sources.Where(entry => StrataModelFiles.Matches(recipe, entry) && File.Exists(entry.LocalPath)).ToArray();
                var ready = item is { Prepared: true } && Directory.Exists(_files.DirectoryFor(item));
                var copies = originals.Select(static source => source.LocalPath).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                foreach (var source in originals)
                {
                    preparations.Add(Describe(recipe, source, item, copies, ready, environment));
                }

                var record = await _files.RegistrationAsync(recipe, ct);
                var preparing = _server.Preparing(recipe);
                if (record is null && !preparing)
                {
                    continue;
                }

                var state = preparing ? RuntimeArtifactState.Downloading : record!.State;
                if (!preparing && state == RuntimeArtifactState.Downloading)
                {
                    state = RuntimeArtifactState.Interrupted;
                }

                if (state == RuntimeArtifactState.Downloaded && (!ready || originals.Length == 0 || !item!.Consumers.Contains(record!.Consumer)))
                {
                    state = RuntimeArtifactState.Missing;
                }

                rows.Add(new RuntimeModelRow
                {
                    ArtifactKey = recipe.ArtifactKey,
                    DisplayName = recipe.Name,
                    State = state,
                    TotalBytes = recipe.DerivedBytes,
                    DownloadedBytes = ready ? recipe.DerivedBytes : null,
                    LastFailure = preparing ? null : record?.Error
                });
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                error = StrataModelFiles.Invalid;
            }
        }

        IReadOnlyList<string> unrecorded = [];
        try
        {
            unrecorded = _files.UnrecordedDirectories(published);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            error = StrataModelFiles.Invalid;
        }

        return new RuntimeModelList
        {
            LocalPreparations = preparations,
            Models = rows,
            RecordsError = error,
            UnrecordedDirectories = unrecorded
        };
    }

    private static RuntimeLocalPreparation Describe(StrataRecipe recipe, GgufModelRegistryEntry source, StrataPublication? item,
        int originals, bool ready, string? environment) =>
        new()
        {
            RuntimeId = RuntimeIds.Strata,
            ArtifactKey = recipe.ArtifactKey,
            SourceArtifactKey = source.ModelName,
            SourceSha256 = recipe.SourceSha256,
            DerivedBytes = recipe.DerivedBytes,
            RequiredFreeBytes = ready ? 0 : recipe.PreparationDiskBytes,
            ReclaimableBytes = ready && originals == 1 ? recipe.DerivedBytes : 0,
            Registrations = item?.Consumers.Count ?? 0,
            Prepared = ready,
            ManifestDigest = environment is null ? null : StrataModelFiles.Consent(recipe, source, item, environment),
            RemovalConfirmation = item is null ? null : StrataModelFiles.RemovalConfirmation(item, originals == 1)
        };

    public async Task<RuntimeVerificationStatus> GetAsync(string artifactKey, CancellationToken ct)
    {
        var recipe = StrataModelFiles.Recipe(artifactKey);
        var record = await _files.RegistrationAsync(recipe, ct);
        var running = _server.Verifying(recipe);
        var verified = !running && await _files.VerifiedAsync(recipe, _runtime, ct);
        return new RuntimeVerificationStatus
        {
            Verified = verified,
            VerifiedAtUtc = verified ? record?.VerifiedAtUtc : null,
            Running = running,
            BudgetSupported = false,
            LastFailure = running ? null : record?.Error
        };
    }

    public Task<RuntimeActionResult> StartAsync(string artifactKey, CancellationToken ct) =>
        StrataRecipe.Find(artifactKey) is { } recipe
            ? _server.BeginVerificationAsync(recipe, ct)
            : Task.FromResult(StrataCoordinator.Result(RuntimeActionOutcome.NotFound));
}
