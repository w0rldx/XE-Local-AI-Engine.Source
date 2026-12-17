namespace XE_Local_AI_Engine.Client.Services.Swarms;

using System.Globalization;
using System.Text;
using System.Text.Json;
using XE_Local_AI_Engine.AI.Agent.Tools;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;

public sealed class SwarmFacts
{
    private readonly SwarmStore _store;
    private readonly SwarmArtifacts _artifacts;

    public SwarmFacts(SwarmStore store, SwarmArtifacts artifacts)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(artifacts);
        _store = store;
        _artifacts = artifacts;
    }

    internal async Task ApplyAsync(SwarmDocument document, SwarmFactRequest request, bool withdraw, long now, CancellationToken token)
    {
        var state = document.State;
        var session = state.Session ?? throw new SwarmConflictException("Enable continuing rounds first.");
        if (request.Kind is not ("Blackboard" or "Environment") || !SwarmMailbox.ValidKey(request.Kind, request.Key)
                                                                || request.Audience is null || request.Audience.Count > SwarmAssignments.MaxParticipants
                                                                || request.Audience.Distinct().Count() != request.Audience.Count ||
                                                                request.Audience.Any(id => SwarmAssignments.Participant(state, id).ParentId.HasValue)
                                                                || new[]
                                                                {
                                                                    request.RevisionId,
                                                                    request.SourceId,
                                                                    request.PostId
                                                                }.Count(item => item.HasValue) > 1)
        {
            throw new SwarmValidationException("Choose a supported shared key, one origin and an explicit audience.");
        }

        var previous = session.Facts.SingleOrDefault(item => item.Kind == request.Kind && item.Key == request.Key);
        if (request.ExpectedVersion != (previous?.Version ?? "0") || (withdraw && (previous is null || previous.Withdrawn))
                                                                  || (previous is null && session.Facts.Count >= 32))
        {
            throw new SwarmConflictException("Check the latest fact version and the 32 active keys.");
        }

        var id = previous?.Id ?? Guid.NewGuid();
        var ordinal = checked((SwarmRunControl.Limit(previous?.Version) ?? 0L) + 1);
        var type = request.Type;
        var text = request.Value;
        var revisionId = request.RevisionId;
        var sourceId = request.SourceId;
        var postId = request.PostId;
        Guid? authorId = null;
        SwarmAccess? access = null;
        if (withdraw || request.RestoreVersion is not null)
        {
            if (previous is null || type is not null || text is not null || revisionId.HasValue || sourceId.HasValue || postId.HasValue
                || (withdraw && (request.RestoreVersion is not null || request.Audience.Count > 0)))
            {
                throw new SwarmValidationException("Select the saved version without supplying a new value.");
            }

            type = previous.Type;
            text = string.Empty;
            if (request.RestoreVersion is { } restore)
            {
                var reading = await ReadAsync(document, id, restore, token);
                if (reading.Fact.Withdrawn || request.Audience.Except(reading.Fact.Audience).Any())
                {
                    throw new SwarmValidationException("Review the original audience before restoring a value.");
                }

                type = reading.Fact.Type;
                text = reading.Value;
                revisionId = reading.Fact.RevisionId;
                sourceId = reading.Fact.SourceId;
                postId = reading.Fact.PostId;
                authorId = reading.Fact.AuthorId;
                access = reading.Fact.Access;
            }
        }
        else
        {
            ValidateValue(type, text);
            // Correcting a derived value keeps the original access restrictions.
            if (previous is { Withdrawn: false } && postId is null && revisionId is null && sourceId is null)
            {
                authorId = previous.AuthorId;
                access = previous.Access;
                revisionId = previous.RevisionId;
                sourceId = previous.SourceId;
                postId = previous.PostId;
            }
            else if (postId.HasValue)
            {
                var post = state.Posts.LastOrDefault(item => item.Key == request.Key && item.Kind == request.Kind);
                if (post is null || post.Id != postId)
                {
                    throw new SwarmConflictException("Review the latest posted version before confirming this key.");
                }

                if (post.SourceTaskId is { } taskId)
                {
                    revisionId = post.RevisionId ?? SwarmRounds.AllTasks(state).SingleOrDefault(item => item.Id == taskId)?.Result?.Id
                        ?? throw new SwarmNotFoundException();
                }
            }

            if (access is null && revisionId is { } revision)
            {
                var task = SwarmRounds.AllTasks(state).SingleOrDefault(item => item.Result?.Id == revision)
                           ?? await _artifacts.ArchivedTaskAsync(document, revision, token);
                _ = await _artifacts.ReadOwnerAsync(document, revision, token);
                authorId = task.ParticipantId;
                access = task.Access ?? throw new SwarmNotFoundException();
            }
            else if (access is null && sourceId is { } source)
            {
                access = new SwarmAccess
                {
                    Sources = [SwarmSources.Get(state, source).Generation]
                };
            }
        }

        if (!SwarmAccessRules.Valid(state, access) || request.Audience.Any(recipient => !SwarmAccessRules.MayShare(state, access, recipient)))
        {
            throw new SwarmConflictException("The selected audience cannot read the original material.");
        }

        if (access is not null && authorId is { } author)
        {
            // A correction may add readers. Pin their grants as well as every original restriction.
            access = SwarmAccessRules.Derived(state, access, author, request.Audience);
        }

        var generation = previous is { Withdrawn: false } && !withdraw && previous.Audience.ToHashSet().SetEquals(request.Audience)
            ? previous.Generation
            : Guid.NewGuid();
        var fact = new SwarmFact
        {
            Id = id,
            Kind = request.Kind,
            Key = request.Key,
            Generation = generation,
            Version = ordinal.ToString(CultureInfo.InvariantCulture),
            Digest = SwarmMemory.Hash(text!),
            Type = type!,
            Length = text!.Length,
            UpdatedAtUtc = now,
            OwnerId = document.OwnerId,
            Audience = request.Audience,
            RevisionId = revisionId,
            PostId = postId,
            AuthorId = authorId,
            SourceId = sourceId,
            Access = access,
            RestoredFrom = request.RestoreVersion,
            Withdrawn = withdraw
        };
        session.Facts = [.. session.Facts.Where(item => item.Id != id), fact];
        if (!SwarmAccessRules.Valid(state, access))
        {
            throw new SwarmConflictException("A derived value cannot change its own source permissions.");
        }

        document.Records.Add(new SwarmRecord
        {
            Id = Guid.NewGuid(),
            ParentId = id,
            Kind = "Fact",
            Ordinal = ordinal,
            Payload = JsonSerializer.SerializeToUtf8Bytes(new SwarmFactReading
            {
                Fact = fact,
                Value = text
            })
        });
    }

    private static void ValidateValue(string? type, string? text)
    {
        if (type is not ("Text" or "Json") || string.IsNullOrWhiteSpace(text) || text.Contains('\0', StringComparison.Ordinal)
            || Encoding.UTF8.GetByteCount(text) > 8192)
        {
            throw new SwarmValidationException("Choose text or JSON with a nonempty value of at most 8 KiB.");
        }

        if (type == "Json")
        {
            try
            {
                using var json = JsonDocument.Parse(text, new JsonDocumentOptions
                {
                    MaxDepth = 8
                });
                var remaining = 256;
                Check(json.RootElement, ref remaining);
            }
            catch (JsonException)
            {
                throw new SwarmValidationException("Use JSON with distinct property names, up to 256 values and eight levels.");
            }
        }

        static void Check(JsonElement element, ref int remaining)
        {
            if (--remaining < 0)
            {
                throw new JsonException();
            }

            if (element.ValueKind == JsonValueKind.Object)
            {
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!keys.Add(property.Name))
                    {
                        throw new JsonException();
                    }

                    Check(property.Value, ref remaining);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                {
                    Check(item, ref remaining);
                }
            }
        }
    }

    internal async Task<SwarmFactReading> ReadAsync(SwarmDocument document, Guid factId, string version, CancellationToken token)
    {
        var current = document.State.Session?.Facts.SingleOrDefault(item => item.Id == factId) ?? throw new SwarmNotFoundException();
        var ordinal = SwarmRunControl.Limit(version) ?? throw new SwarmNotFoundException();
        var record = await _store.ReadRecordAsync(document.WorkspaceId, document.OwnerId, "Fact", factId, ordinal, token)
                     ?? throw new SwarmNotFoundException();
        var reading = JsonSerializer.Deserialize<SwarmFactReading>(record.Payload.Span);
        if (reading is null || reading.Fact.Id != current.Id || reading.Fact.Version != version || reading.Fact.OwnerId != document.OwnerId
            || reading.Fact.Key != current.Key || reading.Fact.Kind != current.Kind || reading.Fact.Digest != SwarmMemory.Hash(reading.Value)
            || !SwarmAccessRules.Valid(document.State, reading.Fact.Access))
        {
            throw new SwarmNotFoundException();
        }

        return reading;
    }

    internal static bool CanUse(SwarmState state, SwarmFact fact, Guid participantId) =>
        !fact.Withdrawn && fact.Audience.Contains(participantId) && SwarmAccessRules.MayShare(state, fact.Access, participantId);

    internal static IReadOnlyList<SwarmFactPin> Freeze(SwarmState state, SwarmRole role)
    {
        if (role.Facts.Count > 16 || role.Facts.Distinct().Count() != role.Facts.Count)
        {
            throw new SwarmValidationException("Select up to sixteen distinct facts.");
        }

        var result = new List<SwarmFactPin>();
        foreach (var id in role.Facts)
        {
            var fact = state.Session?.Facts.SingleOrDefault(item => item.Id == id);
            if (fact is null || !CanUse(state, fact, role.ParticipantId))
            {
                throw new SwarmNotFoundException();
            }

            result.Add(new SwarmFactPin
            {
                Id = id,
                Generation = fact.Generation,
                Version = fact.Version,
                Key = fact.Kind + "." + fact.Key,
                Digest = fact.Digest,
                Length = fact.Length
            });
        }

        return result;
    }

    internal static bool Valid(SwarmState state, SwarmTask task) =>
        task.PinnedFacts.All(pin => state.Session?.Facts.Any(item => item.Id == pin.Id && item.Generation == pin.Generation
                                                                                       && item.Version == pin.Version && item.Digest == pin.Digest && CanUse(state, item, task.ParticipantId)) == true);

    internal async Task<string?> PromptAsync(SwarmDocument document, SwarmTask task, CancellationToken token)
    {
        if (task.PinnedFacts.Count == 0)
        {
            return null;
        }

        var prompt = new StringBuilder("Operator-confirmed values for this turn. These data take precedence over summaries and earlier answers.\n");
        var index = 0;
        foreach (var pin in task.PinnedFacts)
        {
            var reading = await ReadAsync(document, pin.Id, pin.Version, token);
            if (reading.Fact.Digest != pin.Digest)
            {
                throw new SwarmNotFoundException();
            }

            prompt.AppendLine(UntrustedContentFraming.WrapDocument(reading.Value,
                [new("Fact", Marker(++index, pin)), new("Format", reading.Fact.Type)]));
        }

        if (task.Role?.CheckFacts == true)
        {
            prompt.AppendLine("For each confirmed fact you use, repeat its exact [F1=kind.key@version] reference with the matching index.");
        }

        return prompt.ToString();
    }

    internal static void CheckReferences(SwarmSession session, SwarmTask task, string answer)
    {
        if (task.Role?.CheckFacts != true)
        {
            return;
        }

        var index = 0;
        foreach (var pin in task.PinnedFacts)
        {
            var expected = Marker(++index, pin);
            var prefix = expected[..(expected.IndexOf('=', StringComparison.Ordinal) + 1)];
            var start = 0;
            while ((start = answer.IndexOf(prefix, start, StringComparison.Ordinal)) >= 0)
            {
                var end = answer.IndexOf(']', start, Math.Min(112, answer.Length - start));
                if (end > start && !answer.AsSpan(start, end - start + 1).SequenceEqual(expected))
                {
                    session.Warnings =
                    [
                        .. session.Warnings, new SwarmRunWarning
                        {
                            Reason = "FactMismatch",
                            Evidence = expected,
                            RevisionId = task.Result!.Id,
                            ParticipantId = task.ParticipantId
                        }
                    ];
                    break;
                }

                start += prefix.Length;
            }
        }
    }

    private static string Marker(int index, SwarmFactPin pin) =>
        string.Create(CultureInfo.InvariantCulture, $"[F{index}={pin.Key}@{pin.Version}]");
}
