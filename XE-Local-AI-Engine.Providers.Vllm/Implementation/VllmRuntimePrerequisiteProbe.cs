namespace XE_Local_AI_Engine.Providers.Vllm.Implementation;

using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Python;
using XE_Local_AI_Engine.Providers.Python.Contracts;
using XE_Local_AI_Engine.Providers.Python.Implementation;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>
///     Reports whether this machine can run the managed vLLM runtime: Linux x64, exactly one NVIDIA GPU of compute
///     capability 8.0+ (via <c>nvidia-smi</c>), a CUDA-13 driver, free disk, the lockfile and a C compiler. Read-only.
/// </summary>
/// <remarks>
///     Platform, GPU count, compute capability and driver decide <see cref="VllmRuntimePrerequisiteReport.Supported" />;
///     disk, lockfile and compiler only gate an install now. Two or more GPUs are unsupported: the server binds one UUID
///     and the fit check reads one device.
/// </remarks>
internal sealed class VllmRuntimePrerequisiteProbe : IVllmRuntimePrerequisiteProbe
{
    /// <summary>The installed environment measured 19 GB with its uv cache hardlinked on the same volume; the rest is update headroom.</summary>
    internal const long RequiredFreeDiskBytes = 24L * 1024 * 1024 * 1024;

    /// <summary>The CUDA 13.0 driver floor (Linux 580.65.06, Windows and WSL 580.88): the cu130 torch build needs it.</summary>
    internal const int MinimumDriverMajor = 580;

    /// <summary>The runtime floor, Ampere: bf16 needs it, and no model the runtime serves runs below it.</summary>
    internal static readonly Version MinimumComputeCapability = new(8, 0);

    /// <summary>What the runner returns when the program is not on the path: it starts it through <c>setsid -w</c>, which exits 127 on ENOENT.</summary>
    internal const int NvidiaSmiNotFoundExitCode = 127;

    private static readonly TimeSpan NvidiaSmiTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CompilerProbeTimeout = TimeSpan.FromSeconds(10);
    private static readonly string[] CCompilers = ["cc", "gcc", "clang"];

    private readonly Architecture _architecture;
    private readonly IFreeSpaceProbe _freeSpace;
    private readonly bool _isLinux;
    private readonly VllmRuntimeLayout _layout;
    private readonly IPythonToolRunner _runner;

    public VllmRuntimePrerequisiteProbe(IPythonToolRunner runner, IFreeSpaceProbe freeSpace, VllmRuntimeLayout layout)
        : this(runner, freeSpace, layout, OperatingSystem.IsLinux(), RuntimeInformation.OSArchitecture)
    {
    }

    /// <summary>Test seam: an explicit OS and architecture, so the unsupported branches run on any host.</summary>
    internal VllmRuntimePrerequisiteProbe(IPythonToolRunner runner,
        IFreeSpaceProbe freeSpace,
        VllmRuntimeLayout layout,
        bool isLinux,
        Architecture architecture)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(freeSpace);
        ArgumentNullException.ThrowIfNull(layout);
        _runner = runner;
        _freeSpace = freeSpace;
        _layout = layout;
        _isLinux = isLinux;
        _architecture = architecture;
    }

    public async Task<VllmRuntimePrerequisiteReport> ProbeAsync(CancellationToken ct)
    {
        var items = new List<SourceBuildPrerequisiteRow>();
        var platformSupported = _isLinux && _architecture == Architecture.X64;
        var platformDetail = "Running on Linux x64.";
        if (!_isLinux)
        {
            platformDetail = "The managed vLLM runtime is available on Linux only.";
        }
        else if (!platformSupported)
        {
            platformDetail = "The managed vLLM runtime needs an x64 CPU; this machine is not x64.";
        }

        items.Add(Row(VllmRuntimePrerequisiteKeys.Platform, platformSupported, platformDetail));

        VllmGpu? gpu = null;
        var gpuQueryFailed = false;
        if (platformSupported)
        {
            var gpus = await QueryGpusAsync(ct).ConfigureAwait(false);
            gpuQueryFailed = gpus is null;
            gpu = EvaluateGpus(gpus, items);
        }
        else
        {
            items.Add(Row(VllmRuntimePrerequisiteKeys.NvidiaGpu, satisfied: false, "The GPU was not checked on an unsupported platform."));
            items.Add(Row(VllmRuntimePrerequisiteKeys.NvidiaDriver, satisfied: false, "The NVIDIA driver was not checked on an unsupported platform."));
        }

        items.Add(ProbeDisk());
        items.Add(ProbeLockfile());
        items.Add(platformSupported
            ? await ProbeCCompilerAsync(ct).ConfigureAwait(false)
            : Row(VllmRuntimePrerequisiteKeys.CCompiler, satisfied: false, "The C compiler was not checked on an unsupported platform."));

        return new VllmRuntimePrerequisiteReport
        {
            // A failed query proves nothing unsupported; the GPU row says it failed and the next probe retries.
            Supported = gpu is not null || gpuQueryFailed,
            CanInstall = items.TrueForAll(static item => item.Satisfied),
            Items = items,
            Gpu = gpu,
            GpuQueryFailed = gpuQueryFailed
        };
    }

    /// <summary>Adds the GPU and driver rows for the parsed <c>nvidia-smi</c> answer (null: the query failed); returns the GPU when it is supported.</summary>
    internal static VllmGpu? EvaluateGpus(IReadOnlyList<VllmGpu>? gpus, List<SourceBuildPrerequisiteRow> items)
    {
        if (gpus is null)
        {
            items.Add(Row(VllmRuntimePrerequisiteKeys.NvidiaGpu, satisfied: false,
                "The NVIDIA GPU query (nvidia-smi) failed, so the GPU was not checked. It is retried on the next status check."));
            items.Add(Row(VllmRuntimePrerequisiteKeys.NvidiaDriver, satisfied: false, "The NVIDIA driver was not checked because the GPU query failed."));
            return null;
        }

        if (gpus.Count == 0)
        {
            items.Add(Row(VllmRuntimePrerequisiteKeys.NvidiaGpu, satisfied: false, "No NVIDIA GPU was detected. The managed vLLM runtime needs one."));
            items.Add(Row(VllmRuntimePrerequisiteKeys.NvidiaDriver, satisfied: false, "No NVIDIA driver was detected."));
            return null;
        }

        if (gpus.Count > 1)
        {
            items.Add(Row(VllmRuntimePrerequisiteKeys.NvidiaGpu,
                satisfied: false,
                $"{gpus.Count.ToString(CultureInfo.InvariantCulture)} NVIDIA GPUs were found; multi-GPU nodes are not supported."));
            items.Add(Row(VllmRuntimePrerequisiteKeys.NvidiaDriver, satisfied: false, "The driver was not checked on a multi-GPU node."));
            return null;
        }

        var gpu = gpus[0];

        // ParseGpus admits only a parsable capability, so a false TryParse here is a hand-built GPU below any floor.
        var capabilitySupported = Version.TryParse(gpu.ComputeCapability, out var capability) && capability >= MinimumComputeCapability;
        items.Add(Row(VllmRuntimePrerequisiteKeys.NvidiaGpu,
            capabilitySupported,
            capabilitySupported
                ? $"One NVIDIA GPU, compute capability {gpu.ComputeCapability}, {gpu.MemoryTotalMiB.ToString(CultureInfo.InvariantCulture)} MiB."
                : $"vLLM needs an Ampere (compute capability {MinimumComputeCapability}) or newer GPU; this GPU reports {gpu.ComputeCapability}."));
        var driverMajor = DriverMajor(gpu.DriverVersion);
        var driverSupported = driverMajor >= MinimumDriverMajor;
        items.Add(Row(VllmRuntimePrerequisiteKeys.NvidiaDriver,
            driverSupported,
            driverSupported
                ? $"NVIDIA driver {gpu.DriverVersion} supports CUDA 13."
                : $"NVIDIA driver {gpu.DriverVersion} is too old; CUDA 13 needs driver {MinimumDriverMajor.ToString(CultureInfo.InvariantCulture)} or newer."));
        return capabilitySupported && driverSupported ? gpu : null;
    }

    /// <summary>
    ///     Parses <c>uuid, compute_cap, memory.total, driver_version</c> CSV lines (<c>noheader,nounits</c>); null when a line is
    ///     malformed, including a compute capability that is not <c>major.minor</c>: an unreadable answer is a failed query.
    /// </summary>
    internal static IReadOnlyList<VllmGpu>? ParseGpus(IReadOnlyList<string> lines)
    {
        var gpus = new List<VllmGpu>();
        foreach (var line in lines.Where(static line => !string.IsNullOrWhiteSpace(line)))
        {
            var fields = line.Split(',', StringSplitOptions.TrimEntries);
            if (fields.Length != 4
                || !fields[0].StartsWith("GPU-", StringComparison.Ordinal)
                || !Version.TryParse(fields[1], out _)
                || !long.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var memory))
            {
                return null;
            }

            gpus.Add(new VllmGpu
            {
                Uuid = fields[0],
                ComputeCapability = fields[1],
                MemoryTotalMiB = memory,
                DriverVersion = fields[3]
            });
        }

        return gpus;
    }

    private static int DriverMajor(string driverVersion)
    {
        var major = driverVersion.Split('.')[0];
        return int.TryParse(major, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    private async Task<IReadOnlyList<VllmGpu>?> QueryGpusAsync(CancellationToken ct)
    {
        var lines = new List<string>();
        try
        {
            var exitCode = await _runner.RunAsync("nvidia-smi",
                ["--query-gpu=uuid,compute_cap,memory.total,driver_version", "--format=csv,noheader,nounits"],
                ManagedPythonEnvironment.BuildAllowlisted(),
                AppContext.BaseDirectory,
                lines.Add,
                NvidiaSmiTimeout,
                ct).ConfigureAwait(false);
            return exitCode switch
            {
                0 => ParseGpus(lines),

                // No nvidia-smi is no NVIDIA driver: a confirmed answer, not a failed query.
                NvidiaSmiNotFoundExitCode => [],
                _ => null
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is ManagedPythonException or IOException or UnauthorizedAccessException or InvalidOperationException
                                              or Win32Exception)
        {
            // Nothing ran or nothing came back: the query failed. The runner wraps start failures, and a missing setsid is an InvalidOperationException.
            return null;
        }
    }

    private SourceBuildPrerequisiteRow ProbeDisk()
    {
        var required = FormatGigabytes(RequiredFreeDiskBytes);
        try
        {
            var available = _freeSpace.GetAvailableFreeBytes(_layout.Root);
            return available >= RequiredFreeDiskBytes
                ? Row(VllmRuntimePrerequisiteKeys.FreeDisk, satisfied: true, $"{FormatGigabytes(available)} free ({required} required).")
                : Row(VllmRuntimePrerequisiteKeys.FreeDisk, satisfied: false, $"Only {FormatGigabytes(available)} free; {required} is required.");
        }
        catch (Exception exception)
            when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return Row(VllmRuntimePrerequisiteKeys.FreeDisk, satisfied: false, "The free disk space could not be determined.");
        }
    }

    private SourceBuildPrerequisiteRow ProbeLockfile()
    {
        return File.Exists(_layout.ShippedLockfilePath) && File.Exists(_layout.ShippedProjectPath)
            ? Row(VllmRuntimePrerequisiteKeys.Lockfile, satisfied: true, "The pinned vLLM runtime lockfile is present.")
            : Row(VllmRuntimePrerequisiteKeys.Lockfile, satisfied: false, "The pinned vLLM runtime lockfile is missing from this installation.");
    }

    // Triton compiles its CUDA launcher with the first cc it finds when the server first loads a model; without one serving fails.
    private async Task<SourceBuildPrerequisiteRow> ProbeCCompilerAsync(CancellationToken ct)
    {
        foreach (var compiler in CCompilers)
        {
            try
            {
                var exitCode = await _runner.RunAsync(compiler,
                    ["--version"],
                    ManagedPythonEnvironment.BuildAllowlisted(),
                    AppContext.BaseDirectory,
                    static _ => { },
                    CompilerProbeTimeout,
                    ct).ConfigureAwait(false);
                if (exitCode == 0)
                {
                    return Row(VllmRuntimePrerequisiteKeys.CCompiler, satisfied: true, $"C compiler found: {compiler}.");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is ManagedPythonException or IOException or UnauthorizedAccessException)
            {
                // Not on PATH: try the next name.
            }
        }

        return Row(VllmRuntimePrerequisiteKeys.CCompiler,
            satisfied: false,
            "No C compiler (cc, gcc or clang) was found. Triton needs one to compile its GPU kernels; install gcc.");
    }

    private static SourceBuildPrerequisiteRow Row(string key, bool satisfied, string detail)
    {
        return new SourceBuildPrerequisiteRow
        {
            Key = key,
            Satisfied = satisfied,
            Detail = detail
        };
    }

    private static string FormatGigabytes(long bytes)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1024 * 1024 * 1024):0.#} GiB");
    }
}
