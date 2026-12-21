namespace XE_Local_AI_Engine.Tests.Providers.Vllm;

using System.IO.Compression;
using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using NSubstitute;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Python;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Providers.Vllm.Implementation;
using XE_Local_AI_Engine.Tests.Providers.HuggingFace;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

[Category(TestCategories.Unit)]
public sealed class VllmVersionTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Test]
    [RunOn(OS.Linux)]
    [SupportedOSPlatform("linux")]
    public async Task Startup_ReclaimsOnlyOwnedIncompleteFiles_AndDefersWhileLeased()
    {
        using var root = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var node = root.Restart(trust: Trust(signer), clock: Clock());
        var bytes = Profile();
        var profile = VllmProfile.Parse(bytes);
        await AcceptAsync(node, Catalog(signer, 1, profile: bytes));

        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var directory = root.Layout.Project(profile.Id);
        var wheels = Directory.CreateDirectory(Path.Combine(directory, "wheels")).FullName;
        File.SetUnixFileMode(root.Layout.Root, owner);
        File.SetUnixFileMode(directory, owner);
        var marker = Path.Combine(directory, ".xe-installing");
        var environment = Directory.CreateDirectory(Path.Combine(directory, ".venv")).FullName;
        var cached = Path.Combine(wheels, profile.Wheels[0].Filename);
        var partial = $"{cached}.{Guid.NewGuid():N}.part";
        var unrelated = Path.Combine(wheels, "other.part");
        foreach (var path in new[]
                 {
                     marker,
                     cached,
                     partial,
                     unrelated
                 })
        {
            await File.WriteAllTextAsync(path, "preserve");
        }

        await node.Service.RecoverInterruptedAsync(CancellationToken.None);
        AssertEx.True(Directory.Exists(environment));
        AssertEx.True(File.Exists(partial));

        await File.WriteAllTextAsync(marker, profile.Id);
        using (var lease = root.Service.AcquireUseLockOrNull())
        {
            AssertEx.NotNull(lease);
            await node.Service.RecoverInterruptedAsync(CancellationToken.None);
            AssertEx.True(Directory.Exists(environment));
            AssertEx.True(File.Exists(partial));
        }

        await node.Service.RecoverInterruptedAsync(CancellationToken.None);

        AssertEx.False(Directory.Exists(environment));
        AssertEx.False(File.Exists(partial));
        AssertEx.Equal("preserve", await File.ReadAllTextAsync(cached));
        AssertEx.Equal("preserve", await File.ReadAllTextAsync(unrelated));

        Directory.CreateDirectory(environment);
        await AcceptAsync(node, Catalog(signer, 2));
        await node.Service.RecoverInterruptedAsync(CancellationToken.None);
        AssertEx.False(Directory.Exists(environment));
        AssertEx.Equal("preserve", await File.ReadAllTextAsync(cached));
        AssertEx.Null((await node.Service.ListVersionsAsync(CancellationToken.None)).ActiveId);
        AssertEx.Empty(node.Runner.Invocations);
    }

    [Test]
    [RunOn(OS.Linux)]
    [SupportedOSPlatform("linux")]
    public async Task InterruptedActiveRepair_AnOldTreeReceiptCannotAuthorizeTheIncompleteEnvironment()
    {
        using var root = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var trust = Trust(signer);
        using var node = root.Restart(trust: trust, clock: Clock());
        var bytes = Profile();
        var profile = VllmProfile.Parse(bytes);
        var catalog = Catalog(signer, 1, profile: bytes);
        await AcceptAsync(node, catalog);
        var interpreter = await SeedInstalledProfileAsync(root, profile, catalog);
        AssertEx.Equal(interpreter, node.Service.ResolveInterpreterPath());
        var directory = root.Layout.Project(profile.Id);
        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        File.SetUnixFileMode(root.Layout.Root, owner);
        File.SetUnixFileMode(directory, owner);
        await File.WriteAllTextAsync(Path.Combine(directory, ".xe-installing"), profile.Id);
        var wheels = Directory.CreateDirectory(Path.Combine(directory, "wheels")).FullName;
        var retained = Path.Combine(wheels, profile.Wheels[0].Filename);
        await File.WriteAllTextAsync(retained, "intact");
        var partial = $"{retained}.{Guid.NewGuid():N}.part";
        await File.WriteAllTextAsync(partial, "partial");

        using var peer = node.Restart(trust: trust, clock: Clock());
        AssertEx.Null(peer.Service.ResolveInterpreterPath());
        AssertEx.Null(peer.Service.AcquireUseLockOrNull());
        var status = peer.Service.GetStatus();
        AssertEx.False(status.InterpreterPresent);
        AssertEx.Equal(VllmRuntimePhase.Failed, status.Phase);
        AssertEx.False(await peer.Service.VerifyBeforeStartAsync(AssertEx.NotNull(status.Installed), CancellationToken.None));
        var list = await peer.Service.ListVersionsAsync(CancellationToken.None);
        AssertEx.False(list.Choices.Single(row => row.Id == profile.Id).InstallationVerified);
        await peer.Service.RecoverInterruptedAsync(CancellationToken.None);
        AssertEx.False(File.Exists(interpreter));
        AssertEx.False(File.Exists(partial));
        AssertEx.Equal("intact", await File.ReadAllTextAsync(retained));
        AssertEx.True(File.Exists(VllmRuntimeLayout.TreeStatePathIn(directory)));
        AssertEx.Null(node.Service.ResolveInterpreterPath());
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task UnreadableCatalog_IsNotReportedAsABusyServerOnRemoval()
    {
        using var root = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        var path = Path.Combine(root.RuntimeCacheRoot, "vllm-catalog.json");
        await File.WriteAllTextAsync(path, "{");
        AssertEx.Equal(VllmRuntimeRemoveOutcome.InvalidPolicy, await root.Service.RemoveAsync(CancellationToken.None));
        AssertEx.Equal("{", await File.ReadAllTextAsync(path));
        AssertEx.Empty(root.Runner.Invocations);
    }

    [Test]
    public async Task ShippingServiceDoesNotTrustAnImportedKey_AndFixtureRejectsAmbiguousOrDamagedMetadata()
    {
        using var root = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var document = Catalog(signer, 1);
        AssertEx.False((await root.Service.ListVersionsAsync(CancellationToken.None)).CanImport);
        AssertEx.Equal(RuntimeActionOutcome.Unsupported, (await root.Service.ImportAsync(document, CancellationToken.None)).Outcome);

        using var node = root.Restart(trust: Trust(signer), clock: Clock());
        foreach (var invalid in new[]
                 {
                     document.Insert(1, "\"keyId\":\"test\","),
                     document.Insert(1, "\"publicKey\":\"other\","),
                     Catalog(other, 1),
                     Catalog(signer, 1, issue: Now.AddMinutes(6)),
                     Catalog(signer, 1, issue: Now.AddDays(-2)),
                     Sign(signer, "{\"sequence\":1,\"sequence\":2}"u8.ToArray()),
                     Sign(signer, "{}"u8.ToArray()),
                     new string('x', RuntimeProfileTrust.MaxBytes + 1)
                 })
        {
            await RefusedAsync(node, invalid);
        }

        AssertEx.Equal(0L, (await node.Service.ListVersionsAsync(CancellationToken.None)).Generation);
        AssertEx.Empty(node.Runner.Invocations);
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task ARevocationWhileLeased_BlocksFurtherStartsAndSurvivesRemovalAndNewerCatalogs()
    {
        using var root = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        _ = await root.InstallToCompletionAsync();
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var trust = Trust(signer);
        var clock = Clock();
        using var node = root.Restart(trust: trust, clock: clock);
        using var peer = root.Restart(trust: trust, clock: clock);
        var list = await node.Service.ListVersionsAsync(CancellationToken.None);
        var baseline = AssertEx.NotNull(list.ActiveId);
        using (var lease = AssertEx.NotNull(peer.Service.AcquireUseLockOrNull()))
        {
            await AcceptAsync(node, Catalog(signer, 2, revoked: [baseline]));
            AssertEx.Null(peer.Service.AcquireUseLockOrNull());
            AssertEx.Null(peer.Service.ResolveInterpreterPath());
            AssertEx.Equal(VllmCatalogStore.Revoked, peer.Service.GetStatus().BlockedReason);
            AssertEx.Equal(VllmRuntimeRemoveOutcome.InUse, await node.Service.RemoveAsync(CancellationToken.None));
        }

        AssertEx.Equal(VllmRuntimeRemoveOutcome.Removed, await node.Service.RemoveAsync(CancellationToken.None));
        await RefusedAsync(peer, Catalog(signer, 1));
        await AcceptAsync(peer, Catalog(signer, 3));
        var after = await node.Service.ListVersionsAsync(CancellationToken.None);
        AssertEx.Null(after.ActiveId);
        AssertEx.Null(after.RecommendedId);
        AssertEx.Equal(VllmCatalogStore.Revoked, after.Choices.Single().BlockedReason);
        AssertEx.Equal(RuntimeActionOutcome.Refused, (await node.Service.SelectAsync(baseline, after.Generation, true, CancellationToken.None)).Outcome);
    }

    [Test]
    [RunOn(OS.Linux)]
    [SupportedOSPlatform("linux")]
    public async Task Removal_WhenUnlinkIsDenied_LeavesTheSurvivingTreeBlockedAndCanRetry()
    {
        Skip.Unless(LinuxFileStatus.EffectiveUserId != 0, "A root process can bypass the directory permissions used to force removal failure.");
        using var root = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var trust = Trust(signer);
        using var node = root.Restart(trust: trust, clock: Clock());
        var bytes = Profile();
        var profile = VllmProfile.Parse(bytes);
        var catalog = Catalog(signer, 1, profile: bytes);
        await AcceptAsync(node, catalog);
        var interpreter = await SeedInstalledProfileAsync(root, profile, catalog);
        var receipt = AssertEx.NotNull(node.Service.GetStatus().Installed);
        await File.AppendAllTextAsync(AssertEx.NotNull(new FileInfo(interpreter).LinkTarget), "changed");
        AssertEx.False(await node.Service.VerifyBeforeStartAsync(receipt, CancellationToken.None));

        var mode = File.GetUnixFileMode(root.Layout.Root);
        File.SetUnixFileMode(root.Layout.Root, UnixFileMode.UserExecute);
        try
        {
            await AssertEx.ThrowsAsync<ManagedPythonException>(() => node.Service.RemoveAsync(CancellationToken.None));
        }
        finally
        {
            File.SetUnixFileMode(root.Layout.Root, mode);
        }

        using var restarted = root.Restart(trust: trust, clock: Clock());
        AssertEx.Equal(VllmCatalogStore.DamageNotice, restarted.Service.GetStatus().BlockedReason);
        AssertEx.Null(restarted.Service.ResolveInterpreterPath());
        AssertEx.Equal(VllmRuntimeRemoveOutcome.Removed, await restarted.Service.RemoveAsync(CancellationToken.None));
        var list = await restarted.Service.ListVersionsAsync(CancellationToken.None);
        AssertEx.Null(list.ActiveId);
        AssertEx.False(list.Choices.Single(row => row.Id == profile.Id).Installed);
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task Rotation_RetainsTheVerifiedLocalProfileWithoutReauthorizingItsDownload()
    {
        using var root = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var trust = Trust(signer);
        var clock = Clock();
        using var node = root.Restart(trust: trust, clock: clock);
        var bytes = Profile();
        var profile = VllmProfile.Parse(bytes);
        var catalog = Catalog(signer, 1, profile: bytes);
        await AcceptAsync(node, catalog);
        var interpreter = await SeedInstalledProfileAsync(root, profile, catalog);
        await AcceptAsync(node, Catalog(signer, 2));
        using var peer = node.Restart(trust: trust, clock: clock);
        AssertEx.Equal(interpreter, peer.Service.ResolveInterpreterPath());
        var list = await peer.Service.ListVersionsAsync(CancellationToken.None);
        AssertEx.True(list.Choices.Single(row => row.Id == profile.Id).InstallationVerified);
        AssertEx.NotEqual(list.RecommendedId, profile.Id);
        AssertEx.True(peer.Service.GetStatus().SupportSnapshot is { } support && support.Span.SequenceEqual(profile.Snapshot));

        var python = AssertEx.NotNull(new FileInfo(interpreter).LinkTarget);
        var receipt = AssertEx.NotNull(peer.Service.GetStatus().Installed);
        File.Delete(interpreter);
        var denied = await peer.Service.SelectAsync(profile.Id, list.Generation, true, CancellationToken.None);
        AssertEx.Equal(RuntimeActionOutcome.Refused, denied.Outcome);
        AssertEx.Empty(peer.Runner.Invocations);
        _ = File.CreateSymbolicLink(interpreter, python);
        using (var usage = AssertEx.NotNull(peer.Service.AcquireUseLockOrNull()))
        {
            AssertEx.True(await peer.Service.VerifyBeforeStartAsync(receipt, CancellationToken.None));
            await File.WriteAllTextAsync(python, "modified");
            AssertEx.False(await peer.Service.VerifyBeforeStartAsync(receipt, CancellationToken.None));
        }

        AssertEx.Null(node.Service.ResolveInterpreterPath());
        var invalid = await node.Service.ListVersionsAsync(CancellationToken.None);
        AssertEx.True(invalid.Generation > list.Generation);
        AssertEx.False(invalid.Choices.Single(row => row.Id == profile.Id).InstallationVerified);
        AssertEx.Equal(VllmCatalogStore.DamageNotice, node.Service.GetStatus().BlockedReason);
        AssertEx.NotNull(invalid.Choices.Single(row => row.Id == profile.Id).BlockedReason);
        await AcceptAsync(node, Catalog(signer, 3, profile: bytes));
        var authorized = await peer.Service.ListVersionsAsync(CancellationToken.None);
        AssertEx.Null(authorized.Choices.Single(row => row.Id == profile.Id).BlockedReason);
        AssertEx.Equal(VllmCatalogStore.DamageNotice, authorized.Notice);
        AssertEx.Null(peer.Service.AcquireUseLockOrNull());
        using (var lease = new FileStream(root.Layout.LockPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var busy = await peer.Service.SelectAsync(profile.Id, authorized.Generation, true, CancellationToken.None);
            AssertEx.Equal(RuntimeActionOutcome.Busy, busy.Outcome, busy.Message);
        }

        await AcceptAsync(node, Catalog(signer, 4, revoked: [profile.Id]));
        AssertEx.Null(peer.Service.ResolveInterpreterPath());
        AssertEx.Equal(VllmRuntimeInstallOutcome.Revoked, (await peer.Service.InstallAsync(CancellationToken.None)).Outcome);
    }

    [Test]
    public async Task Selection_OneByteBelowTheProfileBudget_RefusesBeforeStagingOrBootstrap()
    {
        using var root = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var node = root.Restart(trust: Trust(signer), clock: Clock());
        var bytes = Profile();
        var profile = VllmProfile.Parse(bytes);
        await AcceptAsync(node, Catalog(signer, 1, profile: bytes));
        var list = await node.Service.ListVersionsAsync(CancellationToken.None);
        var choice = list.Choices.Single(row => row.Id == profile.Id);
        var budget = profile.DownloadBytes + 2 * profile.InstalledBytes + (2L << 30);
        AssertEx.Equal<long?>(budget, choice.RequiredFreeBytes);
        node.Space.GetAvailableFreeBytes(node.Layout.Root).Returns(budget - 1);

        var result = await node.Service.SelectAsync(choice.Id, list.Generation, true, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.InsufficientDisk, result.Outcome, result.Message);
        AssertEx.False(Directory.Exists(node.Layout.Project(profile.Id)));
        AssertEx.Empty(node.Runner.Invocations);
        AssertEx.Equal(list.Generation, (await node.Service.ListVersionsAsync(CancellationToken.None)).Generation);
    }

    [Test]
    public async Task IdenticalReplay_DoesNotResetExpiryOrSequence_AndOfflineSelectionNeedsAllComponents()
    {
        using var root = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var clock = Clock();
        using var node = root.Restart(trust: Trust(signer), clock: clock);
        var document = Catalog(signer, 3, profile: Profile());
        await AcceptAsync(node, document);
        var list = await node.Service.ListVersionsAsync(CancellationToken.None);
        var choice = list.Choices.Single(row => row.Id == list.RecommendedId);
        AssertEx.Equal("0.35.0 (r1)", choice.Version);
        AssertEx.False(choice.Installed);
        AssertEx.True(choice.DownloadBytes > 0);
        await AcceptAsync(node, document);
        await RefusedAsync(node, Catalog(signer, 3));
        await RefusedAsync(node, Catalog(signer, 2));
        AssertEx.Equal(list.Generation, (await node.Service.ListVersionsAsync(CancellationToken.None)).Generation);
        AssertEx.Equal(RuntimeActionOutcome.Refused, (await node.Service.SelectAsync(choice.Id, list.Generation, false, CancellationToken.None)).Outcome);
        AssertEx.Equal(RuntimeActionOutcome.Refused, (await node.Service.SelectAsync(choice.Id, list.Generation - 1, true, CancellationToken.None)).Outcome);
        clock.GetUtcNow().Returns(Now.AddMinutes(-1));
        await RefusedAsync(node, Catalog(signer, 4));
        clock.GetUtcNow().Returns(Now.AddDays(1));
        await RefusedAsync(node, document);
        AssertEx.NotNull((await node.Service.ListVersionsAsync(CancellationToken.None)).Choices.Single(row => row.Id == choice.Id).BlockedReason);
        AssertEx.Empty(node.Runner.Invocations);
    }

    [Test]
    [Arguments("flashinfer-jit-cache-sm120f")]
    [Arguments("torchaudio")]
    [Arguments("transformers")]
    public void MissingCompanion_OrUntrustedSource_IsRejectedBeforeInstallation(string missing)
    {
        _ = AssertEx.Throws<InvalidDataException>(() => VllmProfile.Parse(Profile(missing)));
        _ = AssertEx.Throws<InvalidDataException>(() => VllmProfile.Parse(Profile(badSource: missing)));
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task InstalledEnvironment_RejectsExternalLinksAndDetectsSameSizeEdits()
    {
        using var root = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        var path = root.Layout.Project(new string('e', 64));
        var site = Directory.CreateDirectory(Path.Combine(path, ".venv", "lib")).FullName;
        var file = Path.Combine(site, "package.py");
        await File.WriteAllTextAsync(file, "old");
        var before = await VllmEnvironmentIntegrity.ComputeAsync(path, CancellationToken.None);
        var stamp = await VllmEnvironmentIntegrity.ComputeAsync(path, CancellationToken.None, metadataOnly: true);
        AssertEx.Equal(stamp, await VllmEnvironmentIntegrity.ComputeAsync(path, CancellationToken.None, metadataOnly: true));
        var mtime = File.GetLastWriteTimeUtc(file);
        var replacement = Path.Combine(site, "update.py");
        await File.WriteAllTextAsync(replacement, "new");
        File.SetLastWriteTimeUtc(replacement, mtime);
        File.Move(replacement, file, overwrite: true);
        AssertEx.NotEqual(stamp, await VllmEnvironmentIntegrity.ComputeAsync(path, CancellationToken.None, metadataOnly: true));
        AssertEx.False(string.Equals(before, await VllmEnvironmentIntegrity.ComputeAsync(path, CancellationToken.None), StringComparison.Ordinal));
        Directory.CreateSymbolicLink(Path.Combine(site, "alias"), root.RuntimeCacheRoot);
        _ = await AssertEx.ThrowsAsync<ManagedPythonException>(() => VllmEnvironmentIntegrity.ComputeAsync(path, CancellationToken.None, metadataOnly: true));
        _ = await AssertEx.ThrowsAsync<ManagedPythonException>(() => VllmEnvironmentIntegrity.ComputeAsync(path, CancellationToken.None));
    }

    [Test]
    public async Task OfflineWheelSet_RejectsMissingDamagedAndUnsafeEntries_WithoutHttpOrPublishing()
    {
        using var root = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler(static (_, _) => throw new InvalidOperationException("Unexpected HTTP"));
        using var client = new HttpClient(handler);
        var profile = VllmProfile.Parse(Profile());
        var directory = root.Layout.Project(profile.Id);
        var wheel = profile.Wheels[0];
        var path = Path.Combine(directory, "wheels", wheel.Filename);
        _ = await AssertEx.ThrowsAsync<ManagedPythonException>(StageAsync);
        await File.WriteAllBytesAsync(path, new byte[wheel.Bytes]);
        _ = await AssertEx.ThrowsAsync<ManagedPythonException>(StageAsync);

        await using var memory = new MemoryStream();
        await using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            _ = zip.CreateEntry("../escape");
        }

        var bytes = memory.ToArray();
        profile.Wheels[0] = new VllmProfile.Wheel
        {
            Name = wheel.Name,
            Version = wheel.Version,
            Filename = wheel.Filename,
            Source = wheel.Source,
            Bytes = bytes.Length,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes))
        };
        await File.WriteAllBytesAsync(path, bytes);
        var failure = await AssertEx.ThrowsAsync<ManagedPythonException>(StageAsync);
        AssertEx.True(failure.Message.Contains("unsafe archive", StringComparison.Ordinal));
        AssertEx.Equal(0, handler.CallCount);
        AssertEx.False(File.Exists(Path.Combine(directory, VllmRuntimeLayout.LockfileName)));

        async Task StageAsync() =>
            await VllmWheelhouse.StageAsync(client, profile, directory, false, static _ => { }, CancellationToken.None);
    }

    [Test]
    public async Task DamagedOfflineWheel_IsReplacedOnlyAfterExplicitConsentAndAVerifiedResponse()
    {
        using var root = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        var profile = VllmProfile.Parse(Profile());
        var directory = root.Layout.Project(profile.Id);
        var wheels = Directory.CreateDirectory(Path.Combine(directory, "wheels")).FullName;
        var wheel = profile.Wheels[0];
        var path = Path.Combine(wheels, wheel.Filename);
        await File.WriteAllTextAsync(path, "old");
        await using var memory = new MemoryStream();
        await using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            _ = zip.CreateEntry("package/data");
        }

        var bytes = memory.ToArray();
        profile.Wheels[0] = new VllmProfile.Wheel
        {
            Name = wheel.Name,
            Version = wheel.Version,
            Filename = wheel.Filename,
            Source = wheel.Source,
            Bytes = bytes.Length,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes))
        };
        var body = new byte[bytes.Length];
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body)
            });
        using var client = new HttpClient(handler);
        _ = await AssertEx.ThrowsAsync<ManagedPythonException>(() => StageAsync(false));
        AssertEx.Equal(0, handler.CallCount);
        _ = await AssertEx.ThrowsAsync<ManagedPythonException>(() => StageAsync(true));
        AssertEx.Equal("old", await File.ReadAllTextAsync(path));
        body = bytes;

        // The second distribution has a different signed hash. Only the first wheel can publish.
        _ = await AssertEx.ThrowsAsync<ManagedPythonException>(() => StageAsync(true));
        var repaired = await File.ReadAllBytesAsync(path);
        AssertEx.True(bytes.SequenceEqual(repaired));
        AssertEx.Equal(3, handler.CallCount);
        AssertEx.Equal(1, Directory.GetFiles(wheels).Length);
        AssertEx.False(File.Exists(Path.Combine(directory, VllmRuntimeLayout.LockfileName)));

        async Task StageAsync(bool download) =>
            await VllmWheelhouse.StageAsync(client, profile, directory, download, static _ => { }, CancellationToken.None);
    }

    [Test]
    public async Task WheelDownload_RejectsOffOriginRedirect_AndCleansPartialFile()
    {
        using var root = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler(static (_, _) =>
            new HttpResponseMessage(HttpStatusCode.Found)
            {
                Headers =
                {
                    Location = new Uri("https://example.invalid/release")
                }
            });
        using var client = new HttpClient(handler);
        var profile = VllmProfile.Parse(Profile());
        profile.Wheels[0] = profile.Wheels.First(static wheel => wheel.Source == "flashinfer");
        var directory = root.Layout.Project(profile.Id);
        var failure = await AssertEx.ThrowsAsync<ManagedPythonException>(() =>
            VllmWheelhouse.StageAsync(client, profile, directory, true, static _ => { }, CancellationToken.None));
        AssertEx.True(failure.Message.Contains("redirected outside", StringComparison.Ordinal));
        AssertEx.Equal(1, handler.CallCount);
        AssertEx.Empty(Directory.GetFiles(Path.Combine(directory, "wheels")));
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task RevokedActiveAndPrevious_LeaveTheThirdVerifiedVersionAvailableForExplicitOfflineRecovery()
    {
        using var root = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        var baseline = AssertEx.NotNull((await root.InstallToCompletionAsync()).Installed).SelectionId;
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var node = root.Restart(trust: Trust(signer), clock: Clock());
        var previous = Profile();
        var active = Profile(revision: 2);
        var previousId = VllmProfile.Parse(previous).Id;
        var activeId = VllmProfile.Parse(active).Id;
        _ = await SeedInstalledProfileAsync(root, VllmProfile.Parse(previous), Catalog(signer, 1, profile: previous), baseline);
        _ = await SeedInstalledProfileAsync(root, VllmProfile.Parse(active), Catalog(signer, 2, profile: active), previousId);
        await AcceptAsync(node, Catalog(signer, 3, revoked: [activeId, previousId]));
        var blocked = await node.Service.ListVersionsAsync(CancellationToken.None);
        AssertEx.Equal(activeId, blocked.ActiveId);
        AssertEx.Equal(previousId, blocked.PreviousId);
        AssertEx.Equal(baseline, blocked.RecommendedId);
        AssertEx.Null(node.Service.ResolveInterpreterPath());
        foreach (var id in new[]
                 {
                     activeId,
                     previousId
                 })
        {
            AssertEx.Equal(VllmCatalogStore.Revoked, blocked.Choices.Single(row => row.Id == id).BlockedReason);
            AssertEx.Equal(RuntimeActionOutcome.Refused, (await node.Service.SelectAsync(id, blocked.Generation, false, CancellationToken.None)).Outcome);
        }

        var repair = await node.Service.SelectAsync(baseline, blocked.Generation, false, CancellationToken.None);
        AssertEx.Equal(RuntimeActionOutcome.Started, repair.Outcome, repair.Message);
        await node.Service.DrainAsync(CancellationToken.None);
        var restored = await node.Service.ListVersionsAsync(CancellationToken.None);
        AssertEx.Equal(baseline, restored.ActiveId, node.Service.GetStatus().SanitizedError);
        AssertEx.True(restored.Generation > blocked.Generation);
        AssertEx.True(restored.Choices.Single(row => row.Id == baseline).InstallationVerified);
        AssertEx.NotNull(node.Service.ResolveInterpreterPath());
        await AcceptAsync(node, Catalog(signer, 4, revoked: [baseline]));
        var none = await node.Service.ListVersionsAsync(CancellationToken.None);
        AssertEx.Null(none.RecommendedId);
        AssertEx.True(none.Choices.All(row => row.BlockedReason == VllmCatalogStore.Revoked));
        AssertEx.Null(node.Service.AcquireUseLockOrNull());
    }

    private static async Task<string> SeedInstalledProfileAsync(VllmRuntimeHarness root, VllmProfile profile, string catalog, string? previousId = null)
    {
        var directory = root.Layout.Project(profile.Id);
        var interpreter = VllmRuntimeLayout.InterpreterIn(directory);
        var python = Path.Combine(root.Toolchain.PythonInstallDirectory, $"cpython-{profile.Python}-linux-x86_64-gnu", "bin", "python" + ManagedPythonPins.PythonMinor);
        Directory.CreateDirectory(Path.GetDirectoryName(interpreter)!);
        Directory.CreateDirectory(Path.GetDirectoryName(python)!);
        await File.WriteAllTextAsync(python, "fixture");
        _ = File.CreateSymbolicLink(interpreter, python);
        await File.WriteAllTextAsync(VllmCatalogStore.ReceiptPath(directory), catalog);
        var receipt = new InstalledVllmRuntime
        {
            VersionId = profile.Id,
            Generation = profile.Revision + 1,
            PreviousId = previousId,
            ProfileId = VllmRuntimeLayout.ProfileId,
            ProfileRevision = profile.Revision,
            Rid = profile.Rid,
            PythonMinor = ManagedPythonPins.PythonMinor,
            UvVersion = profile.Uv,
            PythonInstallDirectory = root.Toolchain.PythonInstallDirectory,
            PythonVersion = profile.Python,
            TorchVersion = profile.Package("torch"),
            TorchCudaVersion = profile.Cuda,
            VllmVersion = profile.Package("vllm"),
            FlashInferVersion = profile.Package("flashinfer-python"),
            InstalledAtUtc = Now,
            EnvironmentSha256 = await VllmEnvironmentIntegrity.ComputeAsync(directory, CancellationToken.None),
            LockfileSha256 = new string('a', 64),
            SnapshotSha256 = Convert.ToHexStringLower(SHA256.HashData(profile.Snapshot))
        };
        await new InstalledVllmRuntimeStore(VllmRuntimeLayout.TreeStatePathIn(directory)).WriteAsync(receipt);
        await new InstalledVllmRuntimeStore(root.Layout.StatePath).WriteAsync(receipt);
        return interpreter;
    }

    private static TimeProvider Clock()
    {
        var clock = Substitute.For<TimeProvider>();
        clock.GetUtcNow().Returns(Now);
        return clock;
    }

    private static async Task AcceptAsync(VllmRuntimeHarness node, string document)
    {
        var result = await node.Service.ImportAsync(document, CancellationToken.None);
        AssertEx.Equal(RuntimeActionOutcome.Completed, result.Outcome, result.Message);
    }

    private static async Task RefusedAsync(VllmRuntimeHarness node, string document) =>
        AssertEx.Equal(RuntimeActionOutcome.Refused, (await node.Service.ImportAsync(document, CancellationToken.None)).Outcome);

    private static RuntimeProfileTrust Trust(ECDsa signer) =>
        new(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["test"] = Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo())
        });

    private static string Catalog(ECDsa signer, long sequence, DateTimeOffset? issue = null, string[]? revoked = null, byte[]? profile = null)
    {
        var issued = issue ?? Now;
        var id = profile is null ? null : Convert.ToHexStringLower(SHA256.HashData(profile));
        var payload = new SignedRuntimeCatalog
        {
            Schema = 1,
            RuntimeId = "vllm",
            Sequence = sequence,
            IssuedAtUtc = issued,
            ExpiresAtUtc = issued.AddDays(1),
            LatestStable = "0.35.0",
            RecommendedId = id,
            RevokedIds = revoked ?? [],
            Profiles = profile is null ? [] : [profile]
        };
        return Sign(signer, JsonSerializer.SerializeToUtf8Bytes(payload, Json));
    }

    private static string Sign(ECDsa signer, byte[] payload) =>
        JsonSerializer.Serialize(new
        {
            keyId = "test",
            payload,
            signature = signer.SignData(payload, HashAlgorithmName.SHA256)
        }, Json);

    private static byte[] Profile(string? omit = null, string? badSource = null, int revision = 1)
    {
        var hash = new string('c', 64);
        string[] packages =
        [
            "vllm", "torch", "torchvision", "torchaudio", "transformers", "xgrammar", "triton", "nvidia-cuda-runtime",
            "flashinfer-python", "flashinfer-cubin", "flashinfer-jit-cache", "flashinfer-jit-cache-sm80", "flashinfer-jit-cache-sm89",
            "flashinfer-jit-cache-sm90a", "flashinfer-jit-cache-sm100a", "flashinfer-jit-cache-sm103a", "flashinfer-jit-cache-sm120f"
        ];
        return JsonSerializer.SerializeToUtf8Bytes(new VllmProfile
        {
            Adapter = 1,
            Revision = revision,
            Rid = "linux-x64",
            Python = ManagedPythonPins.PythonMinor + ".2",
            PythonSha256 = hash,
            Uv = ManagedPythonPins.UvVersion,
            UvSha256 = hash,
            OriginalProjectSha256 = hash,
            OriginalLockSha256 = hash,
            Cuda = "13.2",
            MinDriver = "580.90",
            Compute = "12.0",
            InstalledBytes = 10000,
            Snapshot = """
                       {"vllmVersion":"0.35.0","transformersVersion":"1.0","architectures":{"Tiny":"text-generation"},
                        "toolParsers":["tool"],"reasoningParsers":["parser"],"modelTypes":["tiny"]}
                       """u8.ToArray(),
            Wheels = [.. packages.Where(name => name != omit).Select(Wheel)]
        }, Json);

        VllmProfile.Wheel Wheel(string name)
        {
            var torch = name.StartsWith("torch", StringComparison.Ordinal);
            var jit = name.StartsWith("flashinfer-jit", StringComparison.Ordinal);
            var version = name switch
            {
                "vllm" => "0.35.0",
                _ when torch => "1.0+cu132",
                _ when jit => "1.0+cu130",
                _ => "1.0"
            };
            var source = name switch
            {
                "flashinfer-cubin" => "flashinfer",
                _ when jit => "flashinfer",
                _ when torch => "cu132",
                _ => hash
            };
            return new VllmProfile.Wheel
            {
                Name = name,
                Version = version,
                Source = name == badSource ? "../other" : source,
                Filename = $"{name.Replace('-', '_')}-{version}-py3-none-any.whl",
                Bytes = 100,
                Sha256 = hash
            };
        }
    }
}
