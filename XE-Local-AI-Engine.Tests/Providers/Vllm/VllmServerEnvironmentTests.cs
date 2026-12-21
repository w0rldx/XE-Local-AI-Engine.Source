namespace XE_Local_AI_Engine.Tests.Providers.Vllm;

using System.Diagnostics;
using XE_Local_AI_Engine.Providers.Vllm.Implementation;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The serve environment is built from empty: exactly the allowlist, whatever the host inherited.</summary>
/// <remarks>Integration only because it fills a <see cref="ProcessStartInfo" />; nothing is started.</remarks>
[Category(TestCategories.Integration)]
public sealed class VllmServerEnvironmentTests
{
    private static readonly VllmRuntimeLayout Layout = new("/rt", "/scripts");

    [Test]
    public void Build_IsExactlyTheAllowlist_WithEveryCacheUnderTheRuntimeTree()
    {
        using var noWsl = new TempDirectory("xe-vllm-nowsl");

        var environment = Build(noWsl.Path);

        AssertEx.Equal(string.Join(',', VllmServerTestValues.Allowlist), string.Join(',', environment.Keys));
        AssertEx.Equal("/venv/bin:/usr/bin:/bin", environment["PATH"]);
        AssertEx.Equal("/run/x/home", environment["HOME"]);
        AssertEx.Equal("/run/x/tmp", environment["TMPDIR"]);
        AssertEx.Equal(VllmRuntimeHarness.GpuUuid, environment["CUDA_VISIBLE_DEVICES"]);
        AssertEx.Equal("lo", environment["GLOO_SOCKET_IFNAME"]);
        foreach (var cache in new[]
                 {
                     "XDG_CACHE_HOME",
                     "HF_HOME",
                     "VLLM_CACHE_ROOT",
                     "TORCHINDUCTOR_CACHE_DIR",
                     "TRITON_CACHE_DIR",
                     "FLASHINFER_WORKSPACE_BASE",
                     "CUDA_CACHE_PATH"
                 })
        {
            AssertEx.True(environment[cache].StartsWith(Layout.CacheDirectory + "/", StringComparison.Ordinal), $"{cache} is under the runtime cache");
        }

        foreach (var flag in new[]
                 {
                     "HF_HUB_OFFLINE",
                     "TRANSFORMERS_OFFLINE",
                     "HF_HUB_DISABLE_TELEMETRY",
                     "VLLM_NO_USAGE_STATS",
                     "DO_NOT_TRACK",
                     "PYTHONNOUSERSITE",
                     "PYTHONDONTWRITEBYTECODE"
                 })
        {
            AssertEx.Equal("1", environment[flag]);
        }
    }

    [Test]
    public void Build_AddsTheWslLibraryDirectory_OnlyWhenItHoldsLibcuda()
    {
        using var wsl = new TempDirectory("xe-vllm-wsl");
        AssertEx.False(Build(wsl.Path).ContainsKey("LD_LIBRARY_PATH"), "an empty directory is not a WSL driver directory");

        File.WriteAllText(wsl.FilePath("libcuda.so.1"), "");

        AssertEx.Equal(wsl.Path, Build(wsl.Path)["LD_LIBRARY_PATH"]);
    }

    [Test]
    public void ApplyTo_ReplacesAHostileInheritedEnvironment()
    {
        using var noWsl = new TempDirectory("xe-vllm-nowsl");
        var spec = VllmServerLaunchSpec.Create(VllmServerTestValues.Request(), "/venv/bin/python", "/run/x/1.sock", "/run/x/home", "/run/x/tmp",
            Layout, noWsl.Path);
        var startInfo = new ProcessStartInfo();
        foreach (var (name, value) in new Dictionary<string, string>(StringComparer.Ordinal)
                 {
                     ["LD_LIBRARY_PATH"] = "/evil/lib",
                     ["PYTHONPATH"] = "/evil/site",
                     ["HF_ENDPOINT"] = "https://evil.example",
                     ["HF_TOKEN"] = "hf_secret",
                     ["VLLM_SERVER_DEV_MODE"] = "1",
                     ["VLLM_ALLOW_RUNTIME_LORA_UPDATING"] = "1",
                     ["PATH"] = "/evil/bin"
                 })
        {
            startInfo.Environment[name] = value;
        }

        spec.ApplyTo(startInfo, "/usr/bin/setsid");

        AssertEx.Equal(string.Join(',', VllmServerTestValues.Allowlist), string.Join(',', startInfo.Environment.Keys.Order(StringComparer.Ordinal)));
        AssertEx.Equal("/venv/bin:/usr/bin:/bin", startInfo.Environment["PATH"]);
        AssertEx.Equal("/usr/bin/setsid", startInfo.FileName);
        AssertEx.Equal("/venv/bin/python", startInfo.ArgumentList[0]);
        AssertEx.Equal("/run/x/home", startInfo.WorkingDirectory);
    }

    [Test]
    [Arguments("")]
    [Arguments("0")]
    [Arguments("GPU-1; rm -rf /")]
    [Arguments("MIG-00000000-1111")]
    public void Build_RefusesAMalformedGpuUuid(string uuid)
    {
        _ = AssertEx.Throws<ArgumentException>(() =>
            VllmServerEnvironment.Build("/venv/bin/python", "/run/x/home", "/run/x/tmp", Layout, uuid, "/nonexistent"));
    }

    private static IReadOnlyDictionary<string, string> Build(string wslDirectory) =>
        VllmServerEnvironment.Build("/venv/bin/python", "/run/x/home", "/run/x/tmp", Layout, VllmRuntimeHarness.GpuUuid, wslDirectory);
}
