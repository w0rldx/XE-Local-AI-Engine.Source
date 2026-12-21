namespace XE_Local_AI_Engine.Client.Services.Runtimes.Llama;

using System.Collections.Concurrent;
using System.Globalization;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Inference;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;

/// <summary>
///     The llama.cpp launch-options facet (<see cref="LlamaLaunchOptionSchema" />) and the one reader of the stored
///     per-model thread counts.
/// </summary>
/// <remarks>
///     Values are range-checked on write and again by <see cref="GetEffectiveThreadsAsync" /> on every read, so a value
///     stored out of range (written directly, or on a host with fewer cores) is never launched. Singleton: the store is
///     scoped, so each call opens its own scope. Keys are artifact keys, matched as the <c>NOCASE</c> table does. A write
///     and a model deletion's reset run one at a time, and a write needs the model in the registry, so options saved for a
///     model never outlive its deletion.
/// </remarks>
public sealed class LlamaCppLaunchOptions : IRuntimeLaunchOptions
{
    /// <summary>Shown with the options: the raw llama-server arguments of earlier versions were dropped, not converted.</summary>
    public const string ReplacedNotice =
        "Custom llama-server arguments were replaced by typed options in this version; earlier arguments were not carried over.";

    /// <summary>Shown beside <c>threads</c> when the model has a frozen GPU profile, which a thread change makes stale.</summary>
    public const string FrozenProfileNotice = "Changing threads makes this model's tuned profile stale; it auto-fits until profiled again.";

    private readonly ILogger<LlamaCppLaunchOptions> _logger;
    private readonly IMachineKeyProvider _machineKeyProvider;
    private readonly IGgufModelRegistry _registry;
    private readonly IServiceScopeFactory _scopeFactory;

    private readonly ConcurrentDictionary<string, byte> _warnedValues = new(StringComparer.Ordinal);

    // Static: one facet per host, and a gate held only around one row write needs no disposal.
    private static readonly SemaphoreSlim Writes = new(1, 1);

    public LlamaCppLaunchOptions(IServiceScopeFactory scopeFactory,
        IMachineKeyProvider machineKeyProvider,
        IGgufModelRegistry registry,
        ILogger<LlamaCppLaunchOptions> logger)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(machineKeyProvider);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(logger);
        _scopeFactory = scopeFactory;
        _machineKeyProvider = machineKeyProvider;
        _registry = registry;
        _logger = logger;
    }

    /// <inheritdoc />
    public string RuntimeId => RuntimeIds.LlamaCpp;

    /// <inheritdoc />
    public LaunchOptionSchema SchemaFor(string artifactKey) =>
        LlamaLaunchOptionSchema.Schema;

    /// <summary>
    ///     The model's per-model thread counts as a launch may use them: each stored value inside 1..logical cores,
    ///     anything else automatic (<see langword="null" />), with one warning per rejected value and process.
    /// </summary>
    public async Task<ModelThreadValues> GetEffectiveThreadsAsync(string artifactKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactKey);

        await using var scope = _scopeFactory.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<IModelLaunchOptionsStore>().GetAsync(artifactKey, ct);
        if (row is null)
        {
            return ModelThreadValues.None;
        }

        return new ModelThreadValues
        {
            Threads = InRangeOrNull(artifactKey, LlamaLaunchOptionSchema.Threads, row.Threads),
            ThreadsBatch = InRangeOrNull(artifactKey, LlamaLaunchOptionSchema.ThreadsBatch, row.ThreadsBatch)
        };
    }

    /// <summary>
    ///     The stored launch inputs a verification key derives from, read as stored and never judged: the effective thread pair
    ///     and the model's profile row for <paramref name="role" /> on <paramref name="variant" />.
    /// </summary>
    /// <remarks>Cheap enough for every badge read: two row reads, no hardware probe.</remarks>
    internal async Task<StoredLaunchInputs> ReadStoredInputsAsync(string artifactKey, ModelRole role, GpuVariant variant, CancellationToken ct)
    {
        var threads = await GetEffectiveThreadsAsync(artifactKey, ct);
        var machineKey = await _machineKeyProvider.GetMachineKeyAsync(ct);
        await using var scope = _scopeFactory.CreateAsyncScope();
        return new StoredLaunchInputs
        {
            Threads = threads,
            Profile = await scope.ServiceProvider.GetRequiredService<IInferenceProfileStore>()
                                 .GetByKeyAsync(machineKey, artifactKey, (int)role, InferenceBackends.FromVariant(variant), ct)
        };
    }

    /// <inheritdoc />
    public async Task<LaunchOptionValues> GetAsync(string artifactKey, CancellationToken ct)
    {
        var threads = await GetEffectiveThreadsAsync(artifactKey, ct);
        List<LaunchOptionMessage> notices =
        [
            new()
            {
                Message = ReplacedNotice
            }
        ];
        if (await HasFrozenGpuProfileAsync(artifactKey, ct))
        {
            notices.Add(new LaunchOptionMessage
            {
                Key = LlamaLaunchOptionSchema.Threads,
                Message = FrozenProfileNotice
            });
        }

        return new LaunchOptionValues
        {
            Values = new Dictionary<string, LaunchOptionValue>(StringComparer.Ordinal)
            {
                [LlamaLaunchOptionSchema.Threads] = new()
                {
                    WholeNumber = threads.Threads
                },
                [LlamaLaunchOptionSchema.ThreadsBatch] = new()
                {
                    WholeNumber = threads.ThreadsBatch
                }
            },
            Notices = notices
        };
    }

    /// <inheritdoc />
    /// <remarks>The values replace the stored set: a field left out or sent without a value is automatic.</remarks>
    /// <exception cref="ArgumentException"><paramref name="artifactKey" /> names no llama.cpp model on this node.</exception>
    public async Task<LaunchOptionValidation> SetAsync(string artifactKey, LaunchOptionValues values, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactKey);
        ArgumentNullException.ThrowIfNull(values);

        var errors = new List<LaunchOptionMessage>();
        int? threads = null;
        int? threadsBatch = null;
        foreach (var (key, value) in values.Values)
        {
            switch (key)
            {
                case LlamaLaunchOptionSchema.Threads:
                    threads = ValidateThreadCount(key, value, errors);
                    break;
                case LlamaLaunchOptionSchema.ThreadsBatch:
                    threadsBatch = ValidateThreadCount(key, value, errors);
                    break;
                default:
                    errors.Add(new LaunchOptionMessage
                    {
                        Key = key,
                        Message = "This runtime has no such launch option."
                    });
                    break;
            }
        }

        if (errors.Count == 0)
        {
            await Writes.WaitAsync(ct);
            try
            {
                // Checked under the gate a deletion's reset takes: a model deleted before this write is refused, one deleted after it loses the row.
                _ = await _registry.FindAsync(artifactKey, ct) ?? throw new ArgumentException("Not a llama.cpp model on this node.", nameof(artifactKey));
                await using var scope = _scopeFactory.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IModelLaunchOptionsStore>().UpsertAsync(artifactKey, threads, threadsBatch, ct);
            }
            finally
            {
                Writes.Release();
            }
        }

        return new LaunchOptionValidation
        {
            Errors = errors,
            Warnings = []
        };
    }

    /// <inheritdoc />
    public Task ResetAsync(string artifactKey, CancellationToken ct) =>
        DeleteRowAsync(artifactKey, keepForReinstall: false, ct);

    /// <summary>A deleted model's reset, skipped while the registry holds its name ignoring case: the row is keyed <c>NOCASE</c>, so that install owns it.</summary>
    /// <remarks>Checked under the gate <see cref="SetAsync" /> takes, so a re-import's save cannot land between the check and the delete.</remarks>
    internal Task ForgetUnlessReinstalledAsync(string artifactKey, CancellationToken ct) =>
        DeleteRowAsync(artifactKey, keepForReinstall: true, ct);

    private async Task DeleteRowAsync(string artifactKey, bool keepForReinstall, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactKey);

        await Writes.WaitAsync(ct);
        try
        {
            // OrdinalIgnoreCase folds at least what SQLite NOCASE folds (ASCII), so it errs toward keeping a replacement's row.
            if (keepForReinstall && (await _registry.ListAsync(ct)).Any(entry => string.Equals(entry.ModelName, artifactKey, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            await using var scope = _scopeFactory.CreateAsyncScope();
            _ = await scope.ServiceProvider.GetRequiredService<IModelLaunchOptionsStore>().DeleteAsync(artifactKey, ct);
        }
        finally
        {
            Writes.Release();
        }
    }

    private static int? ValidateThreadCount(string key, LaunchOptionValue? value, List<LaunchOptionMessage> errors)
    {
        if (value is null)
        {
            return null;
        }

        if (value.DecimalNumber is not null || value.Choice is not null || value.Choices is not null || value.Boolean is not null)
        {
            errors.Add(new LaunchOptionMessage
            {
                Key = key,
                Message = "Thread counts are whole numbers."
            });
            return null;
        }

        if (value.WholeNumber is not { } count)
        {
            return null;
        }

        if (!LlamaLaunchOptionSchema.IsInRange(count))
        {
            errors.Add(new LaunchOptionMessage
            {
                Key = key,
                Message = string.Create(CultureInfo.InvariantCulture,
                    $"Thread counts range from {LlamaLaunchOptionSchema.MinimumThreads} to {LlamaLaunchOptionSchema.MaximumThreads} on this node.")
            });
            return null;
        }

        return (int)count;
    }

    private int? InRangeOrNull(string artifactKey, string key, int? stored)
    {
        if (stored is not { } value || LlamaLaunchOptionSchema.IsInRange(value))
        {
            return stored;
        }

        if (_warnedValues.TryAdd(string.Join('\u001f', artifactKey, key, value.ToString(CultureInfo.InvariantCulture)), 0))
        {
            _logger.LogWarning("Ignoring the stored {Option} value {Value} of model {Model}: it is outside 1..{Maximum} on this node, so the launch uses the automatic value.",
                key,
                value,
                artifactKey,
                LlamaLaunchOptionSchema.MaximumThreads);
        }

        return null;
    }

    private async Task<bool> HasFrozenGpuProfileAsync(string artifactKey, CancellationToken ct)
    {
        var machineKey = await _machineKeyProvider.GetMachineKeyAsync(ct);
        await using var scope = _scopeFactory.CreateAsyncScope();
        var profiles = await scope.ServiceProvider.GetRequiredService<IInferenceProfileStore>().ListAsync(ct);
        return profiles.Any(profile => profile.Status == InferenceProfileStatus.Frozen
                                       && string.Equals(profile.MachineKey, machineKey, StringComparison.Ordinal)
                                       && string.Equals(profile.ModelName, artifactKey, StringComparison.OrdinalIgnoreCase)
                                       && !string.Equals(profile.Backend, InferenceBackends.Cpu, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>What <see cref="ReadStoredInputsAsync" /> read.</summary>
    internal sealed record StoredLaunchInputs
    {
        public required ModelThreadValues Threads { get; init; }

        public required InferenceProfileRecord? Profile { get; init; }
    }
}
