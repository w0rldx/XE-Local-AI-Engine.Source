namespace XE_Local_AI_Engine.Tests.Providers.Strata;

using System.Text.Json;
using XE_Local_AI_Engine.Providers.Strata.Contracts;
using XE_Local_AI_Engine.Providers.Strata.Implementation;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

[Category(TestCategories.Unit)]
public sealed class StrataSandboxTests
{
    [Test]
    public void Configuration_KeepsExactInputsAndMemoryPolicy()
    {
        var q4 = StrataRecipe.Qwen4;
        using var config = JsonDocument.Parse(StrataSandbox.Configuration(q4, 131072, wsl: true));
        var args = config.RootElement.GetProperty("args").EnumerateArray().Select(static item => item.GetString()).ToList();
        AssertEx.Contains(args, "--mmap-experts");
        AssertEx.Equal("6", args[args.IndexOf("--ram-keep-gib") + 1]);
        AssertEx.Equal("0", args[args.IndexOf("--adapt-async") + 1]);
        AssertEx.Equal("/in/model.gguf", args[args.IndexOf("--ple-gguf") + 1]);
        AssertEx.Equal("/out/trunk40.gguf", args[args.IndexOf("--native") + 1]);
        AssertEx.Equal("int8", args[args.IndexOf("--kv") + 1]);
        AssertEx.Equal(3, StrataSandbox.Preparation(q4).Count);
        AssertEx.Equal(1, StrataSandbox.Preparation(StrataRecipe.Qwen36).Count);
        AssertEx.NotEqual(q4.StorageKey, StrataRecipe.Qwen36.StorageKey);
        AssertEx.Equal(q4, StrataRecipe.Find("Qwen4-35B-A3B-UD-Q4_K_M"));
        AssertEx.Null(StrataRecipe.Find(q4.StorageKey));
        _ = AssertEx.Throws<ArgumentOutOfRangeException>(() => StrataSandbox.Configuration(StrataRecipe.Qwen36, 65536, wsl: false));
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task PrivateNamespace_DoesNotInheritEnvironmentOrMountGpuDuringPreparation()
    {
        await using var node = new StrataRuntimeHarness();
        await node.InstallAsync();
        await using var runtime = await node.Service.AcquireAsync(CancellationToken.None);
        var recipe = StrataRecipe.Qwen36;
        var start = StrataSandbox.Command(runtime, recipe, "/source", "/output", null, StrataSandbox.Preparation(recipe).Single());
        AssertEx.Empty(start.Environment);
        AssertEx.False(start.UseShellExecute);
        AssertEx.Equal(StrataHostProbe.Bubblewrap, start.ArgumentList[0]);
        AssertEx.Contains(start.ArgumentList, "--unshare-net");
        AssertEx.Contains(start.ArgumentList, "--unshare-pid");
        AssertEx.Contains(start.ArgumentList, "--die-with-parent");
        AssertEx.False(start.ArgumentList.Contains("--dev-bind"));
        AssertEx.Equal("--ro-bind", start.ArgumentList[start.ArgumentList.IndexOf("/source") - 1]);
        var serve = StrataSandbox.Command(runtime, recipe, "/source", "/output", "/run", []);
        AssertEx.Equal("--ro-bind", serve.ArgumentList[serve.ArgumentList.IndexOf("/output") - 1]);
        AssertEx.Contains(serve.ArgumentList, "--dev-bind");
    }
}
