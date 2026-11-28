namespace XE_Local_AI_Engine.Tests.Providers.Vllm;

using System.Runtime.Versioning;
using XE_Local_AI_Engine.Client.Testing.Fakes;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Providers.Vllm.Implementation;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

/// <summary>The node-private socket directory: created 0700, re-verified before each spawn, stale sockets removed only after that.</summary>
[Category(TestCategories.Unit)]
[RunOn(OS.Linux)]
[SupportedOSPlatform("linux")]
public sealed class VllmSocketDirectoryTests : IDisposable
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly TempDirectory _root = new("xv", root: "/tmp");

    public void Dispose() =>
        _root.Dispose();

    [Test]
    public void Prepare_CreatesAnOwnerOnlyDirectory_WithPrivateHomeAndTmp_AndNamesTheGenerationSocket()
    {
        var directory = Create();

        var socket = directory.Prepare(12);

        AssertEx.Equal(Path.Combine(directory.Root, "12.sock"), socket);
        AssertEx.Equal(OwnerOnly, File.GetUnixFileMode(directory.Root));
        AssertEx.True(Directory.Exists(directory.HomeDirectory) && Directory.Exists(directory.TempDirectory));
        AssertEx.True(Path.GetFileName(directory.Root).StartsWith("xe-vllm-", StringComparison.Ordinal));
    }

    [Test]
    public void Root_IsStablePerNode_AndDistinctAcrossNodes()
    {
        AssertEx.Equal(Create("node-a").Root, Create("node-a").Root);
        AssertEx.True(!string.Equals(Create("node-a").Root, Create("node-b").Root, StringComparison.Ordinal));
    }

    [Test]
    public void Prepare_RemovesStaleSockets_OnceTheDirectoryVerifies()
    {
        var directory = Create();
        _ = Directory.CreateDirectory(directory.Root, OwnerOnly);
        File.WriteAllText(Path.Combine(directory.Root, "3.sock"), "");
        File.WriteAllText(Path.Combine(directory.Root, "keep.txt"), "");

        _ = directory.Prepare(4);

        AssertEx.False(File.Exists(Path.Combine(directory.Root, "3.sock")));
        AssertEx.True(File.Exists(Path.Combine(directory.Root, "keep.txt")));
    }

    [Test]
    public void Prepare_RefusesASymlink_AndTouchesNothingBehindIt()
    {
        var directory = Create();
        var target = Directory.CreateDirectory(_root.FilePath("elsewhere"), OwnerOnly).FullName;
        File.WriteAllText(Path.Combine(target, "3.sock"), "");
        _ = Directory.CreateSymbolicLink(directory.Root, target);

        AssertRefused(directory);
        AssertEx.True(File.Exists(Path.Combine(target, "3.sock")), "nothing is removed before the directory verifies");
    }

    [Test]
    public void Prepare_RefusesAnotherOwner()
    {
        var directory = new VllmSocketDirectory(_root.Path, _root.FilePath("node"), VllmServerTestValues.EffectiveUid() + 1);
        _ = Directory.CreateDirectory(directory.Root, OwnerOnly);
        File.WriteAllText(Path.Combine(directory.Root, "3.sock"), "");

        AssertRefused(directory);
        AssertEx.True(File.Exists(Path.Combine(directory.Root, "3.sock")));
    }

    [Test]
    public void Prepare_RefusesAWiderMode()
    {
        var directory = Create();
        _ = Directory.CreateDirectory(directory.Root);
        File.SetUnixFileMode(directory.Root, OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);

        AssertRefused(directory);
    }

    [Test]
    public void Prepare_RefusesAPathLongerThanASocketAddress()
    {
        var deep = Directory.CreateDirectory(_root.FilePath(new string('d', 80))).FullName;
        var directory = new VllmSocketDirectory(deep, _root.FilePath("node"), VllmServerTestValues.EffectiveUid());

        AssertRefused(directory);
        AssertEx.False(Directory.Exists(directory.Root), "nothing is created for a path that cannot work");
    }

    [Test]
    public void ResolveShortRoot_TakesOnlyThisUsersOwnerOnlyRuntimeDirectory()
    {
        var uid = VllmServerTestValues.EffectiveUid();
        var runtime = Directory.CreateDirectory(_root.FilePath("runtime"), OwnerOnly).FullName;
        var open = Directory.CreateDirectory(_root.FilePath("open")).FullName;
        File.SetUnixFileMode(open, OwnerOnly | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        AssertEx.Equal(runtime, VllmSocketDirectory.ResolveShortRoot(runtime, uid));
        AssertEx.Equal("/tmp", VllmSocketDirectory.ResolveShortRoot(runtime, uid + 1));
        AssertEx.Equal("/tmp", VllmSocketDirectory.ResolveShortRoot(open, uid));
        AssertEx.Equal("/tmp", VllmSocketDirectory.ResolveShortRoot(null, uid));
        AssertEx.Equal("/tmp", VllmSocketDirectory.ResolveShortRoot("relative/run", uid));
    }

    private VllmSocketDirectory Create(string node = "node") =>
        new(_root.Path, _root.FilePath(node), VllmServerTestValues.EffectiveUid());

    private static void AssertRefused(VllmSocketDirectory directory)
    {
        var refusal = AssertEx.Throws<VllmServerStartException>(() => directory.Prepare(1));
        AssertEx.Equal(VllmServerStartFailure.Refused, refusal.Failure);
    }
}
