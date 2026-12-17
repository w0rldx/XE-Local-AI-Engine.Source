namespace XE_Local_AI_Engine.Client.Services.Swarms;

using System.Text;
using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Knowledge;
using XE_Local_AI_Engine.Client.Services.Knowledge.Implementation;

public sealed class SwarmKnowledge
{
    private readonly SwarmPrivileges _privileges;
    private readonly SwarmArtifacts _artifacts;
    private readonly IKnowledgeDocumentCatalogService _catalog;
    private readonly IKnowledgeDocumentBlobStore _blobs;
    private readonly KnowledgeIngestionAdmissionService _admission;
    private readonly string _embeddingModel;

    public SwarmKnowledge(SwarmPrivileges privileges, SwarmArtifacts artifacts, IKnowledgeDocumentCatalogService catalog,
        IKnowledgeDocumentBlobStore blobs, KnowledgeIngestionAdmissionService admission, IOptions<KnowledgeBaseOptions> options)
    {
        ArgumentNullException.ThrowIfNull(privileges);
        ArgumentNullException.ThrowIfNull(artifacts);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(blobs);
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(options);
        _privileges = privileges;
        _artifacts = artifacts;
        _catalog = catalog;
        _blobs = blobs;
        _admission = admission;
        _embeddingModel = options.Value.EmbeddingModelName;
    }

    internal async Task<IReadOnlyList<string>> DestinationsAsync(CancellationToken cancellationToken)
    {
        if (!_privileges.Enabled)
        {
            return [];
        }

        return
        [
            .. (await _catalog.ListCollectionsAsync(cancellationToken))
               .Where(item => item.DocumentCount > 0 && ValidCollection(item.CollectionId))
               .Select(item => item.CollectionId)
        ];
    }

    internal async Task DescribeAsync(SwarmState state, CancellationToken cancellationToken)
    {
        foreach (var item in state.Promotions)
        {
            var status = await _catalog.GetStatusAsync(item.DocumentId ?? item.Id, cancellationToken);
            item.IndexStatus = status?.ToString() ?? (item.DocumentId.HasValue ? "Deleted" : null);
        }
    }

    internal static void Refresh(SwarmState state)
    {
        foreach (var note in state.Notes.Where(item => !item.Withdrawn))
        {
            var source = state.Tasks.SingleOrDefault(task => task.Result?.Id == note.RevisionId);
            if (source?.Result is not { Deleted: false } || !SwarmAssignments.Authorized(state, source))
            {
                note.Withdrawn = true;
            }
        }
    }

    internal async Task ApplyAsync(SwarmDocument document, SwarmCommand command, long now, CancellationToken cancellationToken)
    {
        var state = document.State;
        var request = command.Knowledge!;
        var prior = state.Notes.SingleOrDefault(note => note.RevisionId == request.RevisionId);
        if (request.Kind is not ("Finding" or "Hypothesis" or "Decision")
            || (command.Action != "Promote" && (request.CollectionId is not null || request.Audience is not null || request.RetainCopy))
            || (prior is not null && (prior.Kind != request.Kind || prior.ContentHash != request.ContentHash)))
        {
            throw new SwarmValidationException("Choose a private note and its exact revision.");
        }

        if (command.Action == "WithdrawNote" && prior is not null)
        {
            prior.Withdrawn = true;
            return;
        }

        if (SwarmService.IsActive(state))
        {
            throw new SwarmConflictException("Pause the workspace before updating its knowledge.");
        }

        _ = await ReadAsync(document, request, cancellationToken);
        if (command.Action == "Remember" && prior is null)
        {
            state.Notes =
            [
                .. state.Notes, new SwarmNote
                {
                    RevisionId = request.RevisionId,
                    Kind = request.Kind,
                    ContentHash = request.ContentHash,
                    CreatedAtUtc = now
                }
            ];
            return;
        }

        if (command.Action != "Promote" || prior is not { Withdrawn: false } || state.Promotions.Count >= SwarmAssignments.MaxTasks)
        {
            throw new SwarmConflictException("This knowledge reference is unavailable or already recorded.");
        }

        if (state.Tasks.Any(item => item.Result?.Id == request.RevisionId && SwarmAccessRules.Restricted(item)))
        {
            throw new SwarmValidationException("A result using private workspace sources cannot be released to Knowledge.");
        }

        await RequireReleaseAsync(request, cancellationToken);
        if (state.Promotions.Any(item => item.Release.RevisionId == request.RevisionId && item.Release.CollectionId == request.CollectionId
                                                                                       && item.Status == "Indeterminate"))
        {
            throw new SwarmConflictException("Check the previous publication before another release.");
        }

        state.Promotions =
        [
            .. state.Promotions, new SwarmPromotion
            {
                Id = Guid.NewGuid(),
                Release = request,
                ClaimedAtUtc = now
            }
        ];
    }

    private static bool ValidCollection(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && KnowledgeCollectionScope.TryNormalize(value, out var collection) && collection == value && collection != KnowledgeCollectionScope.DefaultId;

    private async Task RequireReleaseAsync(SwarmKnowledgeRequest request, CancellationToken cancellationToken)
    {
        if (!_privileges.Enabled || request.Audience != "NodeKnowledge" || !request.RetainCopy || !ValidCollection(request.CollectionId)
            || !(await DestinationsAsync(cancellationToken)).Contains(request.CollectionId!, StringComparer.Ordinal))
        {
            throw new SwarmValidationException("Confirm independent retention in an existing named knowledge collection.");
        }
    }

    private async Task<SwarmArtifact> ReadAsync(SwarmDocument document, SwarmKnowledgeRequest request, CancellationToken cancellationToken)
    {
        var source = document.State.Tasks.SingleOrDefault(task => task.Result?.Id == request.RevisionId) ?? throw new SwarmNotFoundException();
        var artifact = await _artifacts.ReadAsync(document, source, null, cancellationToken);
        if (artifact.ContentHash != request.ContentHash)
        {
            throw new SwarmConflictException("The selected revision changed.");
        }

        return artifact;
    }

    internal async Task PublishAsync(SwarmDocument document, SwarmPromotion promotion, CancellationToken cancellationToken)
    {
        var request = promotion.Release;
        if (!document.State.Notes.Any(item => item.RevisionId == request.RevisionId && !item.Withdrawn))
        {
            throw new SwarmConflictException("The knowledge reference is unavailable.");
        }

        var artifact = await ReadAsync(document, request, cancellationToken);
        await RequireReleaseAsync(request, cancellationToken);
        var bytes = Encoding.UTF8.GetBytes(artifact.Content);
        var result = await _blobs.AddAsync(new KnowledgeDocumentInput
        {
            DocumentId = promotion.Id,
            OriginalFileName = $"Publication-{promotion.Id:N}.txt",
            Extension = ".txt",
            MimeType = "text/plain",
            ContentHash = artifact.ContentHash,
            Content = bytes,
            SizeBytes = bytes.Length,
            EmbeddingModel = _embeddingModel,
            CollectionId = request.CollectionId!,
            SourceKind = "swarm",
            SourceId = promotion.Id.ToString("N")
        }, cancellationToken);
        if (result.DocumentId == Guid.Empty)
        {
            promotion.Status = "Refused";
            return;
        }

        promotion.DocumentId = result.DocumentId;
        promotion.Duplicate = !result.WasInserted;
        var admission = await _admission.AdmitStoredDocumentAsync(result.DocumentId, result.WasInserted, cancellationToken);
        promotion.Status = admission.QueueFull ? "QueueFull" : "Stored";
    }
}
