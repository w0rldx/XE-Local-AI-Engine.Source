namespace XE_Local_AI_Engine.Tests.Providers.Capabilities;

using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Capabilities.Contracts;
using XE_Local_AI_Engine.Providers.Capabilities.Implementation;
using XE_Local_AI_Engine.Providers.Capabilities.Options;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     <see cref="HardwareProfiler" /> tests: Windows and Linux RAM/VRAM/vendor detection, the degrade-to-CPU path when
///     VRAM cannot be probed, the SINGLE consolidated <c>nvidia-smi</c> query (name+total+free, multi-GPU first-wins,
///     malformed-line skipping), the bounded-probe degrade (a killed/timed-out probe reuses the cached profile or the
///     CPU default and records the timeout metric), and the provider-neutral dependency gate. The process and
///     environment probe seams are faked so detection is exercised with canned output and no
///     real GPU, process spawn or platform pin.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class HardwareProfilerTests
{
    private const long Mib = 1024L * 1024L;
    private const long Kb = 1024L;

    [Test]
    public async Task HardwareProfiler_Linux_ParsesMemInfoAndNvidiaSmi()
    {
        const string memInfo = "MemTotal:       32830012 kB\nMemFree:         1000000 kB\nMemAvailable:   24000000 kB\n";
        var probe = new FakeProcessProbe().WithNvidiaCsv("NVIDIA GeForce RTX 4090, 24564, 8192\n");
        var environment = new FakeEnvironment
        {
            IsLinux = true,
            ProcMemInfo = memInfo,
            ProcessorCount = 16,
            FreeDiskBytes = 500L * 1024 * 1024 * 1024
        };

        var profiler = new HardwareProfiler(probe, environment, new HardwareProfilerOptions());
        var profile = await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);

        AssertEx.Equal(32830012L * Kb, profile.TotalRamBytes);
        AssertEx.Equal(24000000L * Kb, profile.AvailableRamBytes);
        AssertEx.Equal(GpuVendor.Nvidia, profile.GpuVendor);
        AssertEx.True(profile.VramKnown);
        AssertEx.Equal(24564L * Mib, profile.VramBytes!.Value);
        AssertEx.True(profile.GpuAccelAvailable);
        AssertEx.Equal(expected: 16, profile.CpuCores);
        AssertEx.Equal(500L * 1024 * 1024 * 1024, profile.FreeDiskBytes);
    }

    [Test]
    public async Task HardwareProfiler_Nvidia_SingleInvocation_ConsolidatedQuery()
    {
        // The former three sequential nvidia-smi calls (name, memory.total, memory.free) collapse into ONE
        // consolidated query — one process spawn per probe, all three fields in a single csv line.
        var probe = new FakeProcessProbe().WithNvidiaCsv("NVIDIA GeForce RTX 4090, 24564, 8192\n");
        var environment = new FakeEnvironment
        {
            IsLinux = true,
            ProcMemInfo = "MemTotal: 8 kB\nMemAvailable: 4 kB\n",
            ProcessorCount = 8
        };

        var profiler = new HardwareProfiler(probe, environment, new HardwareProfilerOptions());
        await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);

        AssertEx.Equal(expected: 1, probe.NvidiaCallCount);
        AssertEx.NotNull(probe.LastArguments);
        var query = string.Join(separator: ' ', probe.LastArguments!);
        AssertEx.True(query.Contains("name,memory.total,memory.free", StringComparison.Ordinal),
            "the single query must request name+total+free together.");
        AssertEx.True(query.Contains("noheader", StringComparison.Ordinal) && query.Contains("nounits", StringComparison.Ordinal),
            "csv,noheader,nounits keeps the figures bare integers.");
    }

    [Test]
    public async Task HardwareProfiler_Nvidia_ParsesFreeVram_AsAvailableVramBytes()
    {
        // nvidia-smi memory.free yields the free-VRAM baseline the capacity gate uses; it is reported in MiB like total.
        const string memInfo = "MemTotal:       32830012 kB\nMemAvailable:   24000000 kB\n";
        var probe = new FakeProcessProbe().WithNvidiaCsv("NVIDIA GeForce RTX 4090, 24564, 8192\n");
        var environment = new FakeEnvironment
        {
            IsLinux = true,
            ProcMemInfo = memInfo,
            ProcessorCount = 16
        };

        var profiler = new HardwareProfiler(probe, environment, new HardwareProfilerOptions());
        var profile = await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);

        AssertEx.Equal(24564L * Mib, profile.VramBytes!.Value);
        AssertEx.Equal(8192L * Mib, profile.AvailableVramBytes!.Value);
    }

    [Test]
    public async Task HardwareProfiler_Nvidia_WhenFreeColumnAbsent_LeavesAvailableVramNull()
    {
        // A row that carries only name+total (no free column) yields VramBytes but AvailableVramBytes null, so the
        // capacity gate falls back to total-VRAM math rather than trusting a missing free figure.
        const string memInfo = "MemTotal:       32830012 kB\nMemAvailable:   24000000 kB\n";
        var probe = new FakeProcessProbe().WithNvidiaCsv("NVIDIA GeForce RTX 4090, 24564\n"); // no free column.
        var environment = new FakeEnvironment
        {
            IsLinux = true,
            ProcMemInfo = memInfo,
            ProcessorCount = 16
        };

        var profiler = new HardwareProfiler(probe, environment, new HardwareProfilerOptions());
        var profile = await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);

        AssertEx.True(profile.VramKnown);
        AssertEx.Equal(24564L * Mib, profile.VramBytes!.Value);
        AssertEx.Null(profile.AvailableVramBytes);
    }

    [Test]
    public async Task HardwareProfiler_Nvidia_FreeVramZero_ReportsZeroNotUnknown()
    {
        // A GPU whose VRAM is fully held by another process reads memory.free = 0. Treating that as "unknown" let the
        // capacity gate fall back to total VRAM exactly when the card is full.
        var probe = new FakeProcessProbe().WithNvidiaCsv("NVIDIA GeForce RTX 5090, 32768, 0\n");
        var environment = new FakeEnvironment
        {
            IsLinux = true,
            ProcMemInfo = "MemTotal: 8 kB\nMemAvailable: 4 kB\n",
            ProcessorCount = 8
        };

        var profiler = new HardwareProfiler(probe, environment, new HardwareProfilerOptions());
        var profile = await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);

        AssertEx.Equal(32768L * Mib, profile.VramBytes!.Value);
        AssertEx.Equal(expected: 0L, profile.AvailableVramBytes);
    }

    [Test]
    public async Task HardwareProfiler_Nvidia_TwoGpus_FirstGpuWins()
    {
        // Multi-GPU emits one csv line per device; the first GPU's figures win (matching the former per-field probes'
        // "first parseable figure" semantics).
        const string memInfo = "MemTotal:       32830012 kB\nMemAvailable:   24000000 kB\n";
        var probe = new FakeProcessProbe().WithNvidiaCsv("NVIDIA GeForce RTX 4090, 24564, 8192\nNVIDIA RTX A6000, 49140, 40000\n");
        var environment = new FakeEnvironment
        {
            IsLinux = true,
            ProcMemInfo = memInfo,
            ProcessorCount = 16
        };

        var profiler = new HardwareProfiler(probe, environment, new HardwareProfilerOptions());
        var profile = await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);

        AssertEx.Equal(24564L * Mib, profile.VramBytes!.Value);
        AssertEx.Equal(8192L * Mib, profile.AvailableVramBytes!.Value);
    }

    [Test]
    public async Task HardwareProfiler_Nvidia_SkipsBannerAndMalformedRows_ParsesFirstUsableGpu()
    {
        // A leading warning banner (no csv columns) and a row whose total is unparseable are both scanned past; the first
        // row carrying a parseable total wins.
        const string memInfo = "MemTotal:       32830012 kB\nMemAvailable:   24000000 kB\n";
        var probe = new FakeProcessProbe()
            .WithNvidiaCsv("WARNING: infoROM is corrupted\nNVIDIA GeForce RTX 4090, [N/A], [N/A]\nNVIDIA GeForce RTX 4090, 24564, 8192\n");
        var environment = new FakeEnvironment
        {
            IsLinux = true,
            ProcMemInfo = memInfo,
            ProcessorCount = 16
        };

        var profiler = new HardwareProfiler(probe, environment, new HardwareProfilerOptions());
        var profile = await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);

        AssertEx.Equal(GpuVendor.Nvidia, profile.GpuVendor);
        AssertEx.True(profile.VramKnown);
        AssertEx.Equal(24564L * Mib, profile.VramBytes!.Value);
        AssertEx.Equal(8192L * Mib, profile.AvailableVramBytes!.Value);
    }

    [Test]
    public async Task HardwareProfiler_Linux_NoNvidia_UsesDrmVendor_AmdDegradesToCpu()
    {
        // AMD detected via /sys/class/drm vendor id, but Linux has no byte-accurate VRAM source → VRAM unknown ⇒ CPU mode.
        const string memInfo = "MemTotal:       16000000 kB\nMemAvailable:   12000000 kB\n";
        var probe = new FakeProcessProbe(); // nvidia-smi absent → returns null.
        var environment = new FakeEnvironment
        {
            IsLinux = true,
            ProcMemInfo = memInfo,
            DrmVendorIds = ["1002"],
            ProcessorCount = 8
        };

        var profiler = new HardwareProfiler(probe, environment, new HardwareProfilerOptions());
        var profile = await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);

        AssertEx.Equal(GpuVendor.Amd, profile.GpuVendor);
        AssertEx.False(profile.VramKnown);
        AssertEx.Null(profile.VramBytes);
        AssertEx.False(profile.GpuAccelAvailable);
    }

    [Test]
    public async Task HardwareProfiler_Windows_PrefersTheCurrentOsStatusToGcMemory()
    {
        var environment = new FakeEnvironment
        {
            IsWindows = true,
            OsMemoryStatus = new OsMemoryStatus(16384L * Mib, 6144L * Mib),
            TotalRamBytes = 1,
            AvailableRamBytes = 1
        };
        var profiler = new HardwareProfiler(new FakeProcessProbe(), environment, new HardwareProfilerOptions());

        var profile = await profiler.GetProfileAsync(forceRefresh: true, CancellationToken.None);

        AssertEx.Equal(16384L * Mib, profile.TotalRamBytes);
        AssertEx.Equal(6144L * Mib, profile.AvailableRamBytes);
    }

    [Test]
    public async Task HardwareProfiler_Windows_ReportsVramAndVendor()
    {
        // NVIDIA on Windows is covered by the shared nvidia-smi branch → VRAM parsed, vendor NVIDIA, GPU accel available.
        var probe = new FakeProcessProbe().WithNvidiaCsv("NVIDIA RTX A2000, 6144, 6000\n");
        var environment = new FakeEnvironment
        {
            IsWindows = true,
            TotalRamBytes = 34_359_738_368L,
            AvailableRamBytes = 20_000_000_000L,
            ProcessorCount = 12
        };

        var profiler = new HardwareProfiler(probe, environment, new HardwareProfilerOptions());
        var profile = await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);

        AssertEx.Equal(expected: 34_359_738_368L, profile.TotalRamBytes);
        AssertEx.Equal(GpuVendor.Nvidia, profile.GpuVendor);
        AssertEx.True(profile.VramKnown);
        AssertEx.Equal(6144L * Mib, profile.VramBytes!.Value);
        AssertEx.True(profile.GpuAccelAvailable);
    }

    [Test]
    public async Task HardwareProfiler_Windows_WhenNoAdapterSourceAnswers_DegradesToCpu()
    {
        // Neither nvidia-smi nor any adapter-description source answers, so there is nothing to name the vendor with.
        // Unknown + VramKnown:false + CPU mode is the always-correct floor.
        var probe = new FakeProcessProbe(); // every tool absent.
        var environment = new FakeEnvironment
        {
            IsWindows = true,
            TotalRamBytes = 16_000_000_000L,
            AvailableRamBytes = 10_000_000_000L,
            ProcessorCount = 8
        };

        var profiler = new HardwareProfiler(probe, environment, new HardwareProfilerOptions());
        var profile = await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);

        AssertEx.Equal(GpuVendor.Unknown, profile.GpuVendor);
        AssertEx.False(profile.VramKnown);
        AssertEx.False(profile.GpuAccelAvailable);
    }

    /// <summary>
    ///     The Windows vendor probe must not be a hardcoded <c>Unknown</c> stub, or an AMD or Intel box reports
    ///     <c>gpuVendor: "unknown"</c> on the hardware-profile card the operator actually reads — while the runtime
    ///     selector, using a different probe entirely, could be choosing the Vulkan binary for that same machine. The
    ///     two detectors must agree.
    /// </summary>
    [Test]
    public async Task HardwareProfiler_Windows_NonNvidia_NamesTheVendorFromTheAdapterDescription()
    {
        foreach (var (adapterName, expected) in new[]
                 {
                     ("AMD Radeon RX 7800 XT\n", GpuVendor.Amd),
                     ("Advanced Micro Devices, Inc. [AMD/ATI]\n", GpuVendor.Amd),
                     ("Intel(R) UHD Graphics 770\n", GpuVendor.Intel)
                 })
        {
            var probe = new ScriptedProcessProbe().WithOutput("powershell", adapterName);
            var profiler = new HardwareProfiler(probe, WindowsEnvironment(), new HardwareProfilerOptions());

            var profile = await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);

            AssertEx.Equal(expected, profile.GpuVendor);

            // Naming the vendor does NOT invent VRAM bytes, so the CPU-mode floor is unchanged — the profile is simply
            // truthful about what the adapter is now. Do not read this test as making the CPU-fallback alert reachable.
            AssertEx.False(profile.VramKnown);
            AssertEx.False(profile.GpuAccelAvailable);
        }
    }

    /// <summary>
    ///     <c>wmic</c> is a deprecated Feature-on-Demand that is not installed by default on current Windows 11, and
    ///     depending on it is exactly what left this detector blind. The CIM query — in-box on every Windows 11 — is
    ///     tried first, by its absolute System32 path so a planted <c>powershell.exe</c> cannot answer for it.
    /// </summary>
    [Test]
    public async Task HardwareProfiler_Windows_PrefersTheCimQueryOverTheDeprecatedWmic()
    {
        var probe = new ScriptedProcessProbe().WithOutput("powershell", "AMD Radeon RX 7800 XT\n");
        var profiler = new HardwareProfiler(probe, WindowsEnvironment(), new HardwareProfilerOptions());

        _ = await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);

        var adapterCalls = probe.Calls.Where(call => !string.Equals(call.FileName, "nvidia-smi", StringComparison.Ordinal)).ToList();
        AssertEx.NotEmpty(adapterCalls);
        AssertEx.Contains(adapterCalls[0].FileName, "powershell", StringComparison.OrdinalIgnoreCase);
        AssertEx.Contains(string.Join(' ', adapterCalls[0].Arguments), "Win32_VideoController");
        AssertEx.False(adapterCalls.Any(call => call.FileName.Contains("wmic", StringComparison.OrdinalIgnoreCase)),
            "wmic must not be reached once the CIM query has answered");
    }

    [Test]
    public async Task HardwareProfiler_Windows_WhenPowerShellIsUnavailable_StillReadsTheVendorFromWmic()
    {
        // A locked-down box can have PowerShell constrained or removed while the wmic Feature-on-Demand is still
        // installed. Keeping wmic as the last candidate costs nothing on a host that has neither.
        var probe = new ScriptedProcessProbe().WithOutput("wmic", "Name\nAMD Radeon RX 7800 XT\n");
        var profiler = new HardwareProfiler(probe, WindowsEnvironment(), new HardwareProfilerOptions());

        var profile = await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);

        AssertEx.Equal(GpuVendor.Amd, profile.GpuVendor);
    }

    /// <summary>
    ///     A wedged WMI repository is one of the states the per-probe deadline exists for. The adapter query must
    ///     degrade to Unknown like every other probe here, never stall the profile.
    /// </summary>
    [Test]
    public async Task HardwareProfiler_Windows_WhenTheAdapterQueryTimesOut_DegradesToUnknown()
    {
        var probe = new ScriptedProcessProbe().WithTimeout("powershell").WithTimeout("wmic");
        var options = new HardwareProfilerOptions
        {
            HardwareProbeTimeoutSeconds = 7
        };
        var profiler = new HardwareProfiler(probe, WindowsEnvironment(), options);

        var profile = await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);

        AssertEx.Equal(GpuVendor.Unknown, profile.GpuVendor);
        AssertEx.False(profile.GpuAccelAvailable);
        foreach (var call in probe.Calls)
        {
            AssertEx.Equal(TimeSpan.FromSeconds(7), call.Timeout, "every probe must run under the configured deadline");
        }
    }

    [Test]
    public async Task HardwareProfiler_Linux_NeverAttemptsTheWindowsAdapterQuery()
    {
        var probe = new ScriptedProcessProbe();
        var environment = new FakeEnvironment
        {
            IsLinux = true,
            ProcMemInfo = "MemTotal: 8 kB\nMemAvailable: 4 kB\n",
            DrmVendorIds = ["1002"],
            ProcessorCount = 8
        };

        var profile = await new HardwareProfiler(probe, environment, new HardwareProfilerOptions())
            .GetProfileAsync(forceRefresh: false, CancellationToken.None);

        AssertEx.Equal(GpuVendor.Amd, profile.GpuVendor);
        AssertEx.False(probe.Calls.Any(call => call.FileName.Contains("powershell", StringComparison.OrdinalIgnoreCase)
                                               || call.FileName.Contains("wmic", StringComparison.OrdinalIgnoreCase)),
            "the Linux DRM path must not shell a Windows adapter query");
    }

    [Test]
    public void MapAdapterVendor_DistinguishesNoVendorFromAFailedRead()
    {
        AssertEx.Equal(GpuVendor.Amd, HardwareProfiler.MapAdapterVendor("AMD Radeon RX 7800 XT"));
        AssertEx.Equal(GpuVendor.Amd, HardwareProfiler.MapAdapterVendor("Advanced Micro Devices, Inc."));
        AssertEx.Equal(GpuVendor.Intel, HardwareProfiler.MapAdapterVendor("Intel(R) Arc(TM) A770"));
        AssertEx.Equal(GpuVendor.Nvidia, HardwareProfiler.MapAdapterVendor("NVIDIA GeForce RTX 4080"));

        // Null, not Unknown: a listing that names no modeled vendor is a source with no answer, so the caller goes on
        // to the next one instead of accepting it as the verdict.
        AssertEx.Null(HardwareProfiler.MapAdapterVendor("Microsoft Basic Display Adapter"));
        AssertEx.Null(HardwareProfiler.MapAdapterVendor(string.Empty));
    }

    private static FakeEnvironment WindowsEnvironment() =>
        new()
        {
            IsWindows = true,
            TotalRamBytes = 16_000_000_000L,
            AvailableRamBytes = 10_000_000_000L,
            ProcessorCount = 8
        };

    [Test]
    public async Task HardwareProfiler_WhenVramUnprobed_DegradesToCpu()
    {
        // No GPU detected at all → vendor None, VRAM unknown, GPU accel unavailable.
        const string memInfo = "MemTotal:        8000000 kB\nMemAvailable:    6000000 kB\n";
        var probe = new FakeProcessProbe();
        var environment = new FakeEnvironment
        {
            IsLinux = true,
            ProcMemInfo = memInfo,
            ProcessorCount = 4
        };

        var profiler = new HardwareProfiler(probe, environment, new HardwareProfilerOptions());
        var profile = await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);

        AssertEx.Equal(GpuVendor.None, profile.GpuVendor);
        AssertEx.False(profile.VramKnown);
        AssertEx.Null(profile.VramBytes);
        AssertEx.False(profile.GpuAccelAvailable);
    }

    [Test]
    public async Task HardwareProfiler_CachesProfile_ReProbesOnForceRefresh()
    {
        const string memInfo = "MemTotal:        8000000 kB\nMemAvailable:    6000000 kB\n";
        var probe = new CountingProcessProbe();
        var environment = new FakeEnvironment
        {
            IsLinux = true,
            ProcMemInfo = memInfo,
            ProcessorCount = 4
        };
        var profiler = new HardwareProfiler(probe, environment, new HardwareProfilerOptions());

        await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);
        await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);
        var probesAfterCache = probe.CallCount;

        await profiler.GetProfileAsync(forceRefresh: true, CancellationToken.None);

        AssertEx.True(probesAfterCache > 0);
        AssertEx.True(probe.CallCount > probesAfterCache, "forceRefresh:true must re-probe the process seam.");
    }

    [Test]
    public async Task HardwareProfiler_ConfiguredTimeout_IsPassedToTheProcessProbe()
    {
        var probe = new FakeProcessProbe().WithNvidiaCsv("NVIDIA GeForce RTX 4090, 24564, 8192\n");
        var environment = new FakeEnvironment
        {
            IsLinux = true,
            ProcMemInfo = "MemTotal: 8 kB\nMemAvailable: 4 kB\n",
            ProcessorCount = 8
        };
        var options = new HardwareProfilerOptions
        {
            HardwareProbeTimeoutSeconds = 7
        };

        var profiler = new HardwareProfiler(probe, environment, options);
        await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);

        AssertEx.Equal(TimeSpan.FromSeconds(7), probe.LastTimeout);
    }

    [Test]
    public async Task HardwareProfiler_ProbeTimeout_NoCache_DegradesToCpuDefault_AndRecordsMetric()
    {
        // A wedged nvidia-smi is killed and reported as timed-out; with no prior good profile the profiler degrades to
        // the CPU-safe default (VRAM unknown ⇒ CPU mode) and records the timeout metric — never hangs.
        const string memInfo = "MemTotal:       32000000 kB\nMemAvailable:   24000000 kB\n";
        var probe = new FakeProcessProbe().WithTimeout();
        var environment = new FakeEnvironment
        {
            IsLinux = true,
            ProcMemInfo = memInfo,
            ProcessorCount = 16
        };
        var metrics = new FakeHardwareProbeMetrics();

        var profiler = new HardwareProfiler(probe, environment, new HardwareProfilerOptions(), metrics: metrics);
        var profile = await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);

        AssertEx.False(profile.VramKnown, "a timed-out GPU probe with no cache must degrade to CPU mode.");
        AssertEx.False(profile.GpuAccelAvailable);
        AssertEx.Equal(24000000L * Kb, profile.AvailableRamBytes); // RAM read is unaffected by the GPU probe timeout.
        AssertEx.Equal(expected: 1, metrics.TimeoutCount);
        AssertEx.Equal("nvidia-smi", metrics.LastProbe);
    }

    [Test]
    public async Task HardwareProfiler_FirstProbeTimeout_IsNotCached_NextReadProbesAgain()
    {
        // A first nvidia-smi overrun (cold boot) degrades to CPU mode. Caching that degrade pinned every
        // forceRefresh:false reader (image/whisper backend selection) to CPU for the session.
        var probe = new FakeProcessProbe().WithNvidiaCsv("NVIDIA GeForce RTX 4090, 24564, 8192\n").TimeoutOnFirstCall();
        var environment = new FakeEnvironment
        {
            IsLinux = true,
            ProcMemInfo = "MemTotal: 8 kB\nMemAvailable: 4 kB\n",
            ProcessorCount = 8
        };

        var profiler = new HardwareProfiler(probe, environment, new HardwareProfilerOptions());

        var first = await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);
        AssertEx.False(first.VramKnown);

        var second = await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);

        AssertEx.Equal(expected: 2, probe.NvidiaCallCount);
        AssertEx.True(second.VramKnown, "the timeout-only degrade must not be served from the cache.");
        AssertEx.Equal(24564L * Mib, second.VramBytes!.Value);
    }

    [Test]
    public async Task HardwareProfiler_ProbeTimeout_KeepsCachedGpuIdentity_WithFreshRamAndUnknownFreeVram()
    {
        // First probe succeeds (real GPU), a later forced refresh times out → the profiler keeps the cached GPU identity
        // and total VRAM (no CPU drop), reports the RAM/disk it just read, and never replays the old free VRAM as current.
        var probe = new FakeProcessProbe().WithNvidiaCsv("NVIDIA GeForce RTX 4090, 24564, 8192\n").TimeoutAfterFirstCall();
        var environment = new FakeEnvironment
        {
            IsLinux = true,
            ProcMemInfo = "MemTotal:       32000000 kB\nMemAvailable:   24000000 kB\n",
            FreeDiskBytes = 500 * Mib,
            ProcessorCount = 16
        };
        var metrics = new FakeHardwareProbeMetrics();

        var profiler = new HardwareProfiler(probe, environment, new HardwareProfilerOptions(), metrics: metrics);

        var first = await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);
        AssertEx.True(first.VramKnown);
        AssertEx.Equal<long?>(8192L * Mib, first.AvailableVramBytes);

        environment.ProcMemInfo = "MemTotal:       32000000 kB\nMemAvailable:   1000000 kB\n";
        environment.FreeDiskBytes = 100 * Mib;
        var refreshed = await profiler.GetProfileAsync(forceRefresh: true, CancellationToken.None);

        AssertEx.True(refreshed.VramKnown, "the forced refresh must keep the last good GPU identity when the probe times out.");
        AssertEx.True(refreshed.GpuAccelAvailable);
        AssertEx.Equal(24564L * Mib, refreshed.VramBytes!.Value);
        AssertEx.Equal(GpuVendor.Nvidia, refreshed.GpuVendor);
        AssertEx.Null(refreshed.AvailableVramBytes, "a timed-out probe must not report the cached free VRAM as current.");
        AssertEx.Equal(1000000L * Kb, refreshed.AvailableRamBytes);
        AssertEx.Equal(100 * Mib, refreshed.FreeDiskBytes);
        AssertEx.Equal(expected: 1, metrics.TimeoutCount);

        var nonForced = await profiler.GetProfileAsync(forceRefresh: false, CancellationToken.None);

        AssertEx.True(ReferenceEquals(first, nonForced), "the timeout answer must not replace the last real cached profile.");
        AssertEx.Equal(expected: 2, probe.NvidiaCallCount);
    }

    [Test]
    public async Task Probe_Timeout_WithAndWithoutCache_IsIndeterminate()
    {
        // Both timeout outcomes carry the flag, so no reader can cache, memoize or demote on them; a real reading never does.
        var environment = new FakeEnvironment
        {
            IsLinux = true,
            ProcMemInfo = "MemTotal:       32000000 kB\nMemAvailable:   24000000 kB\n",
            ProcessorCount = 16
        };
        var cold = new HardwareProfiler(new FakeProcessProbe().WithTimeout(), environment, new HardwareProfilerOptions());
        var warm = new HardwareProfiler(new FakeProcessProbe().WithNvidiaCsv("NVIDIA GeForce RTX 4090, 24564, 8192\n").TimeoutAfterFirstCall(),
            environment,
            new HardwareProfilerOptions());

        var noCache = await cold.GetProfileAsync(forceRefresh: false, CancellationToken.None);
        var reading = await warm.GetProfileAsync(forceRefresh: false, CancellationToken.None);
        var lastGood = await warm.GetProfileAsync(forceRefresh: true, CancellationToken.None);

        AssertEx.True(noCache.GpuProbeIndeterminate, "the CPU-safe default after a timeout is not a reading.");
        AssertEx.True(lastGood.GpuProbeIndeterminate, "the last-good identity after a timeout is not a reading.");
        AssertEx.False(reading.GpuProbeIndeterminate, "a probe that answered is a reading.");
        AssertEx.False((await warm.GetProfileAsync(forceRefresh: false, CancellationToken.None)).GpuProbeIndeterminate,
            "the cached real profile stays determinate after a later timeout.");
    }

    [Test]
    public void HardwareProfiler_ReferencesOnlyProviderAbstractions()
    {
        var engineReferences = typeof(HardwareProfiler).Assembly
                                                       .GetReferencedAssemblies()
                                                       .Select(name => name.Name ?? string.Empty)
                                                       .Where(name => name.StartsWith("XE-Local-AI-Engine.", StringComparison.Ordinal))
                                                       .ToList();

        AssertEx.True(engineReferences.SequenceEqual(["XE-Local-AI-Engine.Providers.Abstractions"], StringComparer.Ordinal),
            "The capabilities provider must depend only on provider abstractions within the engine.");
    }

    private sealed class FakeProcessProbe : IProcessProbe
    {
        private string? _nvidiaCsv;
        private bool _timeout;
        private bool _timeoutAfterFirstCall;
        private bool _timeoutOnFirstCall;

        public int NvidiaCallCount { get; private set; }

        public TimeSpan LastTimeout { get; private set; }

        public IReadOnlyList<string>? LastArguments { get; private set; }

        public Task<ProcessProbeResult?> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
        {
            if (fileName != "nvidia-smi")
            {
                return Task.FromResult<ProcessProbeResult?>(null);
            }

            NvidiaCallCount++;
            LastTimeout = timeout;
            LastArguments = arguments;

            if (_timeout || (_timeoutAfterFirstCall && NvidiaCallCount > 1) || (_timeoutOnFirstCall && NvidiaCallCount == 1))
            {
                return Task.FromResult<ProcessProbeResult?>(new ProcessProbeResult
                {
                    ExitCode = -1,
                    StandardOutput = string.Empty,
                    TimedOut = true
                });
            }

            return Task.FromResult(_nvidiaCsv is null
                ? null
                : new ProcessProbeResult
                {
                    ExitCode = 0,
                    StandardOutput = _nvidiaCsv
                });
        }

        public FakeProcessProbe WithNvidiaCsv(string csv)
        {
            _nvidiaCsv = csv;
            return this;
        }

        public FakeProcessProbe WithTimeout()
        {
            _timeout = true;
            return this;
        }

        public FakeProcessProbe TimeoutAfterFirstCall()
        {
            _timeoutAfterFirstCall = true;
            return this;
        }

        public FakeProcessProbe TimeoutOnFirstCall()
        {
            _timeoutOnFirstCall = true;
            return this;
        }
    }

    /// <summary>
    ///     A probe that answers per executable, so the Windows adapter-source ORDER and each source's outcome are
    ///     assertable on a Linux host — the platform decision under test is the injected
    ///     <see cref="IHardwareProbeEnvironment.IsWindows" />, never a live OS call.
    /// </summary>
    private sealed class ScriptedProcessProbe : IProcessProbe
    {
        private readonly Dictionary<string, string> _outputs = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _timeouts = new(StringComparer.OrdinalIgnoreCase);

        public List<(string FileName, IReadOnlyList<string> Arguments, TimeSpan Timeout)> Calls { get; } = [];

        public Task<ProcessProbeResult?> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
        {
            Calls.Add((fileName, arguments, timeout));

            if (_timeouts.Any(key => fileName.Contains(key, StringComparison.OrdinalIgnoreCase)))
            {
                return Task.FromResult<ProcessProbeResult?>(new ProcessProbeResult
                {
                    ExitCode = -1,
                    StandardOutput = string.Empty,
                    TimedOut = true
                });
            }

            var match = _outputs.FirstOrDefault(entry => fileName.Contains(entry.Key, StringComparison.OrdinalIgnoreCase));
            return Task.FromResult(match.Value is null
                ? null
                : new ProcessProbeResult
                {
                    ExitCode = 0,
                    StandardOutput = match.Value
                });
        }

        public ScriptedProcessProbe WithOutput(string fileNameFragment, string standardOutput)
        {
            _outputs[fileNameFragment] = standardOutput;
            return this;
        }

        public ScriptedProcessProbe WithTimeout(string fileNameFragment)
        {
            _ = _timeouts.Add(fileNameFragment);
            return this;
        }
    }

    private sealed class CountingProcessProbe : IProcessProbe
    {
        public int CallCount { get; private set; }

        public Task<ProcessProbeResult?> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
        {
            CallCount++;
            return Task.FromResult<ProcessProbeResult?>(null);
        }
    }

    private sealed class FakeHardwareProbeMetrics : IHardwareProbeMetrics
    {
        public int TimeoutCount { get; private set; }

        public string? LastProbe { get; private set; }

        public void RecordProbeTimeout(string probe)
        {
            TimeoutCount++;
            LastProbe = probe;
        }
    }

    private sealed class FakeEnvironment : IHardwareProbeEnvironment
    {
        public string? ProcMemInfo { get; set; }

        public IReadOnlyList<string> DrmVendorIds { get; init; } = [];

        public long TotalRamBytes { get; init; }

        public long AvailableRamBytes { get; init; }

        public long FreeDiskBytes { get; set; }
        public bool IsWindows { get; init; }

        public bool IsLinux { get; init; }

        public int ProcessorCount { get; init; } = 1;

        public string? ReadProcMemInfo()
        {
            return ProcMemInfo;
        }

        public IReadOnlyList<string> ReadDrmVendorIds()
        {
            return DrmVendorIds;
        }

        public long GetTotalPhysicalMemoryBytes()
        {
            return TotalRamBytes;
        }

        public long GetAvailableMemoryBytes()
        {
            return AvailableRamBytes;
        }

        public OsMemoryStatus? OsMemoryStatus { get; init; }

        public OsMemoryStatus? ReadOsMemoryStatus() =>
            OsMemoryStatus;

        public long GetFreeDiskBytes(string path)
        {
            return FreeDiskBytes;
        }
    }
}
