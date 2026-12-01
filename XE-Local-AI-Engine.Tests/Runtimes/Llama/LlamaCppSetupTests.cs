namespace XE_Local_AI_Engine.Tests.Runtimes.Llama;

using NSubstitute;
using XE_Local_AI_Engine.Client.Services.ModelFit;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The llama.cpp setup facet maps the installed runtime, its update state and the latest acquisition without refreshing or acquiring.</summary>
[Category(TestCategories.Unit)]
public sealed class LlamaCppSetupTests
{
    [Test]
    [Arguments(true, false, false, "Idle", RuntimeSetupState.Ready)]
    [Arguments(true, true, false, "Idle", RuntimeSetupState.UpdateAvailable)]
    [Arguments(false, false, true, "Idle", RuntimeSetupState.Ready)]
    [Arguments(false, false, false, "Downloading", RuntimeSetupState.Installing)]
    [Arguments(false, false, false, "Failed", RuntimeSetupState.Failed)]
    [Arguments(false, false, false, "Idle", RuntimeSetupState.NotInstalled)]
    public async Task GetStatusAsync_MapsTheRuntimeAndItsAcquisition(bool installed, bool updateAvailable, bool overridden, string phase, RuntimeSetupState expected)
    {
        var administration = Substitute.For<ILlamaCppRuntimeAdministrationService>();
        administration.GetStatusAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(new LlamaCppRuntimeStatus
        {
            Installed = installed ? Installed() : null,
            RecommendedTag = "b9000",
            UpstreamLatestTag = null,
            UpdateAvailable = updateAvailable,
            IsOffline = false,
            RunningProcessCount = 0,
            CheckedAtUtc = null,
            OverrideVariant = overridden ? GpuVariant.Cuda : null,
            SelectedVariant = GpuVariant.Cuda
        }));
        administration.GetAcquisitionStatus().Returns(new LlamaCppRuntimeAcquisitionStatus
        {
            Sequence = 1,
            Phase = phase,
            Variant = null,
            Tag = null,
            CompletedBytes = null,
            TotalBytes = null,
            StepIndex = 0,
            StepCount = 0,
            SanitizedError = phase == "Failed" ? "The runtime archive could not be downloaded." : null
        });

        var status = await new LlamaCppSetup(() => administration).GetStatusAsync(CancellationToken.None);

        AssertEx.Equal(expected, status.State);
        AssertEx.Equal<string?>(installed ? "b9000" : null, status.InstalledVersion);
        AssertEx.Equal(nameof(GpuVariant.Cuda), status.Variant);
        AssertEx.Equal(phase, status.Install.Phase);
        AssertEx.Equal(expected is RuntimeSetupState.Installing, status.Install.IsRunning);
        AssertEx.True(status.Supported);
        AssertEx.Null(status.Server);
        var expectedReason = expected switch
        {
            RuntimeSetupState.Failed => "The runtime archive could not be downloaded.",
            RuntimeSetupState.NotInstalled => LlamaCppSetup.NotInstalledReason,
            _ => null
        };
        AssertEx.Equal<string?>(expectedReason, status.Reason);
        // A read never refreshes the update check.
        await administration.Received(1).GetStatusAsync(false, Arg.Any<CancellationToken>());
    }

    private static LlamaCppInstalledRuntimeView Installed()
    {
        return new LlamaCppInstalledRuntimeView
        {
            Tag = "b9000",
            Asset = "llama-b9000-bin-ubuntu-x64.zip",
            Variant = nameof(GpuVariant.Cuda),
            InstalledAtUnixTimeMilliseconds = 0,
            IsSourceBuild = false,
            SourceRepository = null,
            SourceCommit = null,
            SourceRevisionMode = null,
            SourceRequestedCommit = null,
            SourceSelection = null
        };
    }
}
