namespace XE_Local_AI_Engine.Tests.Providers.LlamaServer;

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using NSubstitute;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Implementation;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     <see cref="ILlamaCppBinaryManager.FindSelectedServerPathAsync" />: the executable a serve would select now, from the record
///     and the filesystem only, which the llama badge binds so a changed selection clears it. Every branch names the executable
///     <see cref="LlamaCppBinaryManager.EnsureBinaryAsync(GpuVariant, CancellationToken)" /> returns, spelled as it returns it.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class BinaryManagerSelectedServerPathTests
{
    private const string OlderTag = "b100";

    private const string GpuStub =
        "#!/bin/sh\ncase \"$1\" in\n  --version) echo 'version: test'; exit 0 ;;\n  --list-devices) echo 'Available devices:'; echo '  CUDA0: Test GPU (24000 MiB, 23000 MiB free)'; exit 0 ;;\n  *) exit 0 ;;\nesac\n";

    /// <summary>The prebuilt branches of the ensure's tag selection.</summary>
    public enum PrebuiltBranch
    {
        /// <summary>A recorded tag at the floor with a server on disk.</summary>
        RecordedTagFirst,

        /// <summary>The Offline profile refuses a download: the tag on disk, recorded tag first.</summary>
        OfflineTagOnDisk,

        /// <summary>A record below the floor while the release catalog is unreachable: the recorded tag.</summary>
        CatalogUnreachable,

        /// <summary>An operator-selected record below the floor, which no ensure rewrites, with the catalog reachable: the floor.</summary>
        OperatorRecordBelowTheFloor
    }

    [Test]
    public async Task ThePinnedPath_WinsOverAnAlternateLayout_OnceBothAreOnDisk()
    {
        using var cache = new TempDirectory("xe-llama-selected");
        var variantDir = Path.Combine(cache.Path, "llama.cpp", LlamaCppReleasePins.PinnedTag, "cpu");
        var alternate = Path.Combine(variantDir, $"llama-{LlamaCppReleasePins.PinnedTag}", "llama-server");
        Directory.CreateDirectory(Path.GetDirectoryName(alternate)!);
        await File.WriteAllTextAsync(alternate, "alternate-layout-server");
        using var http = new HttpClient();
        var manager = Manager(http, cache.Path, Installed(LlamaCppReleasePins.PinnedTag));

        AssertEx.Equal(alternate, await manager.FindSelectedServerPathAsync(GpuVariant.Cpu, CancellationToken.None), "only the alternate layout is on disk.");

        var preferred = await WriteServerAsync(cache.Path, LlamaCppReleasePins.PinnedTag);

        AssertEx.Equal(preferred, await manager.FindSelectedServerPathAsync(GpuVariant.Cpu, CancellationToken.None), "serving takes the pinned path first.");
        AssertEx.True(File.Exists(alternate), "the old executable is still on disk.");
    }

    [Test]
    public async Task AnInstalledTagBelowTheRuntimeFloor_HasNoSelection_BeforeAnEnsureAskedTheCatalog()
    {
        using var cache = new TempDirectory("xe-llama-selected");
        _ = await WriteServerAsync(cache.Path, OlderTag);

        using var http = new HttpClient();
        AssertEx.Null(await Manager(http, cache.Path, Installed(OlderTag)).FindSelectedServerPathAsync(GpuVariant.Cpu, CancellationToken.None),
            "an ensure asks the catalog whether to move to the floor's tag, which the filesystem alone cannot name.");
    }

    [Test]
    [Arguments(PrebuiltBranch.RecordedTagFirst)]
    [Arguments(PrebuiltBranch.OfflineTagOnDisk)]
    [Arguments(PrebuiltBranch.CatalogUnreachable)]
    [Arguments(PrebuiltBranch.OperatorRecordBelowTheFloor)]
    public async Task TheSelection_NamesTheExecutableAnEnsureServes(PrebuiltBranch branch)
    {
        using var cache = new TempDirectory("xe-llama-selected");
        var floorServer = await WriteServerAsync(cache.Path, LlamaCppReleasePins.PinnedTag);
        var olderServer = await WriteServerAsync(cache.Path, OlderTag);
        using var store = new InstalledRuntimeStore(cache.Path);
        await store.WriteAsync(branch switch
            {
                PrebuiltBranch.RecordedTagFirst => Installed(LlamaCppReleasePins.PinnedTag),
                PrebuiltBranch.OperatorRecordBelowTheFloor => Installed(OlderTag) with
                {
                    OperatorSelected = true
                },
                _ => Installed(OlderTag)
            },
            CancellationToken.None);
        using var handler = NoNetworkHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        var manager = new LlamaCppBinaryManager(http,
            cache.Path,
            LlamaCppReleasePins.PinnedTag,
            OSPlatform.Linux,
            Architecture.X64,
            TimeProvider.System,
            Catalog(reachable: branch != PrebuiltBranch.CatalogUnreachable),
            store,
            implicitAcquisitionPolicy: branch == PrebuiltBranch.OfflineTagOnDisk ? new RefusingPolicy() : null);

        var served = (await manager.EnsureBinaryAsync(GpuVariant.Cpu, CancellationToken.None)).ServerExecutablePath;

        AssertEx.Equal(branch is PrebuiltBranch.RecordedTagFirst or PrebuiltBranch.OperatorRecordBelowTheFloor ? floorServer : olderServer,
            served,
            "the branch serves the tag it is named for.");
        AssertEx.Equal(served, await manager.FindSelectedServerPathAsync(GpuVariant.Cpu, CancellationToken.None), "the badge binds the served executable.");
        AssertEx.Equal(served,
            (await manager.FindInstalledBinaryAsync(GpuVariant.Cpu, CancellationToken.None))?.ServerExecutablePath,
            "Verify's closing capture names it too.");
    }

    [Test]
    public async Task ARecordChangedAfterTheEnsure_HasNoSelection_UntilAnEnsureServesFromIt()
    {
        using var cache = new TempDirectory("xe-llama-selected");
        _ = await WriteServerAsync(cache.Path, OlderTag);
        var otherServer = await WriteServerAsync(cache.Path, "b200");
        using var store = new InstalledRuntimeStore(cache.Path);
        await store.WriteAsync(Installed(OlderTag), CancellationToken.None);
        using var handler = NoNetworkHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        var manager = new LlamaCppBinaryManager(http, cache.Path, LlamaCppReleasePins.PinnedTag, OSPlatform.Linux, Architecture.X64, TimeProvider.System,
            Catalog(reachable: false), store);
        _ = await manager.EnsureBinaryAsync(GpuVariant.Cpu, CancellationToken.None);

        await store.WriteAsync(Installed("b200"), CancellationToken.None);

        AssertEx.Null(await manager.FindSelectedServerPathAsync(GpuVariant.Cpu, CancellationToken.None), "the last ensure read another record.");
        AssertEx.Equal(otherServer, (await manager.EnsureBinaryAsync(GpuVariant.Cpu, CancellationToken.None)).ServerExecutablePath);
        AssertEx.Equal(otherServer, await manager.FindSelectedServerPathAsync(GpuVariant.Cpu, CancellationToken.None));
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    [UnsupportedOSPlatform("windows")]
    public async Task AnOverride_IsSelectedAsTheServeSpellsIt()
    {
        using var dir = new TempDirectory("xe-llama-selected", unixMode: TempDirectory.NotWorldWritable);
        var serverPath = WriteExecutableStub(dir.Path);
        var options = new LlamaServerRuntimeOverrideOptions
        {
            // Not in full-path form: the serve normalizes it.
            ServerPath = Path.Combine(dir.Path, ".", "llama-server"),
            Variant = GpuVariant.Cpu
        };
        using var handler = NoNetworkHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        var manager = new LlamaCppBinaryManager(http, dir.Path, LlamaCppReleasePins.PinnedTag, OSPlatform.Linux, Architecture.X64, TimeProvider.System,
            overrideOptions: options);

        var served = (await manager.EnsureBinaryAsync(GpuVariant.Cpu, CancellationToken.None)).ServerExecutablePath;

        AssertEx.Equal(serverPath, served);
        AssertEx.Equal(served, await manager.FindSelectedServerPathAsync(GpuVariant.Cpu, CancellationToken.None));
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    [UnsupportedOSPlatform("windows")]
    public async Task ARecordedSourceBuild_IsSelectedAsItsExecutable_NotItsDirectory()
    {
        using var dir = new TempDirectory("xe-llama-selected", unixMode: TempDirectory.NotWorldWritable);
        var binDir = Path.Combine(dir.Path, "llama.cpp", "source-cuda", LlamaCppReleasePins.PinnedTag, "build", "bin");
        Directory.CreateDirectory(binDir);
        var serverPath = WriteExecutableStub(binDir);
        using var store = new InstalledRuntimeStore(dir.Path);
        await store.WriteAsync(new InstalledRuntimeState(LlamaCppReleasePins.PinnedTag,
                "(source-build:cuda)",
                Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(serverPath))),
                GpuVariant.Cuda,
                DateTimeOffset.UtcNow,
                binDir),
            CancellationToken.None);
        using var handler = NoNetworkHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        var manager = new LlamaCppBinaryManager(http, dir.Path, LlamaCppReleasePins.PinnedTag, OSPlatform.Linux, Architecture.X64, TimeProvider.System,
            catalog: null, store);

        var served = (await manager.EnsureBinaryAsync(GpuVariant.Cuda, CancellationToken.None)).ServerExecutablePath;

        AssertEx.Equal(serverPath, served);
        AssertEx.Equal(served, await manager.FindSelectedServerPathAsync(GpuVariant.Cuda, CancellationToken.None));
    }

    private static InstalledRuntimeState Installed(string tag) =>
        new(tag, "asset.zip", new string('a', 64), GpuVariant.Cpu, DateTimeOffset.UnixEpoch);

    // The preferred-layout CPU server of the tag, as a serve returns its path.
    private static async Task<string> WriteServerAsync(string cacheRoot, string tag)
    {
        var pin = LlamaCppReleasePins.Resolve(OSPlatform.Linux, Architecture.X64, GpuVariant.Cpu)!;
        var server = Path.GetFullPath(Path.Combine(cacheRoot, "llama.cpp", tag, "cpu", pin.ServerRelativePath));
        Directory.CreateDirectory(Path.GetDirectoryName(server)!);
        await File.WriteAllTextAsync(server, $"server-{tag}");
        return server;
    }

    // Reachable, it answers the requested floor tag as the GitHub catalog does; unreachable, it reports offline.
    private static ILlamaCppReleaseCatalog Catalog(bool reachable)
    {
        var catalog = Substitute.For<ILlamaCppReleaseCatalog>();
        catalog.ResolveAssetAsync(Arg.Any<string>(), Arg.Any<OSPlatform>(), Arg.Any<Architecture>(), Arg.Any<GpuVariant>(), Arg.Any<CancellationToken>())
               .Returns(call => Task.FromResult(reachable ? LlamaCppReleaseResult.ForTag(call.ArgAt<string>(0)) : LlamaCppReleaseResult.Offline()));
        return catalog;
    }

    private static LlamaCppBinaryManager Manager(HttpClient http, string cacheRoot, InstalledRuntimeState installed)
    {
        var store = Substitute.For<IInstalledRuntimeStore>();
        store.ReadAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<InstalledRuntimeState?>(installed));
        store.ReadInventoryAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<InstalledRuntimeState?>(installed));
        // No catalog: the selection read makes no request.
        return new LlamaCppBinaryManager(http,
            cacheRoot,
            LlamaCppReleasePins.PinnedTag,
            OSPlatform.Linux,
            Architecture.X64,
            TimeProvider.System,
            catalog: null,
            store);
    }

    [UnsupportedOSPlatform("windows")]
    private static string WriteExecutableStub(string dir)
    {
        var path = Path.Combine(dir, "llama-server");
        File.WriteAllText(path, GpuStub);
        File.SetUnixFileMode(path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        return path;
    }

    private static ThrowingHttpMessageHandler NoNetworkHandler() =>
        new(new InvalidOperationException("No network call expected: every runtime here is on disk."));

    private sealed class RefusingPolicy : ILlamaCppImplicitAcquisitionPolicy
    {
        public Task<string?> GetRefusalAsync(CancellationToken ct) =>
            Task.FromResult<string?>("The Offline profile downloads nothing.");
    }
}
