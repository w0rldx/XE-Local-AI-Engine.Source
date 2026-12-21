namespace XE_Local_AI_Engine.Tests.Providers.Vllm;

using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Python;
using XE_Local_AI_Engine.Providers.Python.Implementation;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Providers.Vllm.Implementation;
using XE_Local_AI_Engine.Tests.Providers.Training;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     A <see cref="VllmRuntimeService" /> over a temp runtime cache, a pre-seeded uv and a fake process runner: the real
///     install is ~19 GB, so no test here downloads, provisions or spawns anything.
/// </summary>
internal sealed class VllmRuntimeHarness : IDisposable
{
    public const string GpuUuid = "GPU-00000000-1111-2222-3333-444444444444";

    /// <summary>What the verify script prints on a healthy env (synthetic values).</summary>
    public const string HealthyVerifyReport =
        """{"python":"3.14.10","vllm":"0.34.0","torch":"2.14.0+cu130","cuda":"13.0","cudaAvailable":true,"flashinfer":"0.7.3","kernelsInEnv":true}""";

    private readonly HttpClient _http = new();
    private readonly TempDirectory _root;

    public VllmRuntimeHarness(TrainingRuntimeTestInfrastructure.FakeProcessRunner runner, VllmRuntimePrerequisiteReport? report = null)
        : this(new TempDirectory("xe-vllm-runtime"), runner, report ?? SupportedReport(), ownsRoot: true)
    {
    }

    private VllmRuntimeHarness(TempDirectory root, TrainingRuntimeTestInfrastructure.FakeProcessRunner runner, VllmRuntimePrerequisiteReport report, bool ownsRoot,
        RuntimeProfileTrust? trust = null, TimeProvider? clock = null)
    {
        _root = root;
        OwnsRoot = ownsRoot;
        Runner = runner;
        Report = report;
        RuntimeCacheRoot = Path.Combine(root.Path, "cache");
        ScriptsDirectory = Path.Combine(root.Path, "scripts");
        Toolchain = new ManagedPythonToolchain(Path.Combine(RuntimeCacheRoot, "python"));
        Layout = new VllmRuntimeLayout(RuntimeCacheRoot, ScriptsDirectory);
        if (!Directory.Exists(ScriptsDirectory))
        {
            _ = Directory.CreateDirectory(ScriptsDirectory);
            File.WriteAllText(Layout.ShippedProjectPath, "[project]\nname = \"xe-vllm-runtime\"\n");
            File.WriteAllText(Layout.ShippedLockfilePath, "version = 1\n");
            TrainingRuntimeTestInfrastructure.SeedCachedUv(Toolchain.Root);
        }

        var probe = Substitute.For<IVllmRuntimePrerequisiteProbe>();
        probe.ProbeAsync(Arg.Any<CancellationToken>()).Returns(_ => Report);
        Probe = probe;
        Space.GetAvailableFreeBytes(Layout.Root).Returns(long.MaxValue);
        Service = new VllmRuntimeService(probe,
            new UvBinaryAcquirer(_http),
            runner,
            NullLogger<VllmRuntimeService>.Instance,
            Layout,
            clock ?? TimeProvider.System,
            Toolchain,
            TimeSpan.FromMilliseconds(300), trust, space: Space);
    }

    public string RuntimeCacheRoot { get; }

    public string ScriptsDirectory { get; }

    public ManagedPythonToolchain Toolchain { get; }

    public VllmRuntimeLayout Layout { get; }

    public TrainingRuntimeTestInfrastructure.FakeProcessRunner Runner { get; }

    public IVllmRuntimePrerequisiteProbe Probe { get; }
    public IFreeSpaceProbe Space { get; } = Substitute.For<IFreeSpaceProbe>();

    public VllmRuntimePrerequisiteReport Report { get; set; }

    public VllmRuntimeService Service { get; }

    private bool OwnsRoot { get; }

    /// <summary>A second service over the same directories, as a restarted host (or another host) sees them.</summary>
    public VllmRuntimeHarness Restart(TrainingRuntimeTestInfrastructure.FakeProcessRunner? runner = null,
        RuntimeProfileTrust? trust = null, TimeProvider? clock = null)
    {
        return new VllmRuntimeHarness(_root, runner ?? Runner, Report, ownsRoot: false, trust, clock);
    }

    public async Task<VllmRuntimeStatus> InstallToCompletionAsync()
    {
        var result = await Service.InstallAsync(CancellationToken.None);
        AssertEx.Equal(VllmRuntimeInstallOutcome.Started, result.Outcome);
        await Service.DrainAsync(CancellationToken.None);
        return Service.GetStatus();
    }

    public void Dispose()
    {
        Service.Dispose();
        _http.Dispose();
        if (OwnsRoot)
        {
            _root.Dispose();
        }
    }

    /// <summary>uv sync lays out <c>.venv/bin/python</c> under <c>--project</c>; the interpreter answers the verify script with <paramref name="verifyReport" />.</summary>
    public static TrainingRuntimeTestInfrastructure.FakeProcessRunner FakeRunner(string verifyReport = HealthyVerifyReport, int syncExit = 0)
    {
        return new TrainingRuntimeTestInfrastructure.FakeProcessRunner((file, args, environment, logSink) =>
        {
            if (file.EndsWith(ManagedPythonPins.Current.ExecutableName, StringComparison.Ordinal))
            {
                if (syncExit == 0)
                {
                    TrainingRuntimeTestInfrastructure.CreateInterpreter(args, environment.GetValueOrDefault("UV_PYTHON_INSTALL_DIR"));
                }

                logSink("Installed 208 packages");
                return syncExit;
            }

            logSink(VllmRuntimeService.VerifyMarker + verifyReport);
            return 0;
        });
    }

    public static VllmRuntimePrerequisiteReport SupportedReport()
    {
        return new VllmRuntimePrerequisiteReport
        {
            Supported = true,
            CanInstall = true,
            Items =
            [
                new SourceBuildPrerequisiteRow
                {
                    Key = VllmRuntimePrerequisiteKeys.Platform,
                    Satisfied = true,
                    Detail = "Running on Linux x64."
                }
            ],
            Gpu = new VllmGpu
            {
                Uuid = GpuUuid,
                ComputeCapability = "12.0",
                MemoryTotalMiB = 32607,
                DriverVersion = "580.95.05"
            }
        };
    }

    public static VllmRuntimePrerequisiteReport UnsatisfiedReport(bool supported, string unsatisfiedKey, string detail)
    {
        return new VllmRuntimePrerequisiteReport
        {
            Supported = supported,
            CanInstall = false,
            Items =
            [
                new SourceBuildPrerequisiteRow
                {
                    Key = unsatisfiedKey,
                    Satisfied = false,
                    Detail = detail
                }
            ],
            Gpu = supported ? SupportedReport().Gpu : null
        };
    }
}
