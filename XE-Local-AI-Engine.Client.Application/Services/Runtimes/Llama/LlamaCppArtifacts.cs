namespace XE_Local_AI_Engine.Client.Services.Runtimes.Llama;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using XE_Local_AI_Engine.Client.Services.ModelFit;
using XE_Local_AI_Engine.Client.Services.ModelFit.Gguf;
using XE_Local_AI_Engine.Client.Services.ModelFit.Implementation;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The llama.cpp artifacts facet: GGUF search and inspection on Hugging Face, downloads through the GGUF download coordinator, and the installed GGUF models.</summary>
/// <remarks>
///     A retry re-sends the complete request its add confirmed, role included: the coordinator keeps it on the download's operation and
///     replays it only while that failed operation is still the model's newest, so the approval leaves with its operation. After a
///     restart, or for a download started without approved members, a retry is refused and starts nothing.
/// </remarks>
public sealed class LlamaCppArtifacts : IRuntimeArtifacts
{
    internal const string LostRequestMessage = "This download's choices were lost in a restart. Add the model again from search.";
    internal const string NoGgufReason = "The repository has no GGUF file llama.cpp can load.";
    internal const string UnverifiedPublisherMessage = "This publisher is not on the trusted list. Confirm that you reviewed the repo, then add it.";
    internal const string ChangedMessage = "The repository changed since the inspection. Inspect it again.";
    internal const string NotCanonicalMessage = "Hugging Face did not confirm this repository's id.";
    internal const string CancelledMessage = "This download was cancelled. Add the model again from search.";
    internal const string NotTrackedMessage = "This download is no longer tracked. Add the model again from search.";
    internal const string SplitOnlyReason = "The repository publishes its GGUF only split into several files, which this node cannot install.";

    private const int SearchLimit = 20;

    private readonly IHuggingFaceGgufDiscovery _discovery;
    private readonly IGgufDownloadCoordinator _downloads;
    private readonly Func<GgufVariantRecommender> _recommender;
    private readonly IGgufModelStore _store;

    /// <param name="recommender">Resolved per inspection: its companion reserve reaches the runtime registry, so a constructor dependency is a cycle.</param>
    public LlamaCppArtifacts(IHuggingFaceGgufDiscovery discovery,
        Func<GgufVariantRecommender> recommender,
        IGgufDownloadCoordinator downloads,
        IGgufModelStore store)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        _discovery = discovery;
        ArgumentNullException.ThrowIfNull(recommender);
        _recommender = recommender;
        ArgumentNullException.ThrowIfNull(downloads);
        _downloads = downloads;
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <inheritdoc />
    public string RuntimeId => RuntimeIds.LlamaCpp;

    /// <inheritdoc />
    public async Task<RuntimeSearchResult> SearchAsync(string query, CancellationToken ct)
    {
        var repos = await _discovery.SearchAsync(new GgufSearchQuery
        {
            SearchText = string.IsNullOrWhiteSpace(query) ? null : query.Trim(),
            Limit = SearchLimit
        }, ct);
        return new RuntimeSearchResult
        {
            Hits =
            [
                .. repos.Select(static repo => new RuntimeSearchHit
                {
                    Repo = repo.RepoId,
                    Downloads = repo.Downloads,
                    Likes = repo.Likes,
                    LastModified = repo.LastModified,
                    IsGated = repo.IsGated,
                    License = repo.License,
                    IsTrustedPublisher = repo.IsTrustedPublisher,
                    Compatibility = repo.HasUsableGguf && !repo.IsSplitOnly ? RuntimeArtifactCompatibility.Servable : RuntimeArtifactCompatibility.NotServable,
                    CompatibilityReasons = (repo.HasUsableGguf, repo.IsSplitOnly) switch
                    {
                        (false, _) => [NoGgufReason],
                        (_, true) => [SplitOnlyReason],
                        _ => []
                    }
                })
            ]
        };
    }

    /// <inheritdoc />
    /// <remarks>Header-free, like the download picker: each quant's fit is graded from its file size by <see cref="GgufVariantRecommender" />.</remarks>
    public async Task<RuntimeInspection> InspectAsync(RuntimeInspectRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Repo))
        {
            throw new ArgumentException("A repository is required.", nameof(request));
        }

        var branch = await _discovery.ListRepoFilesAsync(request.Repo.Trim(), ct);
        // The default branch names the commit; the commit's listing is read fresh, so the owner shown is the one an add will confirm.
        var detail = branch.Files.Count > 0 ? await _discovery.ListRepoFilesAsync(request.Repo.Trim(), branch.Files[0].Revision, ct) : branch;
        // The Hub's canonical id, not the requested string: publisher trust and the add are bound to the repository the Hub answered for.
        // Without one the inspection fails closed: no variant, no digest, nothing an add could name.
        var repo = detail.CanonicalId ?? detail.RepoId;
        var revision = detail.CanonicalId is not null && detail.Files.Count > 0 ? detail.Files[0].Revision : null;
        var listed = revision is null ? Array.Empty<GgufRepoFile>() : detail.Files;
        // A split GGUF's first part stands for the whole group in fit analysis, but an install takes one file: it is never offered.
        var files = listed.Where(static file => !file.IsSplit).ToList();
        var annotations = await _recommender().AnnotateAsync(files, ct);
        // The projector the pinned revision ships, the one an add at that revision downloads.
        var projector = revision is null ? null : await _discovery.FindProjectorAsync(repo, revision, ct);
        var refusal = (detail.Files.Count, detail.CanonicalId, files.Count) switch
        {
            (0, _, _) => new RuntimeInspectionIssue
            {
                Code = "no-gguf",
                Message = NoGgufReason
            },
            (_, null, _) => new RuntimeInspectionIssue
            {
                Code = "not-canonical",
                Message = NotCanonicalMessage
            },
            (_, _, 0) => new RuntimeInspectionIssue
            {
                Code = "split-only",
                Message = SplitOnlyReason
            },
            _ => null
        };
        var variants = files.Select((file, index) =>
        {
            var isDraft = GgufDraftModel.IsDraftQuant(file.Quant);
            return new RuntimeArtifactVariant
            {
                Id = file.FileName,
                Label = file.Quant,
                SizeBytes = file.SizeBytes,
                Recommended = annotations[index].IsRecommended,
                // GgufFitVerdict and RuntimeFitVerdict share the values 0 to 3.
                Fit = new RuntimeFitEstimate
                {
                    Verdict = (RuntimeFitVerdict)annotations[index].FitVerdict
                },
                // A drafter is not a chat model, so it has no quality grade.
                QualityTier = isDraft ? null : annotations[index].QualityTier.ToString(),
                IsDynamic = GgufQuantParser.IsDynamic(file.Quant),
                IsDraft = isDraft
            };
        });
        return new RuntimeInspection
        {
            Repo = repo,
            Revision = revision,
            License = detail.License,
            IsGated = detail.IsGated,
            IsTrustedPublisher = GgufPublisherTrust.IsTrustedPublisher(repo),
            ManifestDigest = revision is null ? null : ManifestDigest(repo, revision, listed, projector),
            // Drafters last, after the base quants smallest first: a drafter is a fraction of the weights' size and would lead the list.
            Variants =
            [
                .. variants.OrderBy(static variant => variant.IsDraft)
                           .ThenByDescending(static variant => variant.Recommended)
                           .ThenBy(static variant => variant.SizeBytes)
            ],
            HasProjector = projector is not null,
            ProjectorSizeBytes = projector?.SizeBytes,
            Refusals = refusal is null ? [] : [refusal],
            Warnings = [],
            DetectedCapabilities = []
        };
    }

    /// <inheritdoc />
    /// <remarks>
    ///     A searched model only: a curated catalog id is refused, its GGUF is added by repository and file like any other. The add is
    ///     closed: it names the inspected canonical repository, commit, file, manifest digest and total byte count, and a fresh listing at
    ///     that commit must reproduce all of them before anything downloads.
    /// </remarks>
    public async Task<RuntimeAddResult> AddAsync(RuntimeAddRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.CatalogModelId is not null)
        {
            return AddRefusal(RuntimeActionOutcome.Unsupported, "Add the model's GGUF file from search by repository and file.");
        }

        if (string.IsNullOrWhiteSpace(request.Repo) || string.IsNullOrWhiteSpace(request.Revision) || string.IsNullOrWhiteSpace(request.VariantId)
            || string.IsNullOrWhiteSpace(request.ManifestDigest) || request.ConfirmedDownloadBytes is null)
        {
            return AddRefusal(RuntimeActionOutcome.Refused, "Choose a GGUF file from an inspection of the repository.");
        }

        try
        {
            // Re-inspect at the confirmed commit: the Hub must answer for the same repository at that commit, with the same files.
            var repo = request.Repo.Trim();
            var revision = request.Revision.Trim();
            var detail = await _discovery.ListRepoFilesAsync(repo, revision, ct);
            if (detail.Files.Count > 0 && detail.CanonicalId is null)
            {
                return AddRefusal(RuntimeActionOutcome.Refused, NotCanonicalMessage);
            }

            var file = detail.Files.FirstOrDefault(candidate => string.Equals(candidate.FileName, request.VariantId, StringComparison.Ordinal));
            if (file is null || !string.Equals(detail.CanonicalId, repo, StringComparison.Ordinal) || !string.Equals(file.Revision, revision, StringComparison.Ordinal))
            {
                return AddRefusal(RuntimeActionOutcome.Refused, ChangedMessage);
            }

            // The listing keeps a split group's first part for the digest; inspection never offers it, and an add naming it is refused alike.
            if (file.IsSplit)
            {
                return AddRefusal(RuntimeActionOutcome.Refused, SplitOnlyReason);
            }

            // The trust boundary is here, not only in the UI, and on the canonical id: an unverified publisher needs the operator's confirmation.
            if (!GgufPublisherTrust.IsTrustedPublisher(repo) && !request.ConfirmUnverifiedPublisher)
            {
                return AddRefusal(RuntimeActionOutcome.Refused, UnverifiedPublisherMessage);
            }

            // The key is {repo}:{quant}, so another file of this repository with the same quant label would take the installed model's key.
            var key = GgufModelName.Format(repo, file.Quant);
            var installed = (await _store.ListInstalledModelsAsync(ct)).FirstOrDefault(model =>
                string.Equals(ModelCoordinationKeys.NormalizeModelName(model.ModelName), ModelCoordinationKeys.NormalizeModelName(key), StringComparison.Ordinal));
            // A GGUF's revision fingerprint is its content digest; without both digests the file is not proven the installed one.
            if (installed is not null && (file.Sha256 is null || !string.Equals(installed.RevisionFingerprint, file.Sha256, StringComparison.OrdinalIgnoreCase)))
            {
                return AddRefusal(RuntimeActionOutcome.Refused, SameKeyMessage(installed.ModelName));
            }

            var projector = await _discovery.FindProjectorAsync(repo, revision, ct);
            // The transaction pairs a projector with every file but a drafter, so the confirmed total is the weight plus that projector.
            var pairedProjector = request.IncludeProjector && !GgufDraftModel.IsDraftQuant(file.Quant) ? projector : null;
            if (!string.Equals(request.ManifestDigest.Trim(), ManifestDigest(repo, revision, detail.Files, projector), StringComparison.Ordinal)
                || request.ConfirmedDownloadBytes != file.SizeBytes + (pairedProjector?.SizeBytes ?? 0))
            {
                return AddRefusal(RuntimeActionOutcome.Refused, ChangedMessage);
            }

            var ggufRequest = new GgufModelRequest
            {
                RepoId = repo,
                FileName = file.FileName,
                Revision = revision,
                IncludeProjector = request.IncludeProjector,
                // The members this add approved: a retry fetches exactly these, from the same owner, or nothing.
                ApprovedWeight = new GgufApprovedMember
                {
                    Path = file.FileName,
                    SizeBytes = file.SizeBytes,
                    Sha256 = file.Sha256
                },
                ApprovedProjector = pairedProjector is null
                    ? null
                    : new GgufApprovedMember
                    {
                        Path = pairedProjector.FileName,
                        SizeBytes = pairedProjector.SizeBytes,
                        Sha256 = pairedProjector.Sha256
                    },
                Role = request.Role switch
                {
                    RuntimeArtifactRole.Chat => GgufRole.Chat,
                    RuntimeArtifactRole.Embedding => GgufRole.Embedding,
                    _ => GgufRole.Unknown
                }
            };
            var ticket = await _downloads.StartAsync(ggufRequest, ct);
            return new RuntimeAddResult
            {
                Outcome = RuntimeActionOutcome.Started,
                RoutingModelId = RuntimeModelId.Format(RuntimeIds.LlamaCpp, ticket.ModelName)
            };
        }
        catch (Exception exception) when (exception is GgufAcquisitionConflictException or HuggingFaceDownloadException)
        {
            var refusal = Refusal(exception);
            return AddRefusal(refusal.Outcome, refusal.Message!);
        }
    }

    /// <inheritdoc />
    /// <remarks>A running download is joined; the newest failed one is retried by its operation, so a newer add or cancel wins over it.</remarks>
    public async Task<RuntimeActionResult> DownloadAsync(string artifactKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactKey);
        var status = _downloads.GetStatus(artifactKey);
        switch (status?.Phase)
        {
            case GgufDownloadPhase.Running:
                return Result(RuntimeActionOutcome.Started, message: null);
            // An operator cancel deleted the partial, so there is nothing to resume.
            case GgufDownloadPhase.Cancelled:
                return Result(RuntimeActionOutcome.Refused, CancelledMessage);
            case GgufDownloadPhase.Failed:
                try
                {
                    if (await _downloads.RetryAsync(status.OperationId, ct) is not null)
                    {
                        return Result(RuntimeActionOutcome.Started, message: null);
                    }
                }
                catch (Exception exception) when (exception is GgufAcquisitionConflictException or HuggingFaceDownloadException)
                {
                    return Refusal(exception);
                }

                // A restart's row keeps no request: nothing is left that the add approved.
                return Result(RuntimeActionOutcome.Refused,
                    string.Equals(status.ErrorCode, GgufDownloadCoordinator.InterruptedErrorCode, StringComparison.Ordinal) ? LostRequestMessage : NotTrackedMessage);
            default:
                return Result(RuntimeActionOutcome.Refused, NotTrackedMessage);
        }
    }

    /// <inheritdoc />
    public Task<RuntimeActionResult> CancelDownloadAsync(string artifactKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactKey);
        return Task.FromResult(_downloads.Cancel(artifactKey)
            ? Result(RuntimeActionOutcome.Completed, message: null)
            : Result(RuntimeActionOutcome.NotFound, "No download of this model is running."));
    }

    /// <inheritdoc />
    /// <remarks>Installed models first; then each download that left no installed model: running, or failed and resumable by a new start. A cancelled download is not listed.</remarks>
    public async Task<RuntimeModelList> ListAsync(CancellationToken ct)
    {
        var installed = await _store.ListInstalledModelsAsync(ct);
        var installedKeys = installed.Select(static model => model.ModelName).ToHashSet(StringComparer.Ordinal);
        var rows = installed.Select(static model => new RuntimeModelRow
                            {
                                ArtifactKey = model.ModelName,
                                DisplayName = model.DisplayName ?? model.ModelName,
                                State = model.IsAvailable ? RuntimeArtifactState.Downloaded : RuntimeArtifactState.Missing,
                                TotalBytes = model.SizeBytes
                            })
                            .ToList();
        foreach (var status in _downloads.ListStatuses())
        {
            // An operator cancel deletes the partial, so there is nothing to resume.
            if (status.Phase is GgufDownloadPhase.Completed or GgufDownloadPhase.Cancelled || installedKeys.Contains(status.ModelName))
            {
                continue;
            }

            var running = status.Phase is GgufDownloadPhase.Running;
            rows.Add(new RuntimeModelRow
            {
                ArtifactKey = status.ModelName,
                DisplayName = status.ModelName,
                State = running ? RuntimeArtifactState.Downloading : RuntimeArtifactState.Interrupted,
                DownloadedBytes = status.CompletedBytes,
                TotalBytes = status.TotalBytes,
                LastFailure = running ? null : status.SanitizedError
            });
        }

        return new RuntimeModelList
        {
            Models = rows,
            UnrecordedDirectories = []
        };
    }

    /// <summary>
    ///     The identity of everything an add at <paramref name="revision" /> can download: the canonical repository, the commit, and each
    ///     selectable file and the projector by repository-relative path, size and digest.
    /// </summary>
    internal static string ManifestDigest(string repo, string revision, IReadOnlyList<GgufRepoFile> files, GgufProjectorFile? projector)
    {
        var manifest = new StringBuilder();

        // Length-prefixed fields: no file name can make two different manifests serialize alike.
        void Field(string? value) =>
            manifest.Append(CultureInfo.InvariantCulture, $"{value?.Length ?? -1}:{value};");

        Field(repo);
        Field(revision);
        foreach (var file in files.OrderBy(static file => file.FileName, StringComparer.Ordinal))
        {
            Field(file.FileName);
            Field(file.SizeBytes.ToString(CultureInfo.InvariantCulture));
            Field(file.Sha256);
        }

        Field(projector?.FileName);
        Field(projector?.SizeBytes.ToString(CultureInfo.InvariantCulture));
        Field(projector?.Sha256);
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToString())));
    }

    internal static string SameKeyMessage(string installedKey) =>
        $"Another file of this repository with the same quantization is installed as '{installedKey}'. Delete '{installedKey}' to add this file.";

    private static RuntimeActionResult Refusal(Exception exception)
    {
        return exception switch
        {
            GgufAcquisitionConflictException => Result(RuntimeActionOutcome.Busy, exception.Message),
            HuggingFaceDownloadException { Reason: HuggingFaceDownloadFailure.DiskFull } => Result(RuntimeActionOutcome.InsufficientDisk, exception.Message),
            HuggingFaceDownloadException { Reason: HuggingFaceDownloadFailure.Network } => Result(RuntimeActionOutcome.Failed, exception.Message),
            _ => Result(RuntimeActionOutcome.Refused, exception.Message)
        };
    }

    private static RuntimeActionResult Result(RuntimeActionOutcome outcome, string? message)
    {
        return new RuntimeActionResult
        {
            Outcome = outcome,
            Message = message
        };
    }

    private static RuntimeAddResult AddRefusal(RuntimeActionOutcome outcome, string message)
    {
        return new RuntimeAddResult
        {
            Outcome = outcome,
            Message = message
        };
    }
}
