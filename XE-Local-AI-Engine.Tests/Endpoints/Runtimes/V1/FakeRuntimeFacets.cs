namespace XE_Local_AI_Engine.Tests.Endpoints.Runtimes.V1;

using NSubstitute;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>One fake runtime with every facet: the descriptor and serving from <see cref="FakeInferenceRuntime" />, the rest substitutes with neutral answers.</summary>
internal sealed class FakeRuntimeFacets
{
    public FakeRuntimeFacets(string runtimeId, RuntimeSetupState state = RuntimeSetupState.Ready)
    {
        RuntimeId = runtimeId;
        Runtime = new FakeInferenceRuntime(runtimeId);
        Setup = Facet<IRuntimeSetup>(runtimeId);
        Setup.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(Status(state));
        Management = Facet<IRuntimeManagement>(runtimeId);
        Versions = Facet<IRuntimeVersions>(runtimeId);
        Artifacts = Facet<IRuntimeArtifacts>(runtimeId);
        Artifacts.SearchAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new RuntimeSearchResult
        {
            Hits = []
        });
        Artifacts.ListAsync(Arg.Any<CancellationToken>()).Returns(new RuntimeModelList
        {
            Models = [],
            UnrecordedDirectories = []
        });
        Fit = Facet<IRuntimeFit>(runtimeId);
        Options = Facet<IRuntimeLaunchOptions>(runtimeId);
        Options.SchemaFor(Arg.Any<string>()).Returns(new LaunchOptionSchema
        {
            Fields =
            [
                new LaunchOptionField
                {
                    Key = "threads",
                    Kind = LaunchOptionKind.WholeNumber,
                    Nullable = true,
                    Minimum = 1,
                    Maximum = 8,
                    Choices = []
                }
            ]
        });
        Options.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new LaunchOptionValues
        {
            Values = new Dictionary<string, LaunchOptionValue>()
        });
        Verification = Facet<IRuntimeVerification>(runtimeId);
        DirectInference = Facet<IRuntimeDirectInference>(runtimeId);
    }

    public string RuntimeId { get; }

    public FakeInferenceRuntime Runtime { get; }

    public IRuntimeSetup Setup { get; }

    public IRuntimeManagement Management { get; }

    public IRuntimeVersions Versions { get; }

    public IRuntimeArtifacts Artifacts { get; }

    public IRuntimeFit Fit { get; }

    public IRuntimeLaunchOptions Options { get; }

    public IRuntimeVerification Verification { get; }

    public IRuntimeDirectInference DirectInference { get; init; }

    public IEnumerable<IRuntimeFacet> All => [Runtime, Setup, Management, Versions, Artifacts, Fit, Options, Verification, DirectInference];

    public static RuntimeSetupStatus Status(RuntimeSetupState state) =>
        new()
        {
            State = state,
            Reason = state == RuntimeSetupState.Unsupported ? "This node has two GPUs." : null,
            DiskFootprint = "About 1 GB.",
            Supported = state != RuntimeSetupState.Unsupported,
            CanInstall = state != RuntimeSetupState.Unsupported,
            Prerequisites =
            [
                new RuntimePrerequisite
                {
                    Key = "gpu",
                    Satisfied = true,
                    Detail = "One GPU."
                }
            ],
            Gpu = new RuntimeGpu
            {
                ComputeCapability = "12.0",
                MemoryTotalMiB = 32_607,
                DriverVersion = "1.0"
            },
            Install = new RuntimeInstallProgress
            {
                Phase = "Idle",
                IsRunning = false,
                LogLines = ["installed"]
            },
            InstalledVersion = "0.1.0",
            InstalledComponents =
            [
                new RuntimeComponentVersion
                {
                    Name = "core",
                    Version = "0.1.0"
                }
            ],
            Mismatches = [],
            ProbeIndeterminate = false,
            Server = new RuntimeServerStatus
            {
                Phase = "Ready",
                RoutingModelId = "rt:fake/served",
                Leases = 1
            }
        };

    /// <summary>The calls a facet received other than property reads (the registry reads every facet's runtime id).</summary>
    public static IEnumerable<string> Actions(object facet) =>
        facet.ReceivedCalls().Select(static call => call.GetMethodInfo().Name).Where(static name => !name.StartsWith("get_", StringComparison.Ordinal));

    private static T Facet<T>(string runtimeId)
        where T : class, IRuntimeFacet
    {
        var facet = Substitute.For<T>();
        facet.RuntimeId.Returns(runtimeId);
        return facet;
    }
}
