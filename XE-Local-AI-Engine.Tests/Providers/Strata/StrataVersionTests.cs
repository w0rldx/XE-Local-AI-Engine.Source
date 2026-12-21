namespace XE_Local_AI_Engine.Tests.Providers.Strata;

using System.IO.Pipelines;
using System.Net;
using System.Runtime.Versioning;
using NSubstitute;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Strata.Implementation;
using XE_Local_AI_Engine.Tests.Providers.HuggingFace;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

[Category(TestCategories.Unit)]
public sealed class StrataVersionTests
{
    [Test]
    public async Task BuiltIn_UsesThreeExactComponentsAndNoProductionImportKey()
    {
        await using var node = new StrataRuntimeHarness(enableImport: false);
        var list = await node.Service.ListVersionsAsync(CancellationToken.None);
        AssertEx.False(list.CanImport);
        AssertEx.Equal(RuntimeActionOutcome.Unsupported, (await node.Service.ImportAsync(node.Catalog(1, "0.2.35"), CancellationToken.None)).Outcome);
        AssertEx.Equal("0.2.36", list.LatestStable);
        var choice = list.Choices.Single();
        AssertEx.Equal("0.2.35", choice.Version);
        AssertEx.False(choice.Installed);
        AssertEx.Equal(3, choice.Components.Count);
        AssertEx.Equal(1307642231L, choice.DownloadBytes);
        AssertEx.Equal("0.1.85", StrataProfile.BuiltIn.Control.Version);
        AssertEx.Equal("0.1.84", StrataProfile.BuiltIn.Engine.Version);
        AssertEx.Equal("0.1.84", StrataProfile.BuiltIn.Q4Lite.Version);
        AssertEx.True(StrataProfile.BuiltIn.Q4Lite.Url.AbsolutePath.EndsWith("/v0.2.34/strata-q4-lite-0.1.84-linux-x86_64-cuda-cuda13.tar.gz", StringComparison.Ordinal));
        AssertEx.Equal(0, node.Requests);
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task BrokenHistoricalReceipt_CannotBlockSoundOrRevocationOnlyCatalog()
    {
        await using var node = new StrataRuntimeHarness();
        var retired = await node.InstallAsync();
        var active = await node.InstallAsync(2, "0.2.36");
        var saved = node.Store.Read().Saved;
        var damaged = new StrataStore.Installed
        {
            Slot = AssertEx.NotNull(saved.Find(retired)).Slot,
            Id = retired,
            Receipt = [1]
        };
        await node.Store.SaveAsync(saved with
        {
            Installed = [damaged, AssertEx.NotNull(saved.Find(active))]
        }, CancellationToken.None);
        var list = await node.Service.ListVersionsAsync(CancellationToken.None);
        AssertEx.True(list.Choices.Single(choice => choice.Id == active).InstallationVerified);
        AssertEx.NotNull(list.Choices.Single(choice => choice.Id == retired).BlockedReason);
        AssertEx.Equal(RuntimeActionOutcome.Completed, (await node.Service.ImportAsync(node.Catalog(3, null, retired), CancellationToken.None)).Outcome);
        list = await node.Service.ListVersionsAsync(CancellationToken.None);
        AssertEx.Null(list.RecommendedId);
        AssertEx.False((await node.Service.GetStatusAsync(null, CancellationToken.None)).CanInstall);
        AssertEx.Equal(RuntimeActionOutcome.Refused, (await node.Service.InstallAsync(CancellationToken.None)).Outcome);
        AssertEx.True(node.Service.IsAuthorized(active));
        Directory.Move(node.Store.Root, node.Store.Root + "-moved");
        AssertEx.True(node.Store.Read().Broken);
        AssertEx.False(node.Service.IsAuthorized(active));
    }

    [Test]
    public void Device_RequiresOneQualifiedGpuAndLiveCounters()
    {
        const string good = StrataRuntimeHarness.Gpu;
        AssertEx.NotNull(StrataHostProbe.Parse(good, wsl: true));
        AssertEx.Null(StrataHostProbe.Parse(good + "\n" + good, wsl: true));
        AssertEx.Null(StrataHostProbe.Parse(good.Replace("12.0", "8.9", StringComparison.Ordinal), wsl: false));
        AssertEx.Null(StrataHostProbe.Parse(good.Replace("32607", "24000", StringComparison.Ordinal), wsl: false));
        AssertEx.Null(StrataHostProbe.Parse(good.Replace("621.47", "580.65", StringComparison.Ordinal), wsl: true));
        AssertEx.NotNull(StrataHostProbe.Parse(good.Replace("621.47", "580.65", StringComparison.Ordinal), wsl: false));
        AssertEx.Null(StrataHostProbe.Parse(good.Replace("28000", "N/A", StringComparison.Ordinal), wsl: false));
    }

    [Test]
    public async Task Download_RejectsRedirectAwayFromReleaseAssets()
    {
        using var inner = new GgufStoreTestInfrastructure.ScriptedHandler(static (_, _) =>
            new HttpResponseMessage(HttpStatusCode.Redirect)
            {
                Headers =
                {
                    Location = new Uri("https://example.invalid/vendor")
                }
            });
        using var handler = new StrataReleaseHandler
        {
            InnerHandler = inner
        };
        using var client = new HttpClient(handler, disposeHandler: false);
        _ = await AssertEx.ThrowsAsync<HttpRequestException>(() => client.GetAsync(StrataProfile.BuiltIn.Control.Url));
        AssertEx.Equal(1, inner.CallCount);
    }

    [Test]
    [RunOn(OS.Linux)]
    [SupportedOSPlatform("linux")]
    public async Task Archive_RejectsTraversalAndSizeMismatch()
    {
        using var root = new TempDirectory("xe-strata-archive");
        var target = Directory.CreateDirectory(Path.Combine(root.Path, "unpack")).FullName;
        var path = Path.Combine(root.Path, "test.tar.gz");
        foreach (var name in new[]
                 {
                     "../escape",
                     "file"
                 })
        {
            await File.WriteAllBytesAsync(path, StrataRuntimeHarness.Archive(name));
            _ = await AssertEx.ThrowsAsync<InvalidDataException>(() => StrataAssets.ExtractAsync(path, target, StrataProfile.BuiltIn.Control, CancellationToken.None));
            AssertEx.False(File.Exists(Path.Combine(root.Path, "escape")));
        }
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task Select_RequiresConfirmationAndGeneration_RetainsOfflineRollback()
    {
        await using var node = new StrataRuntimeHarness();
        var service = node.Service;
        var first = await node.InstallAsync();
        AssertEx.Equal(RuntimeActionOutcome.Refused, (await service.SelectAsync(first, 0, false, CancellationToken.None)).Outcome);
        var second = await node.InstallAsync(2, "0.2.36");
        var list = await service.ListVersionsAsync(CancellationToken.None);
        AssertEx.Equal(second, list.ActiveId);
        AssertEx.Equal(first, list.PreviousId);
        AssertEx.Equal(12L, list.RetainedBytes);
        AssertEx.Equal(6, node.Requests);
        AssertEx.Equal(RuntimeActionOutcome.Refused, (await service.SelectAsync(StrataProfile.BuiltIn.Id, list.Generation, false, CancellationToken.None)).Outcome);
        AssertEx.Equal(RuntimeActionOutcome.Started, (await service.SelectAsync(first, list.Generation, false, CancellationToken.None)).Outcome);
        await node.FinishAsync("Ready");
        list = await service.ListVersionsAsync(CancellationToken.None);
        AssertEx.Equal(first, list.ActiveId);
        AssertEx.Equal(second, list.PreviousId);
        AssertEx.Equal(6, node.Requests);
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task Revoke_BlocksALeasedVersion_SurvivesRemovalAndRejectsRollback()
    {
        await using var node = new StrataRuntimeHarness();
        var service = node.Service;
        var id = await node.InstallAsync();
        await using (var lease = await service.AcquireAsync(CancellationToken.None))
        {
            AssertEx.True(service.IsAuthorized(lease.ProfileId));
            AssertEx.Equal(RuntimeActionOutcome.Busy, (await service.RemoveAsync(CancellationToken.None)).Outcome);
            AssertEx.Equal(RuntimeActionOutcome.Busy, (await service.InstallAsync(CancellationToken.None)).Outcome);
            var changed = 0;
            service.StateChanged += (_, _) => changed++;
            var revocation = node.Catalog(2, null, id);
            AssertEx.Equal(RuntimeActionOutcome.Completed, (await service.ImportAsync(revocation, CancellationToken.None)).Outcome);
            AssertEx.False(service.IsAuthorized(lease.ProfileId));
            AssertEx.Equal(1, changed);
            AssertEx.Equal(RuntimeActionOutcome.Completed, (await service.ImportAsync(revocation, CancellationToken.None)).Outcome);
            AssertEx.Equal(1, changed);
        }

        AssertEx.Equal(RuntimeActionOutcome.Started, (await service.RemoveAsync(CancellationToken.None)).Outcome);
        await node.FinishAsync("Idle");
        AssertEx.Empty(Directory.GetDirectories(node.Store.Root, "version-*"));
        AssertEx.Equal(RuntimeActionOutcome.Refused, (await service.ImportAsync(node.Catalog(1, null), CancellationToken.None)).Outcome);
        AssertEx.Equal(RuntimeActionOutcome.Refused, (await service.ImportAsync(node.Catalog(3, "0.2.35"), CancellationToken.None)).Outcome);
        AssertEx.Equal(RuntimeActionOutcome.Refused, (await service.ImportAsync(node.Catalog(3, null, runtime: RuntimeIds.Vllm), CancellationToken.None)).Outcome);
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task Damage_SameLengthReplacementRequiresRepairAndLowDiskPreservesSelection()
    {
        await using var node = new StrataRuntimeHarness();
        var id = await node.InstallAsync();
        var service = node.Service;
        var slot = AssertEx.NotNull(node.Store.Read().Saved.Find(id)).Slot;
        var file = Path.Combine(node.Store.PathFor(slot), "engine", "file");
        await File.WriteAllTextAsync(file, "evil");
        var list = await service.ListVersionsAsync(CancellationToken.None);
        AssertEx.False(list.Choices.Single(choice => choice.Id == id).InstallationVerified);
        _ = await AssertEx.ThrowsAsync<InvalidDataException>(() => service.AcquireAsync(CancellationToken.None));
        AssertEx.Equal(RuntimeActionOutcome.Refused, (await service.SelectAsync(id, list.Generation, false, CancellationToken.None)).Outcome);
        node.Space.GetAvailableFreeBytes(node.Store.Root).Returns(1L);
        AssertEx.Equal(RuntimeActionOutcome.InsufficientDisk, (await service.InstallAsync(CancellationToken.None)).Outcome);
        node.Space.GetAvailableFreeBytes(node.Store.Root).Returns(long.MaxValue);
        AssertEx.Equal(RuntimeActionOutcome.Started, (await service.InstallAsync(CancellationToken.None)).Outcome);
        await node.FinishAsync("Ready");
        AssertEx.False(File.Exists(file));
        await using var lease = await service.AcquireAsync(CancellationToken.None);
        AssertEx.Equal(id, lease.ProfileId);
    }

    [Test]
    [RunOn(OS.Linux)]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InterruptedDownload_RetainsPreviousAndReclaimsStaging(bool importDuringInstall)
    {
        await using var node = new StrataRuntimeHarness();
        var id = await node.InstallAsync();
        var service = node.Service;
        AssertEx.Equal(RuntimeActionOutcome.Completed, (await service.ImportAsync(node.Catalog(2, "0.2.36"), CancellationToken.None)).Outcome);
        var pipe = new Pipe();
        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        node.Respond = () =>
        {
            downloading.TrySetResult();
            return new StreamContent(pipe.Reader.AsStream());
        };
        AssertEx.Equal(RuntimeActionOutcome.Started, (await service.InstallAsync(CancellationToken.None)).Outcome);
        await downloading.Task.WaitAsync(TimeSpan.FromSeconds(15));
        AssertEx.Equal(1, node.Store.Read().Saved.Retiring.Count);
        if (importDuringInstall)
        {
            AssertEx.Equal(RuntimeActionOutcome.Completed, (await service.ImportAsync(node.Catalog(3, null), CancellationToken.None)).Outcome);
            node.Respond = null;
            await pipe.Writer.WriteAsync(node.Download);
            await pipe.Writer.CompleteAsync();
            await node.FinishAsync("Failed");
        }
        else
        {
            AssertEx.Equal(RuntimeActionOutcome.Completed, (await service.CancelAsync(CancellationToken.None)).Outcome);
            await node.FinishAsync("Cancelled");
            await pipe.Writer.CompleteAsync();
        }

        var state = node.Store.Read();
        AssertEx.Equal(id, state.Saved.ActiveId);
        AssertEx.Empty(state.Saved.Retiring);
        AssertEx.Equal(1, Directory.GetDirectories(node.Store.Root, "version-*").Length);
    }
}
