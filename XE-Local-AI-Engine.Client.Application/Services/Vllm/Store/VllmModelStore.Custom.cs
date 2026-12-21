namespace XE_Local_AI_Engine.Client.Services.Vllm.Store;

using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;
using XE_Local_AI_Engine.Client.Services.Vllm.ModelConfig;
using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using static VllmActionRefusal;

// Operator-added models: the add under the candidate's own path lock, and the edit of their launch settings.
public sealed partial class VllmModelStore
{
    internal IDisposable? AcquireForConfirmation() =>
        _runtime.AcquireUseLockOrNull();

    private const string AlreadyAdded = "This model is already added; use its row.";

    private const string InCatalog = "This model is in the catalog; use its row.";

    private const string NoLongerAdded = "This model is no longer added.";

    private const string InvalidCombination =
        "These settings are not a valid combination: tools need a tool parser, reasoning needs a reasoning parser and the thinking switch, and vision is not supported.";

    /// <summary>Adds the operator-confirmed <paramref name="definition" /> and starts its download; its first <c>Downloading</c> record carries it.</summary>
    /// <remarks>
    ///     Validated again and the <paramref name="overrides" /> checked against this GPU; then, under the lock at the candidate's own
    ///     repo/revision path (no record names it yet), re-checked against the records and the catalog.
    /// </remarks>
    /// <returns><c>Started</c>, with a warning as the message when an explicit memory share is below the estimate; or a refusal.</returns>
    public async Task<VllmActionResult> AddCustomAsync(VllmCustomModelDefinition definition, CustomOverrides? overrides, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if ((definition.ValidateStructure() ?? definition.ValidateRow()) is { } invalid)
        {
            return Refused(VllmActionOutcome.Failed, invalid);
        }

        return _catalog.Any(entry => string.Equals(entry.Repo, definition.Repo, StringComparison.OrdinalIgnoreCase))
            ? Refused(VllmActionOutcome.Failed, InCatalog)
            : await StartDownloadCoreAsync(definition.ToEntry(), definition, overrides, ct);
    }

    /// <summary>
    ///     Replaces an operator-added model's launch settings under the model lock, checked as at add. A change stops the idle
    ///     server and clears the verification in one record write; an unchanged setting keeps it.
    /// </summary>
    /// <remarks>Refused while a transfer runs (it holds the lock), while deleting, while a turn holds the server, and for an invalid row.</remarks>
    /// <returns><c>Completed</c>, with a warning as the message when an explicit memory share is below the estimate; or a refusal.</returns>
    /// <exception cref="ArgumentException"><paramref name="modelId" /> is not a known model id.</exception>
    public async Task<VllmActionResult> UpdateCustomOverridesAsync(string modelId, CustomOverrides overrides, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        var entry = FindEntry(modelId) ?? throw new ArgumentException("Not a vLLM model.", nameof(modelId));
        if (await RecordsRefusalAsync(ct) is { } refused)
        {
            return refused;
        }

        if (!VllmCustomModelDefinition.IsCustomId(entry.Id))
        {
            return Refused(VllmActionOutcome.Failed, "Only an added model's settings can be edited.");
        }

        var report = await RefreshGpuAsync(ct);
        if (VllmLaunchIdentity.UnsupportedReason(entry, report) is { } unsupported)
        {
            return Refused(VllmActionOutcome.Unsupported, unsupported);
        }

        using var modelLock = await AcquireModelLockOrNullAsync(entry.Id, TimeSpan.Zero, ct);
        if (modelLock is null)
        {
            return Refused(VllmActionOutcome.Busy, "A download, verification or delete of this model is running.");
        }

        // Read under the lock: a delete may have finished meanwhile.
        if (RecordOf(entry.Id) is not { Custom: { } definition } record)
        {
            return Refused(VllmActionOutcome.Failed, NoLongerAdded);
        }

        if (record.State == VllmModelState.Deleting)
        {
            return Refused(VllmActionOutcome.Busy, "This model is being deleted.");
        }

        if (InvalidReasonOrNull(entry.Id) is { } invalid)
        {
            return Refused(VllmActionOutcome.Failed, invalid);
        }

        VllmCustomModelDefinition next;
        string? warning;
        try
        {
            next = WithOverrides(definition, overrides, report.Gpu!.MemoryTotalMiB, out warning);
        }
        catch (VllmModelRefusedException exception)
        {
            return Refused(VllmActionOutcome.Failed, exception.Message);
        }

        if (SameSettings(definition, next))
        {
            // Only whether the share is explicit changed: the launch is the same, so the pass stands.
            if (definition.GpuMemoryExplicit != next.GpuMemoryExplicit)
            {
                await WriteRecordAsync(entry.Id, record with
                {
                    Custom = next
                }, ct);
            }

            return new VllmActionResult
            {
                Outcome = VllmActionOutcome.Completed,
                Message = warning
            };
        }

        if (_stopper is not null && !await _stopper.TryStopServingAsync(entry.Id, IVllmModelServingStopper.EditReason, ct))
        {
            return Refused(VllmActionOutcome.Busy, "The model is serving a turn. Wait for it to finish, then edit again.");
        }

        // One write: the new settings never meet the old pass, so A then B then A again leaves the model unverified.
        await WriteRecordAsync(entry.Id, record with
        {
            Custom = next,
            Verification = null
        }, ct);
        await RefreshManagedAsync(ct);
        return new VllmActionResult
        {
            Outcome = VllmActionOutcome.Completed,
            Message = warning
        };
    }

    /// <summary>
    ///     <paramref name="definition" /> with <paramref name="overrides" />, checked server-side: the hard limits, the estimate at
    ///     the submitted settings on a card of <paramref name="gpuTotalMiB" />, and the parser and capability rules.
    /// </summary>
    /// <param name="warning">Set when an explicit memory share is below the estimate: accepted, and the load test decides.</param>
    /// <exception cref="VllmModelRefusedException">The settings break a limit, do not fit, or are not a valid combination.</exception>
    private static VllmCustomModelDefinition WithOverrides(VllmCustomModelDefinition definition, CustomOverrides overrides, long gpuTotalMiB, out string? warning)
    {
        var evaluation = VllmFootprintEstimator.Evaluate(definition.WeightBytes(), definition.ToKvShape(), definition.NativeMaxContext, gpuTotalMiB,
            overrides.MaxModelLen, overrides.MaxNumSeqs, overrides.GpuMemoryGiB);
        if (evaluation.Refusal is { } refusal)
        {
            throw new VllmModelRefusedException(refusal);
        }

        var next = definition with
        {
            MaxModelLen = evaluation.MaxModelLen,
            MaxNumSeqs = evaluation.MaxNumSeqs,
            GpuMemoryGiB = evaluation.GpuMemoryGiB,
            GpuMemoryExplicit = overrides.GpuMemoryGiB is not null,
            ToolParser = overrides.ToolParser,
            ReasoningParser = overrides.ReasoningParser,
            Capabilities = [.. (overrides.Capabilities ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]
        };
        warning = evaluation.Warning;
        return next.ValidateRow() is null ? next : throw new VllmModelRefusedException(InvalidCombination);
    }

    // The fields an edit sets; the record's equality compares the capability list by reference.
    private static bool SameSettings(VllmCustomModelDefinition a, VllmCustomModelDefinition b) =>
        a.MaxModelLen == b.MaxModelLen && a.MaxNumSeqs == b.MaxNumSeqs && Math.Abs(a.GpuMemoryGiB - b.GpuMemoryGiB) < 1e-9
        && string.Equals(a.ToolParser, b.ToolParser, StringComparison.Ordinal) && string.Equals(a.ReasoningParser, b.ReasoningParser, StringComparison.Ordinal)
        && a.Capabilities.Order(StringComparer.Ordinal).SequenceEqual(b.Capabilities.Order(StringComparer.Ordinal), StringComparer.Ordinal);

    /// <summary>
    ///     Why each custom record's row is invalid: its definition's own rule (<see cref="VllmCustomModelDefinition.ValidateRow" />), or a
    ///     repo this build's catalog serves, since a later catalog may adopt an added repo.
    /// </summary>
    private Dictionary<string, string> InvalidRowsOf(IReadOnlyDictionary<string, VllmModelRecord> records)
    {
        var invalid = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var record in records.Values)
        {
            if (record.Custom is { } custom && (custom.ValidateRow() ?? CatalogClashOrNull(custom)) is { } reason)
            {
                invalid[record.Id] = reason;
            }
        }

        return invalid;
    }

    private string? CatalogClashOrNull(VllmCustomModelDefinition definition) =>
        _catalog.Any(entry => string.Equals(entry.Repo, definition.Repo, StringComparison.OrdinalIgnoreCase))
            ? "This version's catalog now includes this repo, so the added model is not served. Delete it and use the catalog row."
            : null;

    /// <summary>Why the add of <paramref name="definition" /> is refused now, under its lock: the records are unusable, or its id or repo is recorded.</summary>
    private string? AddRefusalOrNull(VllmCustomModelDefinition definition)
    {
        lock (_state)
        {
            if (_recordsError is { } error)
            {
                return error;
            }

            if (_records.GetValueOrDefault(definition.Id) is { } held)
            {
                return string.Equals(held.Repo, definition.Repo, StringComparison.OrdinalIgnoreCase)
                    ? AlreadyAdded
                    : $"{held.Repo} is already added under the same id ({definition.Id}), so {definition.Repo} cannot be added on this node.";
            }

            return _records.Values.Any(record => string.Equals(record.Repo, definition.Repo, StringComparison.OrdinalIgnoreCase)) ? AlreadyAdded : null;
        }
    }

    /// <summary>The launch settings an operator sets for an added model; every field is the effective value, not a delta.</summary>
    public sealed class CustomOverrides
    {
        public required int MaxModelLen { get; init; }

        public required int MaxNumSeqs { get; init; }

        /// <summary>An explicit GPU memory share in GiB; <see langword="null" /> launches with the estimate at these settings.</summary>
        public double? GpuMemoryGiB { get; init; }

        /// <summary>The server's tool-parser name, or <see langword="null" /> for none.</summary>
        public string? ToolParser { get; init; }

        /// <summary>The server's reasoning-parser name, or <see langword="null" /> for none.</summary>
        public string? ReasoningParser { get; init; }

        /// <summary><see cref="VllmModelCapabilities" /> member names.</summary>
        public IReadOnlyList<string>? Capabilities { get; init; }
    }
}
