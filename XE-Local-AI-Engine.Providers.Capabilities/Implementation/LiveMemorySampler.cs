namespace XE_Local_AI_Engine.Providers.Capabilities.Implementation;

using System.Globalization;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Capabilities.Contracts;
using XE_Local_AI_Engine.Providers.Capabilities.Options;

/// <summary>
///     Live <see cref="ILiveMemorySampler" />: RAM from <c>/proc/meminfo</c> or a fresh Windows reading, VRAM from one
///     <c>nvidia-smi</c> row per GPU.
/// </summary>
/// <remarks>
///     Independent of <see cref="HardwareProfiler" />, whose cache model fit and invalidation depend on: nothing here
///     reads or writes it. VRAM is system-wide usage, not llama.cpp's per-process <c>--list-devices</c> budget. A probe
///     serves every caller that arrives within <see cref="CacheWindow" /> of its start, in flight or complete; a fresh
///     sample always starts one, which then serves the rest.
/// </remarks>
internal sealed class LiveMemorySampler : ILiveMemorySampler
{
    private const string NvidiaSmi = "nvidia-smi";
    private const long Mib = 1024L * 1024L;

    // Just under the gauge's 15 s poll: every tab and caller inside one poll cycle shares one nvidia-smi spawn, and on
    // Windows each spawn flashes a console host, so the cadence is the cost.
    internal static readonly TimeSpan CacheWindow = TimeSpan.FromSeconds(14);

    private readonly IHardwareProbeEnvironment _environment;
    private readonly Lock _gate = new();
    private readonly HardwareProfilerOptions _options;
    private readonly IProcessProbe _processProbe;
    private readonly TimeProvider _timeProvider;

    private Task<LiveMemorySample>? _probe;
    private DateTimeOffset _probeStartedAtUtc;

    public LiveMemorySampler(IProcessProbe processProbe,
        IHardwareProbeEnvironment environment,
        HardwareProfilerOptions options,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(processProbe);
        _processProbe = processProbe;
        ArgumentNullException.ThrowIfNull(environment);
        _environment = environment;
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public Task<LiveMemorySample> SampleAsync(CancellationToken ct)
    {
        return SharedProbe(fresh: false).WaitAsync(ct);
    }

    /// <inheritdoc />
    public Task<LiveMemorySample> SampleFreshAsync(CancellationToken ct)
    {
        return SharedProbe(fresh: true).WaitAsync(ct);
    }

    // The shared probe runs uncancelled, bounded by its own deadline, so one caller leaving never fails the others.
    private Task<LiveMemorySample> SharedProbe(bool fresh)
    {
        TaskCompletionSource<LiveMemorySample> pending;
        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            if (!fresh && _probe is { } existing
                       && (!existing.IsCompleted || (existing.IsCompletedSuccessfully && now - _probeStartedAtUtc < CacheWindow)))
            {
                return existing;
            }

            pending = new TaskCompletionSource<LiveMemorySample>(TaskCreationOptions.RunContinuationsAsynchronously);
            _probe = pending.Task;
            _probeStartedAtUtc = now;
        }

        _ = ProbeAsync(pending);
        return pending.Task;
    }

    private async Task ProbeAsync(TaskCompletionSource<LiveMemorySample> pending)
    {
        try
        {
            var (totalRam, availableRam) = HardwareProfiler.ProbeRam(_environment);
            var gpus = await ProbeGpusAsync().ConfigureAwait(false);
            pending.SetResult(new LiveMemorySample
            {
                TotalRamBytes = totalRam,
                AvailableRamBytes = availableRam,
                Gpus = gpus
            });
        }
        catch (Exception exception)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_probe, pending.Task))
                {
                    _probe = null;
                }
            }

            if (exception is OperationCanceledException cancelled)
            {
                pending.SetCanceled(cancelled.CancellationToken);
            }
            else
            {
                pending.SetException(exception);
                _ = pending.Task.Exception; // Every waiter may have left before this shared probe failed.
            }
        }
    }

    private async Task<IReadOnlyList<GpuMemorySample>> ProbeGpusAsync()
    {
        var result = await _processProbe
                           .RunAsync(NvidiaSmi,
                               ["--query-gpu=memory.total,memory.used,memory.free,utilization.gpu", "--format=csv,noheader,nounits"],
                               TimeSpan.FromSeconds(_options.HardwareProbeTimeoutSeconds),
                               CancellationToken.None)
                           .ConfigureAwait(false);

        // Missing tool, non-NVIDIA host, failed or timed-out probe: VRAM is unknown, which is an empty list, never zeros.
        return result is { TimedOut: false, ExitCode: 0 } ? ParseNvidiaCsv(result.StandardOutput) : [];
    }

    // Each GPU reports total, used and free MiB, plus optional device activity. A banner line has no comma and takes no
    // index; a malformed or partial device row keeps its index but is dropped, so later devices keep their numbering.
    private static List<GpuMemorySample> ParseNvidiaCsv(string stdout)
    {
        var gpus = new List<GpuMemorySample>();
        var index = 0;
        foreach (var line in stdout.Split('\n'))
        {
            var columns = line.Split(',');
            if (columns.Length < 2)
            {
                continue;
            }

            var deviceIndex = index++;
            if (columns.Length is 3 or 4
                && TryParseMib(columns[0], out var total)
                && total > 0
                && TryParseMib(columns[1], out var used)
                && TryParseMib(columns[2], out var free))
            {
                gpus.Add(new GpuMemorySample
                {
                    Index = deviceIndex,
                    TotalVramBytes = total,
                    UsedVramBytes = used,
                    AvailableVramBytes = free,
                    UtilizationPercent = columns.Length == 4 && int.TryParse(columns[3].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var percent)
                                                             && percent is >= 0 and <= 100
                        ? percent
                        : null
                });
            }
        }

        return gpus;
    }

    private static bool TryParseMib(string token, out long bytes)
    {
        if (long.TryParse(token.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var mib) && mib <= long.MaxValue / Mib)
        {
            bytes = mib * Mib;
            return true;
        }

        bytes = 0;
        return false;
    }
}
