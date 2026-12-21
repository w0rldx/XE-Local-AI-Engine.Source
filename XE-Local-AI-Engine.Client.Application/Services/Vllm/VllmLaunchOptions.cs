namespace XE_Local_AI_Engine.Client.Services.Vllm;

using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;
using XE_Local_AI_Engine.Client.Services.Vllm.ModelConfig;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>
///     The managed vLLM runtime's launch options: an added model's settings, edited through
///     <see cref="VllmModelStore.UpdateCustomOverridesAsync" />, which checks them against this GPU and clears the verification on a change.
/// </summary>
/// <remarks>A catalog model's settings are listed, not editable. The GPU memory share is the one automatic value: absent, the estimate applies.</remarks>
public sealed class VllmLaunchOptions : IRuntimeLaunchOptions
{
    public const string MaxModelLen = "max-model-len";
    public const string MaxNumSeqs = "max-num-seqs";
    public const string GpuMemoryGiB = "gpu-memory-gib";
    public const string ToolParser = "tool-parser";
    public const string ReasoningParser = "reasoning-parser";
    public const string Capabilities = "capabilities";

    private static readonly LaunchOptionSchema Fixed = new()
    {
        Fields =
        [
            Field(MaxModelLen, LaunchOptionKind.WholeNumber, nullable: false, VllmFootprintEstimator.MinContext),
            Field(MaxNumSeqs, LaunchOptionKind.WholeNumber, nullable: false, 1, VllmFootprintEstimator.MaxSequences),
            Field(GpuMemoryGiB, LaunchOptionKind.DecimalNumber, nullable: true),
            Field(ToolParser, LaunchOptionKind.Enum, nullable: true, choices: Names<VllmToolParser>(static parser => VllmCatalog.ToolParserName(parser))),
            Field(ReasoningParser, LaunchOptionKind.Enum, nullable: true, choices: Names<VllmReasoningParser>(static parser => VllmCatalog.ReasoningParserName(parser))),
            Field(Capabilities, LaunchOptionKind.EnumSet, nullable: false, choices: Names<VllmModelCapabilities>(static capability => capability.ToString()))
        ]
    };

    private readonly VllmCustomModelFacade _custom;
    private readonly VllmModelStore _models;

    public VllmLaunchOptions(VllmCustomModelFacade custom, VllmModelStore models)
    {
        ArgumentNullException.ThrowIfNull(custom);
        ArgumentNullException.ThrowIfNull(models);
        _custom = custom;
        _models = models;
    }

    public string RuntimeId => RuntimeIds.Vllm;

    public LaunchOptionSchema SchemaFor(string artifactKey) =>
        Fixed;

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="artifactKey" /> names no vLLM model on this node.</exception>
    public Task<LaunchOptionValues> GetAsync(string artifactKey, CancellationToken ct)
    {
        var row = RowOrThrow(artifactKey);
        var entry = row.Entry;
        var values = new Dictionary<string, LaunchOptionValue>(StringComparer.Ordinal)
        {
            [MaxModelLen] = new()
            {
                WholeNumber = entry.MaxModelLen
            },
            [MaxNumSeqs] = new()
            {
                WholeNumber = entry.MaxNumSeqs
            },
            [Capabilities] = new()
            {
                Choices =
                [
                    .. Enum.GetValues<VllmModelCapabilities>().Where(capability => capability != VllmModelCapabilities.None && entry.Capabilities.HasFlag(capability))
                           .Select(static capability => capability.ToString())
                ]
            }
        };
        if (row.Custom is not { GpuMemoryExplicit: false })
        {
            values[GpuMemoryGiB] = new LaunchOptionValue
            {
                DecimalNumber = entry.GpuMemoryGiB
            };
        }

        if (VllmCatalog.ToolParserName(entry.ToolParser) is { } toolParser)
        {
            values[ToolParser] = new LaunchOptionValue
            {
                Choice = toolParser
            };
        }

        if (VllmCatalog.ReasoningParserName(entry.ReasoningParser) is { } reasoningParser)
        {
            values[ReasoningParser] = new LaunchOptionValue
            {
                Choice = reasoningParser
            };
        }

        return Task.FromResult(new LaunchOptionValues
        {
            Values = values,
            Editable = row.Custom is not null
        });
    }

    /// <inheritdoc />
    /// <remarks>The values are the whole set, not a delta: the context, sequence count and capabilities need a value; an absent parser is none.</remarks>
    /// <exception cref="ArgumentException"><paramref name="artifactKey" /> names no vLLM model on this node.</exception>
    public async Task<LaunchOptionValidation> SetAsync(string artifactKey, LaunchOptionValues values, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(values);
        var row = RowOrThrow(artifactKey);
        var errors = Validate(values.Values);
        if (row.Custom is null)
        {
            errors.Add(Message(key: null, "A catalog model's settings are fixed; only an added model's can be edited."));
        }

        if (errors.Count > 0)
        {
            return new LaunchOptionValidation
            {
                Errors = errors,
                Warnings = []
            };
        }

        var value = values.Values;
        var result = await _custom.UpdateAsync(row.Entry.Id, new VllmModelStore.CustomOverrides
        {
            MaxModelLen = (int)Math.Clamp(value[MaxModelLen].WholeNumber!.Value, 0, int.MaxValue),
            MaxNumSeqs = (int)Math.Clamp(value[MaxNumSeqs].WholeNumber!.Value, 0, int.MaxValue),
            GpuMemoryGiB = value.GetValueOrDefault(GpuMemoryGiB)?.DecimalNumber,
            ToolParser = value.GetValueOrDefault(ToolParser)?.Choice,
            ReasoningParser = value.GetValueOrDefault(ReasoningParser)?.Choice,
            Capabilities = value[Capabilities].Choices
        }, ct);
        return Validation(result, row.Verified, row.Entry.Id);
    }

    /// <inheritdoc />
    /// <remarks>An added model's GPU memory share goes back to the estimate; vLLM has no automatic value for its other settings, so they stay.</remarks>
    /// <exception cref="ArgumentException"><paramref name="artifactKey" /> names no vLLM model on this node.</exception>
    /// <exception cref="InvalidOperationException">The store refused the change; the message is user-safe.</exception>
    public async Task ResetAsync(string artifactKey, CancellationToken ct)
    {
        if (RowOrThrow(artifactKey).Custom is not { } definition)
        {
            return;
        }

        var result = await _custom.UpdateAsync(definition.Id, new VllmModelStore.CustomOverrides
        {
            MaxModelLen = definition.MaxModelLen,
            MaxNumSeqs = definition.MaxNumSeqs,
            GpuMemoryGiB = null,
            ToolParser = definition.ToolParser,
            ReasoningParser = definition.ReasoningParser,
            Capabilities = definition.Capabilities
        }, ct);
        if (result.Outcome != VllmActionOutcome.Completed)
        {
            throw new InvalidOperationException(result.Message ?? "The vLLM model's settings could not be reset.");
        }
    }

    private LaunchOptionValidation Validation(VllmActionResult result, bool wasVerified, string modelId)
    {
        if (result.Outcome != VllmActionOutcome.Completed)
        {
            return new LaunchOptionValidation
            {
                Errors = [Message(key: null, result.Message ?? "The settings were not saved.")],
                Warnings = []
            };
        }

        var warnings = new List<LaunchOptionMessage>();
        if (result.Message is { } warning)
        {
            warnings.Add(Message(GpuMemoryGiB, warning));
        }

        if (wasVerified && RowOrThrow(modelId) is { Verified: false })
        {
            warnings.Add(Message(key: null, "The launch changed, so the model is no longer verified. Verify it again."));
        }

        return new LaunchOptionValidation
        {
            Errors = [],
            Warnings = warnings
        };
    }

    private static List<LaunchOptionMessage> Validate(IReadOnlyDictionary<string, LaunchOptionValue> values)
    {
        var errors = values.Keys.Where(key => Fixed.Fields.All(field => field.Key != key)).Select(static key => Message(key, "This option is not known.")).ToList();
        foreach (var field in Fixed.Fields)
        {
            var value = values.GetValueOrDefault(field.Key);
            var set = field.Kind switch
            {
                LaunchOptionKind.WholeNumber => value?.WholeNumber is not null,
                LaunchOptionKind.DecimalNumber => value?.DecimalNumber is not null,
                LaunchOptionKind.Enum => value?.Choice is not null,
                _ => value?.Choices is not null
            };
            // A value in another kind's member is a mistake, never the automatic value its absent member would read as.
            if (value is not null && PopulatedMembers(value) > (set ? 1 : 0))
            {
                errors.Add(Message(field.Key, "This value is not of the option's kind."));
            }
            else if (!set && !field.Nullable)
            {
                errors.Add(Message(field.Key, "This option needs a value."));
            }
            else if ((value?.Choice is { } choice && !field.Choices.Contains(choice, StringComparer.Ordinal))
                     || (value?.Choices?.Any(item => !field.Choices.Contains(item, StringComparer.Ordinal)) ?? false))
            {
                errors.Add(Message(field.Key, "This value is not one of the option's choices."));
            }
        }

        return errors;
    }

    private static int PopulatedMembers(LaunchOptionValue value) =>
        (value.WholeNumber is null ? 0 : 1) + (value.DecimalNumber is null ? 0 : 1) + (value.Choice is null ? 0 : 1) + (value.Choices is null ? 0 : 1)
        + (value.Boolean is null ? 0 : 1);

    private VllmModelRow RowOrThrow(string artifactKey) =>
        _models.GetStatus().Rows.FirstOrDefault(row => string.Equals(row.Entry.Id, artifactKey, StringComparison.Ordinal))
        ?? throw new ArgumentException("Not a vLLM model on this node.", nameof(artifactKey));

    private static LaunchOptionField Field(string key, LaunchOptionKind kind, bool nullable, double? minimum = null, double? maximum = null, IReadOnlyList<string>? choices = null) =>
        new()
        {
            Key = key,
            Kind = kind,
            Nullable = nullable,
            Minimum = minimum,
            Maximum = maximum,
            Choices = choices ?? []
        };

    private static string[] Names<TEnum>(Func<TEnum, string?> name)
        where TEnum : struct, Enum =>
        [.. Enum.GetValues<TEnum>().Select(name).Where(static value => value is not null && value != "None").Select(static value => value!)];

    private static LaunchOptionMessage Message(string? key, string message) =>
        new()
        {
            Key = key,
            Message = message
        };
}
