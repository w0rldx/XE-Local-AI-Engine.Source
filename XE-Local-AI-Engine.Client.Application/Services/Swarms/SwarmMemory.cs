namespace XE_Local_AI_Engine.Client.Services.Swarms;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Chat.Compaction;
using XE_Local_AI_Engine.Client.Services.Invocation.Context;
using XE_Local_AI_Engine.Client.Services.Invocation.Policy;
using XE_Local_AI_Engine.Providers.Abstractions.Tokenization;

public sealed class SwarmMemory
{
    internal const int DefaultWindow = 16384;
    private const int SummaryLimit = 2048;
    private readonly SwarmStore _store;
    private readonly SwarmArtifacts _artifacts;
    private readonly ITokenEstimatorCalibrationStore _calibration;
    private readonly int _floor;

    public SwarmMemory(SwarmStore store, SwarmArtifacts artifacts, ITokenEstimatorCalibrationStore calibration,
        IOptions<ConversationContextBudgetOptions> options)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(artifacts);
        ArgumentNullException.ThrowIfNull(calibration);
        ArgumentNullException.ThrowIfNull(options);
        _store = store;
        _artifacts = artifacts;
        _calibration = calibration;
        _floor = options.Value.ReservedOutputTokenFloor;
    }

    internal static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static void Change(SwarmState state, SwarmCommand command, long now)
    {
        var member = SwarmAssignments.Participant(state, command.ParticipantId);
        if (state.Session is not { } session || SwarmService.IsActive(state) || member.ParentId.HasValue)
        {
            throw new SwarmConflictException("Pause a continuing session before changing private memory.");
        }

        var pending = state.Tasks.SingleOrDefault(task => task.Maintenance is not null);
        if (command.Action == "ForgetMemory")
        {
            if (pending?.ParticipantId == member.Id)
            {
                state.Tasks = [.. state.Tasks.Where(task => task.Id != pending.Id)];
            }

            member.Memory = null;
            member.SkipThrough = member.Head?.Number ?? 0;
            return;
        }

        if (command.Action == "DisableCompaction")
        {
            var role = session.Plan.Roles.SingleOrDefault(role => role.ParticipantId == member.Id) ?? throw new SwarmNotFoundException();
            role.Compaction = "Off";
            foreach (var task in state.Tasks.Where(item => item.ParticipantId == member.Id && item.Unfinished && item.Role is not null))
            {
                task.Role!.Compaction = "Off";
            }

            if (pending?.ParticipantId == member.Id)
            {
                state.Tasks = [.. state.Tasks.Where(task => task.Id != pending.Id)];
            }

            return;
        }

        if (pending is not null || member.Head is null || state.DeadlineUtc <= now || session.Attempts >= SwarmRunControl.Limit(session.Limits?.Attempts)
            || (command.Action == "Compact" && member.Head.Number <= Math.Max(member.Memory?.Through ?? 0, member.SkipThrough)))
        {
            throw new SwarmConflictException("Check the session limits and choose a participant with original answers to summarize.");
        }

        state.Tasks =
        [
            .. state.Tasks, new SwarmTask
            {
                Id = Guid.NewGuid(),
                ParticipantId = member.Id,
                InputTaskIds = [],
                Round = session.Round,
                Instruction = member.Objective,
                Status = "Ready",
                Maintenance = command.Action,
                Progress = command.Action == "Compact" ? member.Memory : null
            }
        ];
        session.StartedAtUtc ??= now;
        state.Status = "Running";
        state.Reason = null;
    }

    internal async Task<SwarmMemoryReading> ReadAsync(SwarmDocument document, Guid participantId, SwarmMemoryCursor cursor, CancellationToken token)
    {
        if (!SwarmAccessRules.Valid(document.State, cursor.Access))
        {
            throw new SwarmNotFoundException();
        }

        var record = await _store.ReadRecordAsync(document.WorkspaceId, document.OwnerId, "Memory", participantId, cursor.Sequence, token)
                     ?? throw new SwarmNotFoundException();
        var reading = JsonSerializer.Deserialize<SwarmMemoryReading>(record.Payload.Span);
        if (reading is null || reading.Cursor.Sequence != cursor.Sequence || reading.Cursor.Digest != cursor.Digest || Hash(reading.Text) != cursor.Digest)
        {
            throw new SwarmNotFoundException();
        }

        return reading;
    }

    internal static void RecordWindow(SwarmParticipant member, SwarmTask task, SwarmAnswer answer)
    {
        if (!task.EffectId.HasValue && answer.Timing?.ContextTokens is > 0 and var window)
        {
            // A request capped the measured window. It says nothing about the next round's capacity.
            member.LastWindow = window == task.Budget?.ContextTokens ? null : window;
        }
    }

    internal int Available(SwarmState state, SwarmTask task, SwarmParticipant member, int? outputTokens = null)
    {
        var output = outputTokens ?? task.Budget?.MaxOutputTokens ?? SwarmBudgets.DefaultOutput;
        var reserved = TurnPolicy.ResolveReservedOutputTokens(null, output, _floor);
        var window = task.Budget?.ContextTokens ?? Math.Min(member.LastWindow ?? DefaultWindow, SwarmBudgets.MaximumTokens);
        var divisor = _calibration.ResolveDivisor(SwarmBindings.Model(state, member));
        return Math.Max(0, window - reserved - 128) * divisor;
    }

    internal async Task<SwarmStep?> PrepareAsync(SwarmDocument document, SwarmTask task, SwarmParticipant member, CancellationToken token)
    {
        if (task.Maintenance is null && (task.Role is null or { Independent: true } || task.EffectId.HasValue))
        {
            return null;
        }

        var state = document.State;
        var mode = task.Role?.Compaction;
        var manual = task.Maintenance is not null;
        var current = mode == "Off" ? null : member.Memory;
        var cursor = manual ? task.Progress : current;
        if (cursor is not null && !SwarmAccessRules.Valid(state, cursor.Access))
        {
            throw new SwarmConflictException("The private summary contains withdrawn inputs. Rebuild or disable compaction.");
        }

        var rebuilding = task.Maintenance == "RebuildMemory";
        var through = Math.Max(cursor?.Through ?? 0, rebuilding ? task.RebuildThrough : member.SkipThrough);
        var head = member.Head?.Number ?? 0;
        var history = SwarmRounds.AllTasks(state).Where(item => task.HistoryTaskIds.Contains(item.Id) && item.Result!.Number > through).ToList();
        var available = Available(state, task, member);
        var required = SwarmSources.EstimatedChars(task) + task.PinnedFacts.Sum(pin => 160L + pin.Length)
                                                         + state.Assignment.Length + task.Instruction.Length + member.Objective.Length + 256L + (cursor?.Length ?? 0)
                                                         + SwarmRounds.AllTasks(state).Where(item => task.InputTaskIds.Contains(item.Id)).Sum(item => item.Result?.SizeBytes ?? 0);
        var used = required + history.Sum(Size);
        task.PressurePercent = (int)Math.Min(int.MaxValue, used * 100 / Math.Max(1, available));
        if (head <= through || (!manual && (mode != "Auto" || (cursor?.Offset is not > 0 && head - through < SwarmAssignments.MaxHistory
                                                                                         && task.PressurePercent < 75))))
        {
            while (history.Count > 0 && used > available)
            {
                used -= Size(history[0]);
                history.RemoveAt(0);
            }

            task.HistoryTaskIds = [.. history.Select(item => item.Id)];
            task.OmittedTurns = Math.Max(0, head - through - history.Count);
            task.UsesMemory = cursor is not null;
            return null;
        }

        var source = await SourceAsync(document, member, through + 1, token);
        if (source is null)
        {
            if (!rebuilding || cursor?.Offset > 0)
            {
                throw new SwarmConflictException("Rebuild from the remaining permitted originals or disable compaction.");
            }

            // Only confirmed deletions and withdrawn permissions are gaps. Yield between pages without charging inference.
            do
            {
                task.RebuildThrough = checked(++through);
                task.OmittedTurns++;
            } while (through < head && through % 16 != 0 && await SourceAsync(document, member, through + 1, token) is null);

            if (through == head)
            {
                member.Memory = cursor;
                member.SkipThrough = head;
                FinishMaintenance(state, task);
                state.Reason = "HistoryOmitted";
            }

            return null;
        }

        var artifact = await _artifacts.ReadAsync(document, source, member.Id, token);
        var full = JsonSerializer.Serialize(new
        {
            source.Instruction,
            Answer = artifact.Content
        });
        var start = cursor?.Offset ?? 0;
        if ((start > 0 && cursor?.SourceId != artifact.RevisionId) || start >= full.Length)
        {
            throw new SwarmConflictException("The previous batch no longer matches the original answer.");
        }

        var prior = cursor is null ? null : (await ReadAsync(document, member.Id, cursor, token)).Text;
        var system = ConversationSummarizer.RenderSystemPrompt(SummaryLimit);
        var maximum = Math.Min(1024, task.Budget?.MaxOutputTokens ?? 1024);
        var budget = (int)(Available(state, task, member, maximum) * ConversationSummarizer.InputShare);
        if (budget < ConversationSummarizer.GetMinimumRequestBudget(SummaryLimit))
        {
            throw new SwarmValidationException("The context is too small to prepare a complete private summary.");
        }

        var length = ConversationSummarizer.FindLargestFittingPrefix("assistant", full[start..], prior, null, budget - system.Length);
        if (length <= 0)
        {
            throw new SwarmValidationException("The previous summary leaves no space for an additional answer.");
        }

        var input = ConversationSummarizer.SerializeBatch(prior, null,
        [
            new ConversationSummarizerMessage
            {
                Role = "assistant",
                Content = full.Substring(start, length)
            }
        ]);
        task.HistoryTaskIds = [];
        task.DeliveryIds = [];
        var access = SwarmAccessRules.Capture(state, task, source, cursor?.Access);
        return new SwarmStep
        {
            Instructions = system,
            Input = input,
            Start = start,
            End = start + length,
            Total = full.Length,
            Number = through + 1,
            SourceId = artifact.RevisionId,
            Access = access,
            PriorDigest = cursor?.Digest,
            MaxOutputTokens = maximum,
            MaxChars = SummaryLimit,
            Omitted = rebuilding ? task.OmittedTurns : (cursor?.Omitted ?? 0) + through - (cursor?.Through ?? 0)
        };

        static long Size(SwarmTask item) =>
            item.Instruction.Length + item.Result!.SizeBytes + 32;
    }

    private async Task<SwarmTask?> SourceAsync(SwarmDocument document, SwarmParticipant member, long number, CancellationToken token)
    {
        var task = SwarmRounds.AllTasks(document.State).SingleOrDefault(item => item.ParticipantId == member.Id && item.Result?.Number == number);
        if (task is null)
        {
            var id = await _store.RevisionIdAsync(document.WorkspaceId, member.ArtifactId, number, token) ?? throw new SwarmNotFoundException();
            task = await _artifacts.ArchivedMetadataAsync(document, id, token);
        }

        if (task.ParticipantId != member.Id || task.Result?.Number != number)
        {
            throw new SwarmNotFoundException();
        }

        return task.Status == "Completed" && task.Access is not null && SwarmAssignments.Authorized(document.State, task) ? task : null;
    }

    internal static void Validate(SwarmStep step, SwarmAnswer answer)
    {
        if (answer.FinishReason != "stop" || string.IsNullOrWhiteSpace(answer.Content) || answer.Content.Length > step.MaxChars
            || answer.OutputTokens > step.MaxOutputTokens || answer.Content.Contains('\0', StringComparison.Ordinal)
            || ConversationSummarizer.IsInputEcho(answer.Content) || string.Equals(answer.Content.Trim(), step.Input, StringComparison.Ordinal))
        {
            throw new SwarmValidationException("A complete, bounded response is required to advance the cursor.");
        }
    }

    internal static void Publish(SwarmDocument document, SwarmTask task, SwarmStep step, SwarmAnswer answer)
    {
        var state = document.State;
        var member = SwarmAssignments.Participant(state, task.ParticipantId);
        var prior = task.Maintenance is null ? member.Memory : task.Progress;
        if (prior?.Digest != step.PriorDigest || !SwarmAccessRules.Valid(state, step.Access))
        {
            throw new SwarmValidationException("An input to the private summary changed.");
        }

        var cursor = new SwarmMemoryCursor
        {
            Through = step.End == step.Total ? step.Number : step.Number - 1,
            Offset = step.End == step.Total ? 0 : step.End,
            SourceId = step.SourceId,
            Digest = Hash(answer.Content),
            Length = answer.Content.Length,
            FinishReason = answer.FinishReason!,
            Access = step.Access,
            Model = SwarmBindings.Model(state, member),
            Sequence = document.Version + 1,
            InputTokens = answer.InputTokens,
            OutputTokens = answer.OutputTokens,
            Timing = answer.Timing,
            Omitted = step.Omitted
        };
        var reading = new SwarmMemoryReading
        {
            Text = answer.Content,
            Cursor = cursor,
            InputDigest = Hash(step.Input),
            PriorDigest = step.PriorDigest,
            Start = step.Start,
            End = step.End,
            Total = step.Total
        };

        document.Records.Add(new SwarmRecord
        {
            Id = Guid.NewGuid(),
            ParentId = member.Id,
            Ordinal = cursor.Sequence,
            Kind = "Memory",
            Payload = JsonSerializer.SerializeToUtf8Bytes(reading)
        });
        if (task.Maintenance is null)
        {
            member.Memory = cursor;
        }
        else if (cursor.Through >= member.Head!.Number)
        {
            member.Memory = cursor;
            member.SkipThrough = 0;
            FinishMaintenance(state, task);
        }
        else
        {
            task.Progress = cursor;
        }

        Yield(state, task, answer);
    }

    private static void FinishMaintenance(SwarmState state, SwarmTask task)
    {
        state.Tasks = [.. state.Tasks.Where(item => item.Id != task.Id)];
        state.Status = state.Tasks.Any(item => item.Unfinished) ? "Paused" : "Completed";
    }

    internal static void Yield(SwarmState state, SwarmTask task, SwarmAnswer answer)
    {
        task.Status = "Ready";
        task.Access = null;
        task.HistoryTaskIds = [];
        task.DeliveryIds = [];
        task.StartedAtUtc = null;
        task.ExpiresAtUtc = null;
        task.QueuedAtUtc = null;
        task.Step = null;
        task.UsesMemory = false;
        RecordWindow(SwarmAssignments.Participant(state, task.ParticipantId), task, answer);

        if (state.Status == "Pausing" && !state.Tasks.Any(SwarmService.IsInFlight))
        {
            state.Status = SwarmRunControl.SettledStatus(state.Reason);
        }
        else if (state.Status == "Running" && state.Session is { } session && session.Attempts >= SwarmRunControl.Limit(session.Limits?.Attempts))
        {
            SwarmRunControl.Hold(state, "AttemptLimit");
        }
    }
}
