namespace XE_Local_AI_Engine.Client.Services.Swarms;

using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DataIngestion;
using XE_Local_AI_Engine.Client.Common;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.DocumentIngestion;
using XE_Local_AI_Engine.Client.Services.DocumentIngestion.Implementation;
using XE_Local_AI_Engine.Client.Services.Knowledge;

public sealed partial class SwarmSources
{
    internal const int MaxParts = 1024;
    internal const int PartSize = 16384;
    private const int MaxLocations = 16384;
    private readonly SwarmStore _store;
    private readonly SwarmArtifacts _artifacts;
    private readonly IKnowledgeSearchService _knowledge;
    private readonly IDocumentTextExtractor _extractor;
    private readonly DocumentExtractionAdmissionGate _gate;

    public SwarmSources(SwarmStore store, SwarmArtifacts artifacts, IKnowledgeSearchService knowledge,
        IDocumentTextExtractor extractor, DocumentExtractionAdmissionGate gate)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(artifacts);
        ArgumentNullException.ThrowIfNull(knowledge);
        ArgumentNullException.ThrowIfNull(extractor);
        _store = store;
        _artifacts = artifacts;
        _knowledge = knowledge;
        _extractor = extractor;
        ArgumentNullException.ThrowIfNull(gate);
        _gate = gate;
    }

    internal IDisposable? AdmitExtraction() =>
        _gate.TryAcquire(out var lease) ? lease : null;

    internal static void Check(SwarmState state)
    {
        if (state.Session is null || state.Status == "Cancelled" || SwarmService.IsActive(state))
        {
            throw new SwarmConflictException("Pause a continuing session to add source material.");
        }

        if (state.Session.Sources.Count >= 16)
        {
            throw new SwarmConflictException("Remove a source before adding another. This workspace has 16 active sources.");
        }
    }

    internal async Task AddAsync(SwarmDocument document, SwarmSourceRequest request, long now, CancellationToken token)
    {
        var state = document.State;
        Check(state);
        if (request.Audience is not { Count: 0 } || request.Mode is not null || request.Start.HasValue || request.End.HasValue
            || request.SourceId.HasValue || (request.Kind != "Knowledge" && (request.CollectionId is not null || request.DocumentId.HasValue)))
        {
            throw new SwarmValidationException("Review a source before granting access to it.");
        }

        switch (request.Kind)
        {
            case "Paste" when request.RevisionId is null && request.Text is { Length: > 0 and <= 80_000 }:
                Store(document, Name(request.Name), request.Kind, request.Text, [], now);
                return;
            case "WorkSession" when request.RevisionId is { } id && request.Text is null:
                {
                    var file = state.Files.SingleOrDefault(item => item.Revision.Id == id && !item.Revision.Deleted) ?? throw new SwarmNotFoundException();
                    using var lease = AdmitExtraction() ?? throw new SwarmConflictException("Document extraction is busy. Try again later.");
                    var stored = await _artifacts.ReadOwnerAsync(document, id, token);
                    if (stored.IsBase64)
                    {
                        await ExtractAsync(document, file.Name, Convert.FromBase64String(stored.Content), now, token, id);
                    }
                    else
                    {
                        Store(document, Name(file.Name), request.Kind, stored.Content, [], now, file: id);
                    }

                    return;
                }
            case "Knowledge" when request.RevisionId is null && !string.IsNullOrWhiteSpace(request.CollectionId)
                                                             && KnowledgeCollectionScope.TryNormalize(request.CollectionId, out var collection):
                var results = await _knowledge.SearchAsync(new KnowledgeSearchRequest
                {
                    Query = SwarmAssignments.Text(request.Text, 512),
                    Limit = 5,
                    AllCollections = false,
                    ExpandNeighbors = false,
                    CollectionId = collection,
                    DocumentId = request.DocumentId,
                    LexicalOnly = true
                }, token);
                var pins = await _store.KnowledgePinsAsync(results.Results.Select(item => item.ChunkId).ToArray(), token);
                if (results.Results.Count == 0 || pins.Count != results.Results.Count)
                {
                    throw new SwarmConflictException("No current indexed passages were found in this scope.");
                }

                var text = new StringBuilder();
                var locations = new List<SwarmSourceLocation>();
                foreach (var hit in results.Results)
                {
                    if (hit.CollectionId != collection || hit.ServingLastKnownGood || hit.DocumentStatus != KnowledgeDocumentStatus.Indexed
                        || (request.DocumentId.HasValue && hit.DocumentId != request.DocumentId)
                        || !pins.Any(pin => pin.ChunkId == hit.ChunkId && pin.DocumentId == hit.DocumentId && pin.CollectionId == collection
                                            && pin.Index == hit.ChunkIndex && pin.Digest == SwarmMemory.Hash(hit.Content)))
                    {
                        throw new SwarmConflictException("The selected Knowledge projection changed during search.");
                    }

                    if (text.Length != 0)
                    {
                        text.Append("\n\n");
                    }

                    locations.Add(new SwarmSourceLocation
                    {
                        Start = text.Length,
                        ChunkId = hit.ChunkId,
                        Section = hit.ChunkIndex
                    });
                    text.Append(hit.Content);
                }

                Store(document, Name(request.Name), request.Kind, text.ToString(), locations, now, pins: pins);
                return;
            default:
                throw new SwarmValidationException("Select pasted text, a workspace file or an explicit Knowledge scope and query.");
        }
    }

    internal async Task ExtractAsync(SwarmDocument document, string name, byte[] bytes, long now, CancellationToken token, Guid? file = null)
    {
        Check(document.State);
        var label = Name(name);
        var extension = Path.GetExtension(label);
        if (!_extractor.IsSupported(extension) || bytes.Length == 0)
        {
            throw new SwarmValidationException("Choose a supported, nonempty document.");
        }

        if (_extractor.MaxPlainTextChars(extension).HasValue)
        {
            try
            {
                _ = new UTF8Encoding(false, true).GetCharCount(bytes);
            }
            catch (DecoderFallbackException)
            {
                throw new SwarmValidationException("Use UTF-8 for text and code.");
            }
        }

        using var buffer = new MemoryStream(bytes, writable: false);
        var extracted = await _extractor.ExtractStructuredAsync(buffer, "source" + extension, extension, token);
        if (extracted.Status != DocumentExtractionStatus.Extracted || extracted.Document is null)
        {
            throw new SwarmValidationException("The document is unreadable, protected or exceeds extraction limits.");
        }

        var text = new StringBuilder();
        var locations = new List<SwarmSourceLocation>();
        var section = 0;
        foreach (var block in extracted.Document.EnumerateContent())
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(block.Text))
            {
                continue;
            }

            if (text.Length > 0)
            {
                text.Append("\n\n");
            }

            if (block is IngestionDocumentHeader)
            {
                section++;
            }

            if (locations.Count == 0 || locations[^1].Page != block.PageNumber || locations[^1].Section != section)
            {
                locations.Add(new SwarmSourceLocation
                {
                    Start = text.Length,
                    Page = block.PageNumber,
                    Section = section
                });
            }

            text.Append(block.Text);
        }

        token.ThrowIfCancellationRequested();
        var missingPages = extracted.PageCount is { } pages && locations.Select(item => item.Page).OfType<int>().Distinct().Count() < pages;
        var body = text.ToString();
        if (_extractor.MaxPlainTextChars(extension).HasValue)
        {
            body = Encoding.UTF8.GetString(bytes).TrimStart('\ufeff');
            locations.Clear();
        }

        Store(document, label, file.HasValue ? "WorkSession" : "Upload", body, locations, now, file, partial: missingPages);
    }

    private static string Name(string? value)
    {
        var label = SwarmAssignments.Text(value, 120);
        return label.IndexOfAny(['/', '\\', ':']) >= 0 || label.Any(char.IsControl) || label is "." or ".."
            ? throw new SwarmValidationException("Use a short document label without a path.")
            : label;
    }

    private static void Store(SwarmDocument document, string name, string origin, string text, List<SwarmSourceLocation> locations,
        long now, Guid? file = null, IReadOnlyList<SwarmKnowledgePin>? pins = null, bool partial = false)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Contains('\0', StringComparison.Ordinal))
        {
            throw new SwarmValidationException("The document has no readable text. Scanned pages require text extraction before upload.");
        }

        if (text.Length > MaxParts * (PartSize - 1) || locations.Count > MaxLocations)
        {
            throw new SwarmValidationException("The extracted text or section count exceeds the workspace document limit.");
        }

        var session = document.State.Session!;
        var id = Guid.NewGuid();
        var index = 0;
        var location = 0;
        for (var start = 0; start < text.Length;)
        {
            var end = TextTruncation.MoveBeforeSplitSurrogate(text, Math.Min(text.Length, start + PartSize));
            var content = text[start..end];
            var markers = new List<SwarmSourceLocation>();
            if (location > 0 && (location == locations.Count || locations[location].Start > start))
            {
                markers.Add(locations[location - 1]);
            }

            while (location < locations.Count && locations[location].Start < end)
            {
                markers.Add(locations[location++]);
            }

            var part = new SwarmSourcePart
            {
                SourceId = id,
                Index = ++index,
                Start = start,
                Text = content,
                Digest = SwarmMemory.Hash(content),
                Locations = markers
            };
            var payload = JsonSerializer.SerializeToUtf8Bytes(part);
            if (payload.Length > SwarmArtifacts.MaxFileBytes)
            {
                throw new SwarmValidationException("This page contains too many section boundaries.");
            }

            document.Records.Add(new SwarmRecord
            {
                Id = Guid.NewGuid(),
                ParentId = id,
                Ordinal = part.Index,
                Kind = "Source",
                Payload = payload
            });
            start = end;
        }

        var source = new SwarmSource
        {
            Id = id,
            Name = name,
            Origin = origin,
            FileRevisionId = file,
            AddedAtUtc = now,
            Digest = SwarmMemory.Hash(text),
            Bytes = Encoding.UTF8.GetByteCount(text),
            Length = text.Length,
            Parts = index,
            Pins = pins ?? [],
            Partial = partial || pins is not null,
            Mode = pins is null ? "Full" : "Search",
            End = text.Length,
            Generation = Guid.NewGuid()
        };
        session.Sources = [.. session.Sources, source];
    }

    internal async Task RefreshAsync(SwarmState state, CancellationToken token)
    {
        if (state.Session is not { Sources.Count: > 0 } session)
        {
            return;
        }

        var invalid = await _store.InvalidKnowledgePinsAsync([.. session.Sources.SelectMany(item => item.Pins)], token);
        foreach (var source in session.Sources)
        {
            source.Stale |= source.Pins.Any(item => invalid.Contains(item.ChunkId))
                            || (source.FileRevisionId is { } file && !state.Files.Any(item => item.Revision.Id == file && !item.Revision.Deleted));
        }
    }

    internal static void Change(SwarmState state, SwarmSourceRequest request, bool remove)
    {
        var session = state.Session ?? throw new SwarmConflictException("Enable continuing rounds first.");
        var source = session.Sources.SingleOrDefault(item => item.Id == request.SourceId) ?? throw new SwarmNotFoundException();
        if (request.Kind != "Access" || request.Name is not null || request.Text is not null || request.CollectionId is not null
            || request.DocumentId.HasValue || request.RevisionId.HasValue || request.Audience is null)
        {
            throw new SwarmValidationException("Only a source reference and its permissions are expected.");
        }

        if (remove)
        {
            session.Sources = [.. session.Sources.Where(item => item.Id != source.Id)];
            return;
        }

        if (SwarmService.IsActive(state) || source.Stale || request.Audience.Count > SwarmAssignments.MaxParticipants
            || request.Audience.Distinct().Count() != request.Audience.Count
            || request.Audience.Any(id => SwarmAssignments.Participant(state, id).ParentId.HasValue)
            || request.Mode is not ("Full" or "Coverage" or "Excerpt" or "Search")
            || (request.Mode == "Search") != (source.Origin == "Knowledge")
            || (request.Mode == "Excerpt" && (request.Start is null or < 0 || request.End is null || request.End <= request.Start || request.End > source.Length))
            || (request.Mode != "Excerpt" && (request.Start.HasValue || request.End.HasValue)))
        {
            throw new SwarmValidationException("Pause and select an available source, a valid range and distinct participants.");
        }

        var start = request.Start ?? 0;
        var end = request.End ?? source.Length;
        if (source.Mode == request.Mode && source.Start == start && source.End == end && source.Audience.ToHashSet().SetEquals(request.Audience))
        {
            return;
        }

        source.Mode = request.Mode;
        source.Start = start;
        source.End = end;
        source.Audience = request.Audience;
        source.Generation = Guid.NewGuid();
    }

    internal static SwarmSource Get(SwarmState state, Guid id, Guid? member = null)
    {
        var source = state.Session?.Sources.SingleOrDefault(item => item.Id == id && !item.Stale);
        return source is not null && (!member.HasValue || source.Audience.Contains(member.Value))
            ? source
            : throw new SwarmNotFoundException();
    }

    internal async Task<SwarmSourcePart> PartAsync(SwarmDocument document, SwarmSource source, int index, CancellationToken token)
    {
        if (index < 1 || index > source.Parts)
        {
            throw new SwarmNotFoundException();
        }

        var record = await _store.ReadRecordAsync(document.WorkspaceId, document.OwnerId, "Source", source.Id, index, token)
                     ?? throw new SwarmNotFoundException();
        var part = JsonSerializer.Deserialize<SwarmSourcePart>(record.Payload.Span);
        if (part is null || part.SourceId != source.Id || part.Index != index || part.Text.Length == 0
            || part.Start + part.Text.Length > source.Length || SwarmMemory.Hash(part.Text) != part.Digest)
        {
            throw new SwarmNotFoundException();
        }

        return part;
    }
}
