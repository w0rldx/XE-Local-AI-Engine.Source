namespace XE_Local_AI_Engine.Tests.AgentHome;

using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Services.AgentHome;
using XE_Local_AI_Engine.Client.Services.AgentHome.Implementation;
using XE_Local_AI_Engine.Client.Services.AgentHome.Tools;
using XE_Local_AI_Engine.Client.Services.AgentHome.Tools.Implementation;
using XE_Local_AI_Engine.Client.Services.Compute;
using XE_Local_AI_Engine.Client.Services.DocumentIngestion;
using XE_Local_AI_Engine.Client.Services.Sandbox;
using XE_Local_AI_Engine.Client.Services.Sandbox.Fake;
using XE_Local_AI_Engine.Client.Services.Workspace;
using XE_Local_AI_Engine.Client.Services.Workspace.Implementation;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Builders;
using XE_Local_AI_Engine.Tests.Testing.Mocks;

/// <summary>
///     Service-level coverage: the real <see cref="AgentHomeService" /> drives the real
///     <see cref="AgentHomeManifestService" /> (temp host root) and the <see cref="FakeSandboxRuntimeProvider" />
///     end-to-end, with a fake resolver/identity injected through a real scope factory. No Docker, no model runtime.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class AgentHomeServiceTests : IDisposable
{
    private static readonly DateTimeOffset FixedNow = new(year: 2026, month: 5, day: 29, hour: 12, minute: 0, second: 0, TimeSpan.Zero);

    private readonly List<string> _tempRoots = [];

    public void Dispose()
    {
        foreach (var root in _tempRoots)
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }
    }

    /// <summary>
    ///     The AgentHome half of the <c>RequireEgressDenial</c> matrix: the create site × the switch × whether the
    ///     backend can deny. Four cases, and the one that matters most is the fail-closed pair — a node that asked for
    ///     denial and cannot get it must be refused with a message naming the key it set, not served the host's
    ///     network. Development Mode's four live in <c>DevelopmentSandboxEgressTests</c>.
    /// </summary>
    [Test]
    [Arguments(false, false, SandboxNetworkPolicy.Unrestricted)]
    [Arguments(false, true, SandboxNetworkPolicy.None)]
    [Arguments(true, true, SandboxNetworkPolicy.None)]
    public async Task PrepareAsync_RequestsTheEgressPostureTheSwitchAndTheBackendImply(bool requireDenial,
        bool backendCanDeny,
        SandboxNetworkPolicy expected)
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new CapabilityOverridingProvider(new FakeSandboxRuntimeProvider(clock), backendCanDeny);
        using var harness = CreateHarness(clock,
            provider,
            new FakeSelectedFolderResolver(),
            sandboxOptions: new SandboxOptions
            {
                RequireEgressDenial = requireDenial
            });

        _ = await harness.Service.PrepareAsync(new AgentHomePrepareRequest
        {
            SelectedFolderIds = []
        });

        AssertEx.Equal(expected, AssertEx.NotNull(provider.LastCreate).NetworkPolicy);
    }

    /// <summary>
    ///     The fourth case, and the only one that is not a posture but a refusal. It asserts the message names the
    ///     option because that is the whole reason the refusal is raised here rather than left to the backend's own
    ///     fail-closed rejection: the backend can name the missing mechanism and cannot name the switch that made it
    ///     mandatory, and only the switch is the thing an operator can act on.
    /// </summary>
    [Test]
    public async Task PrepareAsync_WhenDenialIsRequiredAndTheBackendCannotDeny_RefusesNamingTheOption()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new CapabilityOverridingProvider(new FakeSandboxRuntimeProvider(clock), canDenyEgress: false);
        using var harness = CreateHarness(clock,
            provider,
            new FakeSelectedFolderResolver(),
            sandboxOptions: new SandboxOptions
            {
                RequireEgressDenial = true
            });

        var exception = await AssertEx.ThrowsAsync<AgentHomeRequestRejectedException>(async () =>
            await harness.Service.PrepareAsync(new AgentHomePrepareRequest
            {
                SelectedFolderIds = []
            }));

        AssertEx.Contains(exception.Message, SandboxEgressPolicy.AgentOptionKey);
        AssertEx.Contains(exception.Message, SandboxWorkloads.AgentHome.Workload);
        AssertEx.Null(provider.LastCreate, "the refusal must land BEFORE a sandbox is created, not after one exists.");
    }

    /// <summary>
    ///     Under <c>high</c> AgentHome's three declared preferences are preconditions: a backend missing ANY one is refused before a sandbox
    ///     exists, naming the profile and its remedy (ADR 0020).
    /// </summary>
    /// <remarks>Under <c>low</c> the tests above are unchanged, which is the byte-identical half.</remarks>
    [Test]
    [Arguments(false, true, true)]
    [Arguments(true, false, true)]
    [Arguments(true, true, false)]
    [Arguments(false, false, false)]
    public async Task PrepareAsync_UnderTheHighProfile_WhenTheBackendLacksADeclaredAxis_RefusesNamingTheProfile(bool canDenyEgress,
        bool canLimitResources,
        bool canIsolateFilesystem)
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new CapabilityOverridingProvider(new FakeSandboxRuntimeProvider(clock), canDenyEgress, canLimitResources, canIsolateFilesystem);
        using var harness = CreateHarness(clock, provider, new FakeSelectedFolderResolver(), profile: SandboxSecurityProfile.High);

        var exception = await AssertEx.ThrowsAsync<AgentHomeRequestRejectedException>(async () =>
            await harness.Service.PrepareAsync(new AgentHomePrepareRequest
            {
                SelectedFolderIds = []
            }));

        AssertEx.Contains(exception.Message, SandboxSecurityProfilePolicy.ProfileOptionKey);
        AssertEx.Contains(exception.Message, SandboxSecurityProfilePolicy.Remedy);
        AssertEx.Contains(exception.Message, SandboxWorkloads.AgentHome.Workload);
        AssertEx.Null(provider.LastCreate, "the refusal must land BEFORE a sandbox is created, not after one exists.");
    }

    /// <summary>
    ///     The ceilings half: AgentHome's create request carries exactly what the shared derivation yields for its own
    ///     declaration, so the site cannot drift from the constant the isolation summary reports.
    /// </summary>
    [Test]
    public async Task PrepareAsync_RequestsTheNodeCeilingsTheDeclarationAndTheBackendImply()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new CapabilityOverridingProvider(new FakeSandboxRuntimeProvider(clock), canDenyEgress: true, canLimitResources: true);
        using var harness = CreateHarness(clock, provider, new FakeSelectedFolderResolver());

        _ = await harness.Service.PrepareAsync(new AgentHomePrepareRequest
        {
            SelectedFolderIds = []
        });

        AssertEx.Equal(SandboxResourceCeilings.Resolve(SandboxWorkloads.AgentHome, provider.Capabilities, new ComputeOptions(), new LocalContainerOptions()),
            AssertEx.NotNull(provider.LastCreate).ResourceLimits);
    }

    [Test]
    public async Task RunAsync_WhenPreparedWithKnownFolder_ReturnsRunScopedResult()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();
        var folderId = Guid.NewGuid();
        resolver.Add(folderId, "selected-project", CreateSourceFolder());

        using var harness = CreateHarness(clock, provider, resolver);

        var prepared = await harness.Service.PrepareAsync(new AgentHomePrepareRequest
        {
            SelectedFolderIds = [folderId.ToString()]
        });

        AssertEx.Equal(AgentHomeStatus.Ready, prepared.Layout.Manifest.Status);
        AssertEx.Equal("fake", prepared.Handle.ProviderName);
        AssertEx.Equal(expected: 1, prepared.ResolvedFolders.Count);

        var run = await harness.Service.RunAsync(new AgentHomeRunRequest
        {
            Prepared = prepared,
            Goal = "analyze the project",
            AllowedActions = ["read_workspace"]
        });

        AssertEx.NotNullOrEmpty(run.RunId);
        AssertEx.True(run.Completed, "the scripted no-op probe completes on the fake provider");
        AssertEx.Equal(expected: 0, run.ExitCode);
        AssertEx.True(Directory.Exists(run.LogPath), "the run-scoped log directory must exist");
        AssertEx.Contains(run.LogPath, Path.Combine("runs", run.RunId, "logs"));
    }

    [Test]
    public async Task PrepareAsync_WhenFolderHasMixedTree_CopiesSurvivorsExcludesSecretsAndOutputs()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();
        var folderId = Guid.NewGuid();

        var source = Path.Combine(Path.GetTempPath(), "agenthome-src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(source, "src"));
        Directory.CreateDirectory(Path.Combine(source, "bin"));
        await File.WriteAllTextAsync(Path.Combine(source, "src", "Program.cs"), "class P { }");
        await File.WriteAllTextAsync(Path.Combine(source, ".env"), "SECRET=1");
        await File.WriteAllTextAsync(Path.Combine(source, "bin", "app.dll"), "binary");
        _tempRoots.Add(source);
        resolver.Add(folderId, "selected-project", source);

        using var harness = CreateHarness(clock, provider, resolver);

        var prepared = await harness.Service.PrepareAsync(new AgentHomePrepareRequest
        {
            SelectedFolderIds = [folderId.ToString()]
        });

        AssertEx.Equal(expected: 1, prepared.FolderSnapshots.Count);
        var snapshot = prepared.FolderSnapshots[0];
        AssertEx.Equal(SelectedFolderCopyStatus.Copied, snapshot.Status);
        AssertEx.Equal(expected: 1, snapshot.CopiedFileCount);
        AssertEx.Equal("workspace/selected/selected-project", snapshot.WorkspacePath);

        var copied = provider.SnapshotSandboxPaths(prepared.Handle);
        AssertEx.Contains(copied, path => path.EndsWith("/src/Program.cs", StringComparison.Ordinal));
        AssertEx.True(copied.All(path => !path.EndsWith("/.env", StringComparison.Ordinal)), ".env must be excluded");
        AssertEx.True(copied.All(path => !path.Contains("/bin/", StringComparison.Ordinal)), "bin/ must be pruned");
    }

    [Test]
    public async Task RunAsync_WhenWorkspaceHasChanges_ExportsPatchUnderRunPatchesDirectory()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();
        var folderId = Guid.NewGuid();
        resolver.Add(folderId, "selected-project", CreateSourceFolder());

        // The fake has no real git, so script the two diff commands: one changed file and a small patch body.
        provider.RegisterCommand(GitDiffCommandKeys.NameStatus("selected-project"), exitCode: 0, "M\0selected-project/README.md\0");
        provider.RegisterCommand(GitDiffCommandKeys.PatchDiff("selected-project"), exitCode: 0, "diff --git a/selected-project/README.md b/selected-project/README.md\n");

        using var harness = CreateHarness(clock, provider, resolver);

        var prepared = await harness.Service.PrepareAsync(new AgentHomePrepareRequest
        {
            SelectedFolderIds = [folderId.ToString()]
        });
        var run = await harness.Service.RunAsync(new AgentHomeRunRequest
        {
            Prepared = prepared,
            Goal = "g",
            // export_patch is required for patch export; the service gates it on AllowedActions in addition to the
            // baseline-exists gate.
            AllowedActions = ["read_workspace", "export_patch"]
        });

        AssertEx.Equal(expected: 1, run.Patch.ChangedFileCount);
        AssertEx.False(run.Patch.Blocked, "the small scripted patch is under budget");
        AssertEx.Equal($"runs/{run.RunId}/patches/changes.patch", run.Patch.PatchRelativePath);

        var patchFile = Path.Combine(prepared.Layout.RootPath, "runs", run.RunId, "patches", "changes.patch");
        var changedFilesFile = Path.Combine(prepared.Layout.RootPath, "runs", run.RunId, "patches", "changed-files.json");
        AssertEx.True(File.Exists(patchFile), "changes.patch must be written host-side under the run dir");
        AssertEx.True(File.Exists(changedFilesFile), "changed-files.json must be written host-side under the run dir");

        var changedJson = await File.ReadAllTextAsync(changedFilesFile);
        AssertEx.Contains(changedJson, folderId.ToString());
        AssertEx.Contains(changedJson, "README.md");
        AssertEx.False(changedJson.Contains(prepared.Layout.RootPath, StringComparison.Ordinal),
            "changed-files.json must not leak a host path");
    }

    [Test]
    public async Task RunAsync_WhenNoFolderCopied_SkipsPatchExport()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();

        using var harness = CreateHarness(clock, provider, resolver);

        var prepared = await harness.Service.PrepareAsync(new AgentHomePrepareRequest
        {
            SelectedFolderIds = []
        });
        var run = await harness.Service.RunAsync(new AgentHomeRunRequest
        {
            Prepared = prepared,
            Goal = "g",
            AllowedActions = ["read_workspace"]
        });

        AssertEx.Equal(expected: 0, run.Patch.ChangedFileCount);
        AssertEx.True(run.Patch.PatchRelativePath is null, "no baseline means no patch path");
        AssertEx.True(run.Patch.ChangedFilesRelativePath is null, "no baseline means no changed-files path");
        AssertEx.True(provider.ExecutedCommands.All(command => !(command.Executable == "git" && command.Arguments.Contains("diff"))),
            "no git diff is issued when there is no baseline");
        AssertEx.False(Directory.Exists(Path.Combine(prepared.Layout.RootPath, "runs", run.RunId, "patches")),
            "no patches directory is created when nothing was exported");
    }

    [Test]
    public async Task PrepareAsync_WhenFolderIdUnknown_ClearsPriorWorkspaceBeforeRejecting()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();

        using var harness = CreateHarness(clock, provider, resolver);

        var stale = await provider.CreateOrAttachAsync(new SandboxCreateRequest
        {
            AttachKey = AnyKey(),
            RuntimeProfile = "dotnet-agent-home"
        });
        provider.WriteHostFile("stale", "old");
        await provider.CopyIntoAsync(stale, new SandboxCopyRequest
        {
            SourcePath = "stale",
            DestinationPath = AgentHomeGit.WorkspaceSelectedRoot + "/old/stale.txt"
        });

        await AssertEx.ThrowsAsync<SelectedFolderValidationException>(() =>
            harness.Service.PrepareAsync(new AgentHomePrepareRequest
            {
                SelectedFolderIds = [Guid.NewGuid().ToString()]
            }));

        var after = await provider.ConnectAsync(AnyKey());
        AssertEx.Empty(provider.SnapshotSandboxPaths(after));
    }

    [Test]
    public async Task PrepareAsync_WhenRuntimeProfileNotAllowed_ThrowsBeforeAnyProviderCall()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();
        var folderId = Guid.NewGuid();
        resolver.Add(folderId, "selected-project", CreateSourceFolder());

        using var harness = CreateHarness(clock, provider, resolver);

        await AssertEx.ThrowsAsync<AgentHomeRequestRejectedException>(() =>
            harness.Service.PrepareAsync(new AgentHomePrepareRequest
            {
                SelectedFolderIds = [folderId.ToString()],
                RuntimeProfile = "unsupported-profile"
            }));

        await AssertEx.ThrowsAsync<SandboxHandleInvalidException>(() =>
            provider.ConnectAsync(AnyKey()));
    }

    [Test]
    public async Task RunAsync_WhenCancelledDuringBlockingCommand_PropagatesCancellation()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        provider.RegisterBlockingCommand("dotnet --version");
        var resolver = new FakeSelectedFolderResolver();
        var folderId = Guid.NewGuid();
        resolver.Add(folderId, "selected-project", CreateSourceFolder());

        using var harness = CreateHarness(clock, provider, resolver);

        var prepared = await harness.Service.PrepareAsync(new AgentHomePrepareRequest
        {
            SelectedFolderIds = [folderId.ToString()]
        });

        using var cancellation = new CancellationTokenSource();
        var runTask = harness.Service.RunAsync(new AgentHomeRunRequest
            {
                Prepared = prepared,
                Goal = "g",
                AllowedActions = ["run_commands"]
            },
            cancellation.Token);

        await cancellation.CancelAsync();

        await AssertEx.ThrowsAsync<OperationCanceledException>(() => runTask);
    }

    [Test]
    public async Task PrepareAsync_WhenOwnerChanges_ReinitializesUnderNewOwner()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();
        var folderId = Guid.NewGuid();
        resolver.Add(folderId, "selected-project", CreateSourceFolder());

        var identity = new MutableIdentityProvider("owner-a", "node-1");
        using var harness = CreateHarness(clock, provider, resolver, identity);

        var first = await harness.Service.PrepareAsync(new AgentHomePrepareRequest
        {
            SelectedFolderIds = [folderId.ToString()]
        });
        AssertEx.Equal("owner-a", first.Layout.Manifest.OwnerUserId);

        identity.OwnerUserId = "owner-b";
        var second = await harness.Service.PrepareAsync(new AgentHomePrepareRequest
        {
            SelectedFolderIds = [folderId.ToString()]
        });

        AssertEx.Equal("owner-b", second.Layout.Manifest.OwnerUserId);
    }

    [Test]
    public async Task RunLifecycleAsync_WhenSecondConcurrentRunForSameOwnerNode_RejectsWithBusy()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();
        var folderId = Guid.NewGuid();
        resolver.Add(folderId, "selected-project", CreateSourceFolder());

        // The goal loop is what a run spends its time in now, so it is where the first run is held. A gate, not a
        // sleep: the test releases it, so the run's duration is the test's to choose.
        var loop = GateableGoalExecutor.Create();
        using var harness = CreateHarness(clock, provider, resolver, goalExecutor: loop.Executor);

        // First run holds the owner-node lease inside its goal loop; the second run for the SAME owner-node must be
        // rejected (not queued) while the first is in flight.
        using var firstCancellation = new CancellationTokenSource();
        var first = harness.Service.RunLifecycleAsync(NewLifecycle(folderId), firstCancellation.Token);
        await loop.WaitForEntryAsync(count: 1);

        await AssertEx.ThrowsAsync<AgentHomeBusyException>(() => harness.Service.RunLifecycleAsync(NewLifecycle(folderId)));

        // Cancel the first run to release the guard, then a later run for the same owner-node succeeds (guard released
        // in finally on cancel/timeout/success).
        await firstCancellation.CancelAsync();
        await AssertEx.ThrowsAsync<OperationCanceledException>(() => first);

        loop.Release();
        var third = await harness.Service.RunLifecycleAsync(NewLifecycle(folderId));
        AssertEx.True(third.Completed, "the guard must be released so a later run for the same owner-node succeeds");
    }

    /// <summary>
    ///     The guard is exclusive per node, so a run on a DIFFERENT node is not blocked by one in flight elsewhere. One
    ///     lease manager — the subject — is shared, and each node has its own <c>AgentHomeOptions.RootPath</c>, as two
    ///     node processes would.
    /// </summary>
    [Test]
    public async Task RunLifecycleAsync_WhenDifferentNode_NotBlockedByConcurrentRun()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();
        var folderId = Guid.NewGuid();
        resolver.Add(folderId, "selected-project", CreateSourceFolder());

        var leases = new AgentHomeExecutionLeaseManager();
        var loop = GateableGoalExecutor.Create();
        using var ownerA = CreateHarness(clock, provider, resolver, new MutableIdentityProvider("owner-a", "node-1"), leaseManager: leases, goalExecutor: loop.Executor);
        using var ownerB = CreateHarness(clock, provider, resolver, new MutableIdentityProvider("owner-b", "node-2"), leaseManager: leases, goalExecutor: loop.Executor);

        using var firstCancellation = new CancellationTokenSource();
        var first = ownerA.Service.RunLifecycleAsync(NewLifecycle(folderId), firstCancellation.Token);
        await loop.WaitForEntryAsync(count: 1);
        var firstRunLogDirectory = SingleRunLogDirectory(ownerA.RootPath);

        // A different node has its own guard, so its run is not rejected. Assert it got past the guard (a SECOND goal
        // loop is running) rather than throwing AgentHomeBusy.
        using var secondCancellation = new CancellationTokenSource();
        var second = ownerB.Service.RunLifecycleAsync(NewLifecycle(folderId), secondCancellation.Token);
        await loop.WaitForEntryAsync(count: 2);

        AssertEx.False(second.IsFaulted, "a different node must not be rejected by the first node's guard");
        AssertEx.False(first.IsFaulted, "the first run is still inside its goal loop, not faulted");
        AssertEx.True(Directory.Exists(firstRunLogDirectory),
            $"the first owner's run is still live, so nothing the second owner does may delete '{firstRunLogDirectory}' from under its logger");

        // Drain both blocked runs to leave no orphan (cancellation is cleanup here, not the assertion).
        await firstCancellation.CancelAsync();
        await secondCancellation.CancelAsync();
        await SwallowAsync(first);
        await SwallowAsync(second);
    }

    /// <summary>
    ///     The shared-root topology production has: one node, one <c>agent-home</c> tree, two accounts. While owner A's
    ///     run is in flight, owner B's run is refused with the busy answer, and A's run directory survives and keeps
    ///     logging.
    /// </summary>
    /// <remarks>
    ///     Before the guard was made node-wide, B took its own owner-node lease, its prepare saw a manifest naming A and
    ///     wiped the whole tree recursively — A's live <c>runs/&lt;id&gt;/</c> included. B's goal executor completes
    ///     at once, so without the guard B succeeds and this test fails on the missing busy answer, not on a hang.
    /// </remarks>
    [Test]
    public async Task RunLifecycleAsync_WhenDifferentOwnerSameNode_RejectsWithBusyAndKeepsTheLiveRun()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();
        var folderId = Guid.NewGuid();
        resolver.Add(folderId, "selected-project", CreateSourceFolder());

        var sharedRoot = Path.Combine(Path.GetTempPath(), "agenthome-svc-" + Guid.NewGuid().ToString("N"));
        var leases = new AgentHomeExecutionLeaseManager();
        var loop = GateableGoalExecutor.Create();
        using var ownerA = CreateHarness(clock, provider, resolver, new MutableIdentityProvider("owner-a", "node-1"),
            leaseManager: leases, goalExecutor: loop.Executor, rootPath: sharedRoot);
        using var ownerB = CreateHarness(clock, provider, resolver, new MutableIdentityProvider("owner-b", "node-1"),
            leaseManager: leases, rootPath: sharedRoot);

        var first = ownerA.Service.RunLifecycleAsync(NewLifecycle(folderId));
        await loop.WaitForEntryAsync(count: 1);
        var firstRunLogDirectory = SingleRunLogDirectory(sharedRoot);
        var firstEvents = Path.Combine(firstRunLogDirectory, "events.jsonl");
        var eventsBefore = await File.ReadAllTextAsync(firstEvents);

        await AssertEx.ThrowsAsync<AgentHomeBusyException>(() => ownerB.Service.RunLifecycleAsync(NewLifecycle(folderId)));

        AssertEx.True(Directory.Exists(firstRunLogDirectory),
            $"owner A's run is still live, so owner B's refused run may not delete '{firstRunLogDirectory}' from under its logger");

        loop.Release();
        var firstResult = await first;

        AssertEx.True(firstResult.Completed, "owner A's run must finish normally after owner B was turned away");
        var eventsAfter = await File.ReadAllTextAsync(firstEvents);
        AssertEx.True(eventsAfter.Length > eventsBefore.Length && eventsAfter.Contains("run_completed", StringComparison.Ordinal),
            "owner A's log must keep appending into its own run directory after owner B's attempt");
    }

    /// <summary>
    ///     A model naming the <c>attachments</c> alias, which no stored folder carries, gets the staged
    ///     conversation folder copied exactly once instead of a "no selected folder is registered" rejection.
    /// </summary>
    [Test]
    public async Task RunLifecycleAsync_WhenTheAttachmentsAliasIsNamed_CopiesTheStagedFolderOnce()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var conversationId = Guid.NewGuid();
        var store = new FakeConversationUploadedFileStore();
        store.Add(conversationId, "report.pdf", "# Quarterly report");
        using var harness = CreateHarness(clock, new FakeSandboxRuntimeProvider(clock), new FakeSelectedFolderResolver(), uploadedFileStore: store);

        var run = await harness.Service.RunLifecycleAsync(new AgentHomeRunLifecycleRequest
        {
            SelectedFolderIds = ["attachments"],
            ConversationId = conversationId,
            Goal = "g",
            AllowedActions = ["read_workspace"]
        });

        AssertEx.Equal(expected: 1, run.FolderSnapshots.Count, "only the staged attachments folder, never a second resolved copy");
        var copied = run.FolderSnapshots[0];
        AssertEx.Equal("attachments", copied.Alias);
        AssertEx.Equal(SelectedFolderCopyStatus.Copied, copied.Status);
    }

    [Test]
    public async Task RunLifecycleAsync_WhenTheAttachmentsAliasIsNamedWithoutAttachments_RejectsNamingTheAlias()
    {
        var clock = new ManualTimeProvider(FixedNow);
        using var harness = CreateHarness(clock, new FakeSandboxRuntimeProvider(clock), new FakeSelectedFolderResolver());

        var exception = await AssertEx.ThrowsAsync<AgentHomeRequestRejectedException>(() => harness.Service.RunLifecycleAsync(new AgentHomeRunLifecycleRequest
        {
            SelectedFolderIds = ["attachments"],
            ConversationId = Guid.NewGuid(),
            Goal = "g",
            AllowedActions = ["read_workspace"]
        }));

        AssertEx.Contains(exception.Message, "'attachments'");
    }

    /// <summary>The same case through the tool gateway the model calls, with the conversation taken from the ambient run context.</summary>
    [Test]
    public async Task ToolGateway_WhenTheModelNamesTheAttachmentsAlias_RunsInsteadOfRejecting()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var conversationId = Guid.NewGuid();
        var store = new FakeConversationUploadedFileStore();
        store.Add(conversationId, "report.pdf", "# Quarterly report");
        using var harness = CreateHarness(clock, new FakeSandboxRuntimeProvider(clock), new FakeSelectedFolderResolver(), uploadedFileStore: store);
        var gateway = new AgentHomeToolGateway(harness.Service, StubNodeRuntimeSettings.Create().WithAgentHomeCommandTimeoutSeconds(300).Build());

        string result;
        using (AgentRunConversationContext.BeginScope(conversationId))
        {
            result = await gateway.ExecuteAsync(new AgentHomeRunToolRequest
            {
                Goal = "summarize the report",
                SelectedFolderIds = ["attachments"],
                AllowedActions = ["read_workspace"]
            });
        }

        AssertEx.False(result.Contains("rejected", StringComparison.OrdinalIgnoreCase), $"the gateway must run, not reject: {result}");
        AssertEx.Contains(result, "attachments copied 1 file(s)");
    }

    [Test]
    public async Task RunLifecycleAsync_WhenOwnerNodeIsPoisoned_RefusesBeforeProviderUse()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();
        var leases = new AgentHomeExecutionLeaseManager();
        leases.MarkPoisoned(new AgentHomeExecutionLeaseKey("owner-a", "node-1"));
        using var harness = CreateHarness(clock, provider, resolver, leaseManager: leases);

        await AssertEx.ThrowsAsync<AgentHomeRequestRejectedException>(() =>
            harness.Service.RunLifecycleAsync(NewLifecycle(Guid.NewGuid())));
        AssertEx.False(await HasLiveSandboxAsync(provider));
    }

    [Test]
    public async Task RunLifecycleAsync_WhenManifestInitializationFails_ClearsPriorSelection()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var stale = await SeedStaleSelectionAsync(provider);
        using var harness = CreateHarness(clock,
            provider,
            new FakeSelectedFolderResolver(),
            manifestOverride: new ThrowingManifestService());

        await AssertEx.ThrowsAsync<InvalidOperationException>(() =>
            harness.Service.RunLifecycleAsync(NewLifecycle(Guid.NewGuid())));

        AssertEx.Empty(provider.SnapshotSandboxPaths(stale));
    }

    [Test]
    public async Task RunLifecycleAsync_WhenCreateOrAttachFails_ClearsPriorSelection()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var inner = new FakeSandboxRuntimeProvider(clock);
        var stale = await SeedStaleSelectionAsync(inner);
        var provider = new CancelRecordingProvider(inner)
        {
            FailCreateOrAttach = true
        };
        using var harness = CreateHarness(clock, provider, new FakeSelectedFolderResolver());

        await AssertEx.ThrowsAsync<InvalidOperationException>(() =>
            harness.Service.RunLifecycleAsync(NewLifecycle(Guid.NewGuid())));

        AssertEx.Empty(inner.SnapshotSandboxPaths(stale));
    }

    [Test]
    public async Task RunAsync_WhenTheGoalLoopHitsItsTimeBudget_ReturnsTimedOutResultWithoutThrowing()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();
        var folderId = Guid.NewGuid();
        resolver.Add(folderId, "selected-project", CreateSourceFolder());

        // The whole-run wall clock is the executor's, and it comes back as an OUTCOME rather than an exception so the
        // conversation continues and the partial work still exports. The service must translate that faithfully.
        var budgetCapped = new StubAgentHomeGoalExecutor((_, _) => Task.FromResult(new AgentHomeGoalOutcome
        {
            Status = AgentHomeGoalStatus.TimeBudgetExceeded,
            ToolCallCount = 3
        }));
        using var harness = CreateHarness(clock, provider, resolver, goalExecutor: budgetCapped);

        var run = await harness.Service.RunLifecycleAsync(NewLifecycle(folderId));

        AssertEx.False(run.Completed, "a budget-capped run did not complete");
        AssertEx.True(run.TimedOut, "the whole-run time budget must surface as TimedOut, not an exception");
        AssertEx.Equal(expected: -1, run.ExitCode);
        AssertEx.Equal(AgentHomeGoalStatus.TimeBudgetExceeded, AssertEx.NotNull(run.GoalOutcome).Status);
    }

    [Test]
    public async Task RunAsync_WhenCancelled_PropagatesAndReleasesTheLease()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();
        var folderId = Guid.NewGuid();
        resolver.Add(folderId, "selected-project", CreateSourceFolder());

        var loop = GateableGoalExecutor.Create();
        using var harness = CreateHarness(clock, provider, resolver, goalExecutor: loop.Executor);

        using var cancellation = new CancellationTokenSource();
        var runTask = harness.Service.RunLifecycleAsync(NewLifecycle(folderId), cancellation.Token);
        await loop.WaitForEntryAsync(count: 1);

        await cancellation.CancelAsync();

        // A user cancel propagates OperationCanceledException — and, the part that matters for the next run, the
        // single-flight lease is released on the way out rather than stranded by the throw.
        await AssertEx.ThrowsAsync<OperationCanceledException>(() => runTask);

        loop.Release();
        var next = await harness.Service.RunLifecycleAsync(NewLifecycle(folderId));
        AssertEx.True(next.Completed, "a cancelled run must release the owner-node lease for the next one");
    }

    /// <summary>
    ///     The registry the operator delete and the retention sweep read to tell a finished run's directory from a
    ///     live one: registered before the directory exists, released after the last write into it.
    /// </summary>
    [Test]
    public async Task RunAsync_RegistersTheRunAsExecutingWhileItRunsAndClearsItWhenItFinishes()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();
        var folderId = Guid.NewGuid();
        resolver.Add(folderId, "selected-project", CreateSourceFolder());

        var executingRuns = new AgentHomeRunExecutionRegistry();
        var registeredInsideTheLoop = false;
        var executor = new StubAgentHomeGoalExecutor((request, _) =>
        {
            registeredInsideTheLoop = executingRuns.IsExecuting(request.RunId);
            return Task.FromResult(new AgentHomeGoalOutcome
            {
                Status = AgentHomeGoalStatus.Completed
            });
        });
        using var harness = CreateHarness(clock, provider, resolver, goalExecutor: executor, executingRuns: executingRuns);

        var run = await harness.Service.RunLifecycleAsync(NewLifecycle(folderId));

        AssertEx.True(registeredInsideTheLoop,
            "the run directory already exists by the time the goal loop runs, so the id must already be registered "
            + "or a delete arriving here would take a directory the run is still writing to.");
        AssertEx.False(executingRuns.IsExecuting(run.RunId),
            "a registration that outlives its run makes that run permanently undeletable.");
    }

    [Test]
    public async Task RunAsync_WhenTheGoalLoopThrows_StillClearsTheExecutingRegistration()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();
        var folderId = Guid.NewGuid();
        resolver.Add(folderId, "selected-project", CreateSourceFolder());

        var executingRuns = new AgentHomeRunExecutionRegistry();
        var executor = new StubAgentHomeGoalExecutor((_, _) =>
            Task.FromException<AgentHomeGoalOutcome>(new InvalidOperationException("the goal loop failed.")));
        using var harness = CreateHarness(clock, provider, resolver, goalExecutor: executor, executingRuns: executingRuns);

        await AssertEx.ThrowsAsync<InvalidOperationException>(() => harness.Service.RunLifecycleAsync(NewLifecycle(folderId)));

        AssertEx.False(executingRuns.IsExecuting(executor.Requests.Single().RunId),
            "a run that failed is over; leaving it registered would strand its directory forever.");
    }

    [Test]
    public async Task RunAsync_WhenCancelled_StillClearsTheExecutingRegistration()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();
        var folderId = Guid.NewGuid();
        resolver.Add(folderId, "selected-project", CreateSourceFolder());

        var executingRuns = new AgentHomeRunExecutionRegistry();
        var loop = GateableGoalExecutor.Create();
        using var harness = CreateHarness(clock, provider, resolver, goalExecutor: loop.Executor, executingRuns: executingRuns);

        using var cancellation = new CancellationTokenSource();
        var runTask = harness.Service.RunLifecycleAsync(NewLifecycle(folderId), cancellation.Token);
        await loop.WaitForEntryAsync(count: 1);

        var runId = loop.Executor.Requests.Single().RunId;
        AssertEx.True(executingRuns.IsExecuting(runId), "the run is in flight, or the assertion below is vacuous.");

        await cancellation.CancelAsync();
        await AssertEx.ThrowsAsync<OperationCanceledException>(() => runTask);

        AssertEx.False(executingRuns.IsExecuting(runId),
            "a cancelled run releases the registration on the way out, exactly as it releases the lease.");
        loop.Release();
    }

    [Test]
    public async Task RunAsync_HandsTheGoalLoopTheGoalActionsAndTheCopiedWorkspaceAliases()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();
        var folderId = Guid.NewGuid();
        resolver.Add(folderId, "selected-project", CreateSourceFolder());

        var recorder = new StubAgentHomeGoalExecutor();
        using var harness = CreateHarness(clock, provider, resolver, goalExecutor: recorder);

        var run = await harness.Service.RunLifecycleAsync(NewLifecycle(folderId));

        var handed = recorder.Requests.Single();
        AssertEx.Equal("g", handed.Goal);
        AssertEx.Equal(run.RunId, handed.RunId);
        AssertEx.Contains(handed.AllowedActions, "run_commands");

        // Aliases only — the loop names the folders the model may work in and never a host path.
        AssertEx.Equal("selected-project", string.Join(",", handed.WorkspaceAliases));
    }

    [Test]
    public async Task RunAsync_WhenNoWorkspaceCopied_HandsTheGoalLoopNoAliases()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();

        var recorder = new StubAgentHomeGoalExecutor();
        using var harness = CreateHarness(clock, provider, resolver, goalExecutor: recorder);

        var prepared = await harness.Service.PrepareAsync(new AgentHomePrepareRequest
        {
            SelectedFolderIds = []
        });
        var run = await harness.Service.RunAsync(new AgentHomeRunRequest
        {
            Prepared = prepared,
            Goal = "g",
            AllowedActions = ["run_commands"]
        });

        AssertEx.True(run.Completed, "a run with nothing copied still completes");
        AssertEx.Empty(recorder.Requests.Single().WorkspaceAliases);
    }

    [Test]
    public async Task RunAsync_WhenExportPatchNotAllowed_SkipsPatchEvenWithBaseline()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();
        var folderId = Guid.NewGuid();
        resolver.Add(folderId, "selected-project", CreateSourceFolder());

        // Script the diff commands so a patch WOULD export if the gate let it; AllowedActions omits export_patch, so it
        // must be skipped despite a real baseline.
        provider.RegisterCommand(GitDiffCommandKeys.NameStatus("selected-project"), exitCode: 0, "M\0selected-project/README.md\0");
        provider.RegisterCommand(GitDiffCommandKeys.PatchDiff("selected-project"), exitCode: 0, "diff --git a/selected-project/README.md b/selected-project/README.md\n");

        using var harness = CreateHarness(clock, provider, resolver);

        var prepared = await harness.Service.PrepareAsync(new AgentHomePrepareRequest
        {
            SelectedFolderIds = [folderId.ToString()]
        });
        var run = await harness.Service.RunAsync(new AgentHomeRunRequest
        {
            Prepared = prepared,
            Goal = "g",
            AllowedActions = ["read_workspace"]
        });

        AssertEx.Equal(expected: 0, run.Patch.ChangedFileCount);
        AssertEx.True(run.Patch.PatchRelativePath is null, "export_patch was not granted, so no patch path is produced");
    }

    [Test]
    public async Task RunAsync_WhenOwnerSubjectInToken_FlowsIntoAttachKey()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();
        var folderId = Guid.NewGuid();
        resolver.Add(folderId, "selected-project", CreateSourceFolder());

        var identity = new MutableIdentityProvider("user-subject-42", "node-1");
        using var harness = CreateHarness(clock, provider, resolver, identity);

        var prepared = await harness.Service.PrepareAsync(new AgentHomePrepareRequest
        {
            SelectedFolderIds = [folderId.ToString()]
        });

        AssertEx.Equal("user-subject-42", prepared.Handle.AttachKey.OwnerUserId);
        AssertEx.Equal("node-1", prepared.Handle.AttachKey.NodeId);
    }

    [Test]
    public async Task PrepareAsync_WhenConversationHasAttachments_AppendsAttachmentsFolderAndStagesMarkdown()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();
        var folderId = Guid.NewGuid();
        resolver.Add(folderId, "selected-project", CreateSourceFolder());

        var conversationId = Guid.NewGuid();
        var store = new FakeConversationUploadedFileStore();
        store.Add(conversationId, "report.pdf", "# Quarterly report\n\nRevenue grew 12%.");

        using var harness = CreateHarness(clock, provider, resolver, uploadedFileStore: store);

        var prepared = await harness.Service.PrepareAsync(new AgentHomePrepareRequest
        {
            SelectedFolderIds = [folderId.ToString()],
            ConversationId = conversationId
        });

        // The synthetic "attachments" folder is appended alongside the user folder, so both are resolved and copied.
        AssertEx.Contains(prepared.ResolvedFolders, folder => folder.Alias == "attachments");
        var attachments = prepared.FolderSnapshots.Single(snapshot => snapshot.Alias == "attachments");
        AssertEx.Equal(SelectedFolderCopyStatus.Copied, attachments.Status);
        AssertEx.Equal(expected: 1, attachments.CopiedFileCount);
        AssertEx.Equal("workspace/selected/attachments", attachments.WorkspacePath);

        // The decrypted Markdown was copied into the sandbox so the agent's read tools discover it.
        var copied = provider.SnapshotSandboxPaths(prepared.Handle);
        AssertEx.Contains(copied, path => path.EndsWith("/attachments/report.md", StringComparison.Ordinal));

        // The staging snapshot holds DECRYPTED plaintext; it must be disposed once the copy completes so it never lingers.
        AssertEx.Equal(expected: 1, store.CreatedSnapshotPaths.Count);
        AssertEx.False(Directory.Exists(store.CreatedSnapshotPaths[0]),
            "the decrypted staging temp dir must be removed after the workspace copy completes");
    }

    [Test]
    public async Task PrepareAsync_WhenNoConversationId_DoesNotAppendAttachmentsFolder()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();
        var folderId = Guid.NewGuid();
        resolver.Add(folderId, "selected-project", CreateSourceFolder());

        var conversationId = Guid.NewGuid();
        var store = new FakeConversationUploadedFileStore();
        store.Add(conversationId, "report.pdf", "# Quarterly report");

        using var harness = CreateHarness(clock, provider, resolver, uploadedFileStore: store);

        // No ConversationId seeded, so even a conversation WITH files contributes nothing — no snapshot is even created.
        var prepared = await harness.Service.PrepareAsync(new AgentHomePrepareRequest
        {
            SelectedFolderIds = [folderId.ToString()]
        });

        AssertEx.True(prepared.ResolvedFolders.All(folder => folder.Alias != "attachments"),
            "with no conversation context no attachments folder is appended");
        AssertEx.True(prepared.FolderSnapshots.All(snapshot => snapshot.Alias != "attachments"),
            "with no conversation context no attachments folder is copied");
        AssertEx.Equal(expected: 0, store.CreatedSnapshotPaths.Count);
    }

    [Test]
    public async Task PrepareAsync_WhenConversationHasNoFiles_DoesNotAppendAttachmentsFolder()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();
        var folderId = Guid.NewGuid();
        resolver.Add(folderId, "selected-project", CreateSourceFolder());

        // A conversation id is set but the store has no files for it, so the staging step is a no-op.
        var store = new FakeConversationUploadedFileStore();

        using var harness = CreateHarness(clock, provider, resolver, uploadedFileStore: store);

        var prepared = await harness.Service.PrepareAsync(new AgentHomePrepareRequest
        {
            SelectedFolderIds = [folderId.ToString()],
            ConversationId = Guid.NewGuid()
        });

        AssertEx.True(prepared.ResolvedFolders.All(folder => folder.Alias != "attachments"),
            "a conversation with no files appends no attachments folder");
        AssertEx.True(prepared.FolderSnapshots.All(snapshot => snapshot.Alias != "attachments"),
            "a conversation with no files copies no attachments folder");
        AssertEx.Equal(expected: 0, store.CreatedSnapshotPaths.Count);
    }

    [Test]
    public async Task PrepareConversationAttachmentsAsync_WhenAgentModeDisabled_StagesNothing()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();

        var conversationId = Guid.NewGuid();
        var store = new FakeConversationUploadedFileStore();
        store.Add(conversationId, "report.pdf", "# Report\n\nBearing housing B-12.");

        // The switch off, with the options left on: the node setting alone decides, so no sandbox is created and no
        // decrypted snapshot is staged.
        using var harness = CreateHarness(clock, provider, resolver, uploadedFileStore: store, enabled: false, optionsEnabled: true);

        await using var staged = await harness.Service.PrepareConversationAttachmentsAsync(conversationId);

        AssertEx.Empty(staged.StagedPaths);
        AssertEx.Equal(expected: 0, store.CreatedSnapshotPaths.Count);
        AssertEx.False(await HasLiveSandboxAsync(provider), "Agent Mode disabled must not create a sandbox.");
    }

    [Test]
    public async Task PrepareConversationAttachmentsAsync_WhenConversationHasNoFiles_ReplacesPriorSelectionWithEmpty()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();
        var store = new FakeConversationUploadedFileStore();
        var leases = new AgentHomeExecutionLeaseManager();

        using var harness = CreateHarness(clock, provider, resolver, uploadedFileStore: store, enabled: true, leaseManager: leases);

        // A pre-existing project selection must be removed even when the new attachment set is empty.
        var existing = await provider.CreateOrAttachAsync(new SandboxCreateRequest
        {
            AttachKey = AnyKey(),
            RuntimeProfile = "dotnet-agent-home",
            NetworkPolicy = SandboxNetworkPolicy.None
        });
        provider.WriteHostFile("stale", "old project");
        await provider.CopyIntoAsync(existing, new SandboxCopyRequest
        {
            SourcePath = "stale",
            DestinationPath = AgentHomeGit.WorkspaceSelectedRoot + "/old/stale.txt"
        });

        var staged = await harness.Service.PrepareConversationAttachmentsAsync(Guid.NewGuid());

        AssertEx.Empty(staged.StagedPaths);
        var after = await provider.ConnectAsync(AnyKey());
        AssertEx.Equal(existing.SandboxId, after.SandboxId);
        AssertEx.Empty(provider.SnapshotSandboxPaths(after));
        AssertEx.Equal(expected: 0, store.CreatedSnapshotPaths.Count);

        Task<bool> contender;
        using (ExecutionContext.SuppressFlow())
        {
            contender = Task.Run(() => leases.TryAcquire(new AgentHomeExecutionLeaseKey("owner-a", "node-1"), out _));
        }

        AssertEx.False(await contender);
        await staged.DisposeAsync();
    }

    [Test]
    public async Task PrepareConversationAttachmentsAsync_WhenOnlyTheOptionsSayDisabled_StillStages_BecauseTheNodeSettingIsTheAuthority()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var conversationId = Guid.NewGuid();
        var store = new FakeConversationUploadedFileStore();
        store.Add(conversationId, "spec.pdf", "# Spec\n\nPeak battery endurance 38 minutes.");

        using var harness = CreateHarness(clock, provider, new FakeSelectedFolderResolver(), uploadedFileStore: store, enabled: true, optionsEnabled: false);

        await using var staged = await harness.Service.PrepareConversationAttachmentsAsync(conversationId);

        AssertEx.Contains(staged.StagedPaths, path => string.Equals(path, "attachments/spec.md", StringComparison.Ordinal));
    }

    [Test]
    public async Task RegeneratedTurn_KeepsTheSelectedFilesThroughANestedToolRun()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var id = Guid.NewGuid();
        var store = new FakeConversationUploadedFileStore();
        store.Add(id, "chosen.md", "visible");
        store.Add(id, "hidden.md", "hidden");
        var chosen = (await store.ListAsync(id, CancellationToken.None))[0].FileId;
        using var harness = CreateHarness(clock, new FakeSandboxRuntimeProvider(clock), new FakeSelectedFolderResolver(), uploadedFileStore: store, enabled: true);
        var gateway = new AgentHomeToolGateway(harness.Service, StubNodeRuntimeSettings.Create().Build());

        using (AgentRunConversationContext.BeginAttachmentScope(id, [chosen]))
        {
            await using var staged = await harness.Service.PrepareConversationAttachmentsAsync(id);
            AssertEx.Equal("attachments/chosen.md", staged.StagedPaths.Single());
            using var lease = staged.EnterInvocationScope();
            using var invocation = AgentRunConversationContext.BeginScope(id);
            var result = await gateway.ExecuteAsync(new AgentHomeRunToolRequest
            {
                Goal = "read the selected file",
                SelectedFolderIds = ["attachments"],
                AllowedActions = ["read_workspace"]
            });
            AssertEx.Contains(result, "attachments copied 1 file(s)");
        }

        using (AgentRunConversationContext.BeginAttachmentScope(id, null))
        {
            await using var empty = await harness.Service.PrepareConversationAttachmentsAsync(id);
            AssertEx.Empty(empty.StagedPaths);
        }

        AssertEx.Null(AgentRunConversationContext.Current);
        await using var all = await harness.Service.PrepareConversationAttachmentsAsync(id);
        AssertEx.Equal(2, all.StagedPaths.Count);
    }

    [Test]
    public async Task PrepareConversationAttachmentsAsync_WhenConversationHasFiles_StagesAttachmentsIntoSandbox()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();

        var conversationId = Guid.NewGuid();
        var store = new FakeConversationUploadedFileStore();
        store.Add(conversationId, "spec.pdf", "# Spec\n\nPeak battery endurance 38 minutes.");

        using var harness = CreateHarness(clock, provider, resolver, uploadedFileStore: store, enabled: true);

        await using var staged = await harness.Service.PrepareConversationAttachmentsAsync(conversationId);

        // The returned workspace-relative path points the model straight at the staged file.
        AssertEx.Contains(staged.StagedPaths, path => string.Equals(path, "attachments/spec.md", StringComparison.Ordinal));

        var handle = await provider.ConnectAsync(AnyKey());
        var copied = provider.SnapshotSandboxPaths(handle);
        AssertEx.Contains(copied, path => path.EndsWith("/attachments/spec.md", StringComparison.Ordinal));
    }

    /// <summary>
    ///     A node without Git still stages chat attachments: nothing diffs the chat re-stage, so it takes no baseline.
    /// </summary>
    [Test]
    public async Task PrepareConversationAttachmentsAsync_WhenGitCannotStart_StagesWithoutRunningGit()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        provider.RegisterLaunchFailure(GitInitCommandKey());
        var resolver = new FakeSelectedFolderResolver();

        var conversationId = Guid.NewGuid();
        var store = new FakeConversationUploadedFileStore();
        store.Add(conversationId, "spec.pdf", "# Spec\n\nPeak battery endurance 38 minutes.");

        using var harness = CreateHarness(clock, provider, resolver, uploadedFileStore: store, enabled: true);

        await using var staged = await harness.Service.PrepareConversationAttachmentsAsync(conversationId);

        AssertEx.Contains(staged.StagedPaths, path => string.Equals(path, "attachments/spec.md", StringComparison.Ordinal));
        AssertEx.Empty(provider.ExecutedCommands.Where(command => command.Executable == AgentHomeGit.Executable));
    }

    /// <summary>A run still needs the baseline, so a Git that cannot start fails it with a message naming Git.</summary>
    [Test]
    public async Task PrepareAsync_WhenGitCannotStart_RejectsNamingGit()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        provider.RegisterLaunchFailure(GitInitCommandKey());
        var resolver = new FakeSelectedFolderResolver();
        var folderId = Guid.NewGuid();
        resolver.Add(folderId, "selected-project", CreateSourceFolder());

        using var harness = CreateHarness(clock, provider, resolver);

        var exception = await AssertEx.ThrowsAsync<AgentHomeRequestRejectedException>(() => harness.Service.PrepareAsync(new AgentHomePrepareRequest
        {
            SelectedFolderIds = [folderId.ToString()]
        }));

        AssertEx.Contains(exception.Message, "need Git installed");
    }

    private static string GitInitCommandKey()
    {
        return AgentHomeGit.Executable + " " + string.Join(" ", AgentHomeGit.WorkspaceArguments("init"));
    }

    [Test]
    public async Task PrepareConversationAttachmentsAsync_WhenRestagedForAnotherConversation_LeavesNoResidue()
    {
        var clock = new ManualTimeProvider(FixedNow);
        var provider = new FakeSandboxRuntimeProvider(clock);
        var resolver = new FakeSelectedFolderResolver();

        var conversationA = Guid.NewGuid();
        var conversationB = Guid.NewGuid();
        var store = new FakeConversationUploadedFileStore();
        store.Add(conversationA, "alpha.pdf", "# Alpha");
        store.Add(conversationB, "bravo.pdf", "# Bravo");

        using var harness = CreateHarness(clock, provider, resolver, uploadedFileStore: store, enabled: true);

        await using (var stagedA = await harness.Service.PrepareConversationAttachmentsAsync(conversationA))
        {
            AssertEx.Contains(stagedA.StagedPaths, path => string.Equals(path, "attachments/alpha.md", StringComparison.Ordinal));
        }

        await using var stagedB = await harness.Service.PrepareConversationAttachmentsAsync(conversationB);

        // The second re-stage reports only conversation B's file.
        AssertEx.Contains(stagedB.StagedPaths, path => string.Equals(path, "attachments/bravo.md", StringComparison.Ordinal));
        AssertEx.True(stagedB.StagedPaths.All(path => !string.Equals(path, "attachments/alpha.md", StringComparison.Ordinal)),
            "the re-stage for conversation B must not report conversation A's file.");

        // The per-node sandbox is shared across conversations, so the second re-stage must leave only conversation B's
        // attachments — never conversation A's (no cross-conversation residue).
        var handle = await provider.ConnectAsync(AnyKey());
        var copied = provider.SnapshotSandboxPaths(handle);
        AssertEx.Contains(copied, path => path.EndsWith("/attachments/bravo.md", StringComparison.Ordinal));
        AssertEx.True(copied.All(path => !path.EndsWith("/attachments/alpha.md", StringComparison.Ordinal)),
            "conversation A's attachment must not survive the re-stage for conversation B.");
    }

    private static async Task<bool> HasLiveSandboxAsync(FakeSandboxRuntimeProvider provider)
    {
        try
        {
            _ = await provider.ConnectAsync(AnyKey());
            return true;
        }
        catch (SandboxHandleInvalidException)
        {
            return false;
        }
    }

    /// <summary>
    ///     A goal executor that blocks inside the run until the test releases it, so a lifecycle test can hold the
    ///     owner-node lease for exactly as long as it needs without a sleep. Entry is signaled, not polled for.
    /// </summary>
    private sealed class GateableGoalExecutor
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _entered;

        private GateableGoalExecutor()
        {
            Executor = new StubAgentHomeGoalExecutor(async (request, cancellationToken) =>
            {
                ArgumentNullException.ThrowIfNull(request);
                _ = Interlocked.Increment(ref _entered);
                await _release.Task.WaitAsync(cancellationToken);
                return new AgentHomeGoalOutcome
                {
                    Status = AgentHomeGoalStatus.Completed
                };
            });
        }

        public StubAgentHomeGoalExecutor Executor { get; }

        public static GateableGoalExecutor Create()
        {
            return new GateableGoalExecutor();
        }

        public async Task WaitForEntryAsync(int count)
        {
            await AssertEx.EventuallyAsync(() => Volatile.Read(ref _entered) >= count,
                TimeSpan.FromSeconds(10),
                $"expected {count} goal loop(s) to be in flight");
        }

        /// <summary>Lets every blocked (and every later) run through, so the test can finish on a real completion.</summary>
        public void Release()
        {
            _ = _release.TrySetResult();
        }
    }

    private static AgentHomeRunLifecycleRequest NewLifecycle(Guid folderId)
    {
        return new AgentHomeRunLifecycleRequest
        {
            SelectedFolderIds = [folderId.ToString()],
            Goal = "g",
            AllowedActions = ["run_commands"]
        };
    }

    private static async Task SwallowAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
            // Expected when a blocking run is drained by cancelling its token; this is cleanup, not the assertion.
        }
    }

    private static SandboxAttachKey AnyKey()
    {
        return new SandboxAttachKey
        {
            OwnerUserId = "owner-a",
            NodeId = "node-1",
            ProviderName = "fake",
            RuntimeProfile = "dotnet-agent-home",
            ManifestVersion = AgentHomeManifest.CurrentVersion
        };
    }

    private string CreateSourceFolder()
    {
        var directory = Path.Combine(Path.GetTempPath(), "agenthome-src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "README.md"), "# project");
        _tempRoots.Add(directory);
        return directory;
    }

    private ServiceHarness CreateHarness(TimeProvider clock,
        IAgentSandboxRuntimeProvider provider,
        ISelectedFolderResolver resolver,
        IAgentHomeIdentityProvider? identity = null,
        int commandTimeoutSeconds = 300,
        IConversationUploadedFileStore? uploadedFileStore = null,
        bool enabled = false,
        IAgentHomeExecutionLeaseManager? leaseManager = null,
        IAgentHomeManifestService? manifestOverride = null,
        SandboxOptions? sandboxOptions = null,
        ComputeOptions? ceilingDefaults = null,
        LocalContainerOptions? nodeOptions = null,
        IAgentHomeGoalExecutor? goalExecutor = null,
        AgentHomeRunExecutionRegistry? executingRuns = null,
        bool? optionsEnabled = null,
        string? rootPath = null,
        SandboxSecurityProfile profile = SandboxSecurityProfile.Low)
    {
        var root = rootPath ?? Path.Combine(Path.GetTempPath(), "agenthome-svc-" + Guid.NewGuid().ToString("N"));
        _tempRoots.Add(root);

        var options = Options.Create(new AgentHomeOptions
        {
            RootPath = root,
            CommandTimeoutSeconds = commandTimeoutSeconds,
            Enabled = optionsEnabled ?? enabled
        });
        var runtimeSettings = StubNodeRuntimeSettings.Create()
                                                     .WithAgentHomeEnabled(enabled)
                                                     .WithAgentHomeCommandTimeoutSeconds(commandTimeoutSeconds)
                                                     .WithSandboxSecurityProfile(profile)
                                                     .Build();
        var leases = leaseManager ?? new AgentHomeExecutionLeaseManager();
        var manifestService = new AgentHomeManifestService(new FakeNodeDataDirectory(root), options, provider, leases, clock, NullLogger<AgentHomeManifestService>.Instance);

        var serviceProvider = new ServiceCollection()
                              .AddScoped(_ => resolver)
                              // The service resolves a fresh per-run logger from a scope. Register the real logger so the run
                              // writes JSONL into the temp run dir (best-effort; never fails the run).
                              .AddTransient<IAgentHomeRunLogger>(_ => new AgentHomeRunLogger(clock))
                              .BuildServiceProvider();

        var isolation = new AgentHomeWorkspaceIsolation(provider, leases, NullLogger<AgentHomeWorkspaceIsolation>.Instance);
        var workspaceService = new AgentHomeWorkspaceService(provider,
            isolation,
            new SensitiveFileExclusionService(),
            runtimeSettings,
            clock,
            NullLogger<AgentHomeWorkspaceService>.Instance);

        var patchService = new AgentHomePatchService(provider,
            runtimeSettings,
            clock,
            NullLogger<AgentHomePatchService>.Instance);

        var service = new AgentHomeService(manifestOverride ?? manifestService,
            provider,
            identity ?? new MutableIdentityProvider("owner-a", "node-1"),
            leases,
            executingRuns ?? new AgentHomeRunExecutionRegistry(),
            isolation,
            workspaceService,
            patchService,
            goalExecutor ?? new StubAgentHomeGoalExecutor(),
            serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            options,
            Options.Create(sandboxOptions ?? new SandboxOptions()),
            Options.Create(ceilingDefaults ?? new ComputeOptions()),
            Options.Create(nodeOptions ?? new LocalContainerOptions()),
            runtimeSettings,
            uploadedFileStore ?? new FakeConversationUploadedFileStore(),
            clock,
            NullLogger<AgentHomeService>.Instance);

        return new ServiceHarness(service, manifestService, serviceProvider, root);
    }

    /// <summary>
    ///     The <c>logs</c> directory of the one run a harness has minted so far, so a test can name the directory a
    ///     live run's logger is writing into.
    /// </summary>
    private static string SingleRunLogDirectory(string harnessRoot)
    {
        var runsRoot = Path.Combine(harnessRoot, AgentHomeRunPaths.AgentHomeDirectoryName, AgentHomeRunPaths.RunsDirectoryName);
        var runDirectories = Directory.GetDirectories(runsRoot);

        AssertEx.Equal(expected: 1, runDirectories.Length, $"expected exactly one run directory under '{runsRoot}'");
        return Path.Combine(runDirectories[0], "logs");
    }

    /// <summary>
    ///     The fake, with the two capability flags this file's posture tests need under the test's control. Wrapping
    ///     rather than reimplementing keeps every other behavior the production fake's.
    /// </summary>
    private sealed class CapabilityOverridingProvider : IAgentSandboxRuntimeProvider
    {
        private readonly FakeSandboxRuntimeProvider _inner;
        private readonly bool _canDenyEgress;
        private readonly bool _canLimitResources;
        private readonly bool _canIsolateFilesystem;

        public CapabilityOverridingProvider(FakeSandboxRuntimeProvider inner,
            bool canDenyEgress,
            bool canLimitResources = false,
            bool canIsolateFilesystem = false)
        {
            _inner = inner;
            _canDenyEgress = canDenyEgress;
            _canLimitResources = canLimitResources;
            _canIsolateFilesystem = canIsolateFilesystem;
        }

        public SandboxCreateRequest? LastCreate { get; private set; }

        public string ProviderName => _inner.ProviderName;

        // Advertising the boundary is enough for the profile tests: each refuses before a create, so the fake never has to honor it.
        public SandboxProviderCapabilities Capabilities =>
            (_inner.Capabilities
             | (_canDenyEgress ? SandboxProviderCapabilities.SupportsNetworkPolicy : SandboxProviderCapabilities.None)
             | (_canLimitResources ? SandboxProviderCapabilities.SupportsResourceLimits : SandboxProviderCapabilities.None)
             | (_canIsolateFilesystem ? SandboxProviderCapabilities.SupportsFilesystemIsolation : SandboxProviderCapabilities.None))
            & ~(_canDenyEgress ? SandboxProviderCapabilities.None : SandboxProviderCapabilities.SupportsNetworkPolicy)
            & ~(_canLimitResources ? SandboxProviderCapabilities.None : SandboxProviderCapabilities.SupportsResourceLimits);

        public Task<SandboxHandle> CreateOrAttachAsync(SandboxCreateRequest request, CancellationToken cancellationToken = default)
        {
            LastCreate = request;
            return _inner.CreateOrAttachAsync(request, cancellationToken);
        }

        public Task<SandboxHandle> ConnectAsync(SandboxAttachKey attachKey, CancellationToken cancellationToken = default) =>
            _inner.ConnectAsync(attachKey, cancellationToken);

        public Task<SandboxCommandResult> ExecuteAsync(SandboxHandle handle, SandboxCommandRequest request, CancellationToken cancellationToken = default) =>
            _inner.ExecuteAsync(handle, request, cancellationToken);

        public Task CopyIntoAsync(SandboxHandle handle, SandboxCopyRequest request, CancellationToken cancellationToken = default) =>
            _inner.CopyIntoAsync(handle, request, cancellationToken);

        public Task ResetDirectoryAsync(SandboxHandle handle, string sandboxPath, CancellationToken cancellationToken = default) =>
            _inner.ResetDirectoryAsync(handle, sandboxPath, cancellationToken);

        public Task<string> ReadFileAsync(SandboxHandle handle, string sandboxPath, CancellationToken cancellationToken = default) =>
            _inner.ReadFileAsync(handle, sandboxPath, cancellationToken);

        public Task CopyOutAsync(SandboxHandle handle, SandboxCopyRequest request, CancellationToken cancellationToken = default) =>
            _inner.CopyOutAsync(handle, request, cancellationToken);

        public Task CancelCommandAsync(SandboxHandle handle, string executionId, CancellationToken cancellationToken = default) =>
            _inner.CancelCommandAsync(handle, executionId, cancellationToken);

        public Task KillAsync(SandboxHandle handle, CancellationToken cancellationToken = default) =>
            _inner.KillAsync(handle, cancellationToken);
    }

    private sealed class CancelRecordingProvider : IAgentSandboxRuntimeProvider
    {
        private readonly FakeSandboxRuntimeProvider _inner;

        public CancelRecordingProvider(FakeSandboxRuntimeProvider inner)
        {
            _inner = inner;
        }

        public bool FailCreateOrAttach { get; init; }

        public string ProviderName => _inner.ProviderName;

        public SandboxProviderCapabilities Capabilities => _inner.Capabilities;

        public Task<SandboxHandle> CreateOrAttachAsync(SandboxCreateRequest request, CancellationToken cancellationToken = default)
        {
            if (FailCreateOrAttach)
            {
                throw new InvalidOperationException("injected create failure");
            }

            return _inner.CreateOrAttachAsync(request, cancellationToken);
        }

        public Task<SandboxHandle> ConnectAsync(SandboxAttachKey attachKey, CancellationToken cancellationToken = default)
        {
            return _inner.ConnectAsync(attachKey, cancellationToken);
        }

        public Task<SandboxCommandResult> ExecuteAsync(SandboxHandle handle, SandboxCommandRequest request, CancellationToken cancellationToken = default)
        {
            return _inner.ExecuteAsync(handle, request, cancellationToken);
        }

        public Task CopyIntoAsync(SandboxHandle handle, SandboxCopyRequest request, CancellationToken cancellationToken = default)
        {
            return _inner.CopyIntoAsync(handle, request, cancellationToken);
        }

        public Task ResetDirectoryAsync(SandboxHandle handle, string sandboxPath, CancellationToken cancellationToken = default)
        {
            return _inner.ResetDirectoryAsync(handle, sandboxPath, cancellationToken);
        }

        public Task<string> ReadFileAsync(SandboxHandle handle, string sandboxPath, CancellationToken cancellationToken = default)
        {
            return _inner.ReadFileAsync(handle, sandboxPath, cancellationToken);
        }

        public Task CopyOutAsync(SandboxHandle handle, SandboxCopyRequest request, CancellationToken cancellationToken = default)
        {
            return _inner.CopyOutAsync(handle, request, cancellationToken);
        }

        public Task CancelCommandAsync(SandboxHandle handle, string executionId, CancellationToken cancellationToken = default)
        {
            return _inner.CancelCommandAsync(handle, executionId, cancellationToken);
        }

        public Task KillAsync(SandboxHandle handle, CancellationToken cancellationToken = default)
        {
            return _inner.KillAsync(handle, cancellationToken);
        }
    }

    private sealed class ServiceHarness : IDisposable
    {
        private readonly AgentHomeManifestService _manifestService;
        private readonly ServiceProvider _serviceProvider;

        public ServiceHarness(AgentHomeService service, AgentHomeManifestService manifestService, ServiceProvider serviceProvider, string rootPath)
        {
            Service = service;
            _manifestService = manifestService;
            _serviceProvider = serviceProvider;
            RootPath = rootPath;
        }

        public AgentHomeService Service { get; }

        /// <summary>The temp directory this harness's <c>AgentHomeOptions.RootPath</c> points at.</summary>
        public string RootPath { get; }

        public void Dispose()
        {
            _manifestService.Dispose();
            _serviceProvider.Dispose();
        }
    }

    private sealed class MutableIdentityProvider : IAgentHomeIdentityProvider
    {
        public MutableIdentityProvider(string ownerUserId, string nodeId)
        {
            OwnerUserId = ownerUserId;
            NodeId = nodeId;
        }

        public string OwnerUserId { get; set; }

        public string NodeId { get; set; }

        public Task<AgentHomeOwnerIdentity> GetAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new AgentHomeOwnerIdentity
            {
                OwnerUserId = OwnerUserId,
                NodeId = NodeId
            });
        }
    }

    private sealed class FakeSelectedFolderResolver : ISelectedFolderResolver
    {
        private readonly Dictionary<Guid, ResolvedSelectedFolder> _folders = [];

        public Task<SelectedFolderReference> RegisterAsync(SelectedFolderRegistration registration, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<IReadOnlyList<SelectedFolderReference>> ListReferencesAsync(CancellationToken cancellationToken = default)
        {
            IReadOnlyList<SelectedFolderReference> references =
                _folders.Values.Select(folder => new SelectedFolderReference
                {
                    Id = folder.Id.ToString(),
                    Alias = folder.Alias
                }).ToList();
            return Task.FromResult(references);
        }

        public Task<ResolvedSelectedFolder> ResolveAsync(string id, CancellationToken cancellationToken = default)
        {
            if (Guid.TryParse(id, out var parsed) && _folders.TryGetValue(parsed, out var folder))
            {
                return Task.FromResult(folder);
            }

            throw new SelectedFolderValidationException($"Unknown selected folder id '{id}'.");
        }

        public void Add(Guid id, string alias, string hostPath)
        {
            _folders[id] = new ResolvedSelectedFolder
            {
                Id = id,
                Alias = alias,
                HostPath = hostPath,
                Mode = SelectedFolderMode.Copy
            };
        }
    }

    private sealed class ThrowingManifestService : IAgentHomeManifestService
    {
        public Task<AgentHomeLayout> InitializeAsync(SandboxAttachKey attachKey, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("injected manifest failure");
    }

    private static async Task<SandboxHandle> SeedStaleSelectionAsync(FakeSandboxRuntimeProvider provider)
    {
        var handle = await provider.CreateOrAttachAsync(new SandboxCreateRequest
        {
            AttachKey = AnyKey(),
            RuntimeProfile = "dotnet-agent-home"
        });
        provider.WriteHostFile("stale-selection", "old");
        await provider.CopyIntoAsync(handle, new SandboxCopyRequest
        {
            SourcePath = "stale-selection",
            DestinationPath = AgentHomeGit.WorkspaceSelectedRoot + "/old/stale.txt"
        });
        return handle;
    }
}

internal static class AgentHomeServicePhaseTestAccess
{
    private static readonly MethodInfo PrepareMethod = typeof(AgentHomeService)
        .GetMethod("PrepareUnderLeaseAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly MethodInfo RunMethod = typeof(AgentHomeService)
        .GetMethod("RunAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

    public static async Task<AgentHomePrepareResult> PrepareAsync(this AgentHomeService service,
        AgentHomePrepareRequest request,
        CancellationToken cancellationToken = default)
    {
        var identityField = typeof(AgentHomeService).GetField("_identityProvider", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var providerField = typeof(AgentHomeService).GetField("_provider", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var identityProvider = (IAgentHomeIdentityProvider)identityField.GetValue(service)!;
        var provider = (IAgentSandboxRuntimeProvider)providerField.GetValue(service)!;
        var identity = await identityProvider.GetAsync(cancellationToken);
        if (request.RuntimeProfile is not null
            && !string.Equals(request.RuntimeProfile, "dotnet-agent-home", StringComparison.Ordinal))
        {
            throw new AgentHomeRequestRejectedException("the requested runtime profile is not enabled for this worker.");
        }

        var profile = string.IsNullOrWhiteSpace(request.RuntimeProfile) ? "dotnet-agent-home" : request.RuntimeProfile;
        var attachKey = new SandboxAttachKey
        {
            OwnerUserId = identity.OwnerUserId,
            NodeId = identity.NodeId,
            ProviderName = provider.ProviderName,
            RuntimeProfile = profile,
            ManifestVersion = AgentHomeManifest.CurrentVersion
        };
        return await (Task<AgentHomePrepareResult>)PrepareMethod.Invoke(service, [request, attachKey, profile, cancellationToken])!;
    }

    public static Task<AgentHomeRunResult> RunAsync(this AgentHomeService service,
        AgentHomeRunRequest request,
        CancellationToken cancellationToken = default) =>
        (Task<AgentHomeRunResult>)RunMethod.Invoke(service, [request, cancellationToken])!;
}
