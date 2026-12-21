namespace XE_Local_AI_Engine.Tests.Providers.Vllm;

using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;
using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Providers.Vllm.Implementation;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Vllm;

/// <summary>The only place vLLM flag names live: what every launch carries, what none may, and the memory share it asks for.</summary>
[Category(TestCategories.Unit)]
public sealed class VllmServerArgumentBuilderTests
{
    private const string Socket = "/run/x/xe-vllm-0123456789abcdef/3.sock";

    private static readonly string[] Forbidden =
        ["--trust-remote-code", "--host", "--port", "--api-key", "--allowed-local-media-path", "--enable-lora", "--lora-modules", "--max-loras"];

    [Test]
    public void Build_AFullEntry_IsExactlyTheExpectedLaunch()
    {
        var arguments = VllmServerArgumentBuilder.Build(VllmServerTestValues.Request(reasoningParser: "qwen3", toolCallParser: "qwen3_coder", autoToolChoice: true,
            switches: VllmServerSwitches.DisableFlashInferAutotune), Socket);

        AssertEx.Equal("-I -B -m vllm.entrypoints.cli.main serve /models/vllm/org--repo/rev --uds " + Socket
                                                                                                    + " --served-model-name qwen3.5-9b-nvfp4 --max-model-len 16384 --max-num-seqs 4 --gpu-memory-utilization 0.42"
                                                                                                    + " --allowed-media-domains xe-media.invalid --reasoning-parser qwen3 --tool-call-parser qwen3_coder"
                                                                                                    + " --enable-auto-tool-choice --disable-flashinfer-autotune",
            string.Join(' ', arguments));
    }

    [Test]
    public void Build_EveryShape_AlwaysCarriesTheSocketAndAMediaDomain_AndNoForbiddenFlag()
    {
        VllmServerStartRequest[] shapes =
        [
            VllmServerTestValues.Request(),
            VllmServerTestValues.Request(reasoningParser: "gemma4", toolCallParser: "gemma4", autoToolChoice: true),
            VllmServerTestValues.Request(toolCallParser: "qwen3_coder"),
            VllmServerTestValues.Request(switches: VllmServerSwitches.DisableFlashInferAutotune)
        ];

        foreach (var shape in shapes)
        {
            var arguments = VllmServerArgumentBuilder.Build(shape, Socket);

            AssertEx.Equal(Socket, arguments[IndexAfter(arguments, "--uds")]);
            AssertEx.NotEmpty(arguments[IndexAfter(arguments, "--allowed-media-domains")]);
            AssertEx.Empty(arguments.Where(argument => Forbidden.Contains(argument, StringComparer.Ordinal) || argument.Contains("lora", StringComparison.OrdinalIgnoreCase)));
        }
    }

    [Test]
    public void Build_ACustomModelEntry_NeverEmitsAForbiddenFlag()
    {
        var sample = VllmCustomModelTestData.Definition();
        VllmCustomModelDefinition[] definitions =
        [
            sample,
            sample with
            {
                ToolParser = null,
                ReasoningParser = null,
                Capabilities = []
            },
            sample with
            {
                ToolParser = "llama3_json",
                ReasoningParser = null,
                Capabilities = ["Tools"],
                Switches = ["DisableFlashInferAutotune"]
            }
        ];
        var gpu = new VllmGpu
        {
            Uuid = VllmRuntimeHarness.GpuUuid,
            ComputeCapability = "8.9",
            MemoryTotalMiB = 32768,
            DriverVersion = "580.95.05"
        };

        foreach (var definition in definitions)
        {
            var arguments = VllmServerArgumentBuilder.Build(VllmLaunchIdentity.StartRequest(definition.ToEntry(), "/models/vllm/qwen--qwen3-4b-awq/rev", gpu, 1), Socket);

            AssertEx.Equal(definition.Id, arguments[IndexAfter(arguments, "--served-model-name")]);
            AssertEx.Empty(arguments.Where(argument => Forbidden.Contains(argument, StringComparer.Ordinal) || argument.Contains("lora", StringComparison.OrdinalIgnoreCase)
                                                                                                            || argument.Contains("remote", StringComparison.OrdinalIgnoreCase)));
            AssertEx.Equal(definition.ToolParser is not null, arguments.Contains("--enable-auto-tool-choice", StringComparer.Ordinal));
        }
    }

    [Test]
    [Arguments(16.0, "0.50")]
    [Arguments(13.4, "0.42")]
    [Arguments(30.4, "0.95")]
    [Arguments(0.1, "0.01")]
    public void Build_ComputesTheUtilizationFromTheRequestedShare(double gib, string expected)
    {
        var arguments = VllmServerArgumentBuilder.Build(VllmServerTestValues.Request(gpuMemoryGiB: gib), Socket);

        AssertEx.Equal(expected, arguments[IndexAfter(arguments, "--gpu-memory-utilization")]);
    }

    [Test]
    [Arguments(30.5)]
    [Arguments(32.0)]
    [Arguments(0.0)]
    [Arguments(-1.0)]
    public void Build_RefusesAShareAboveTheMaximumOrNotPositive(double gib)
    {
        AssertEx.Null(VllmGpuMemoryUtilization.ComputeOrNull(gib, 32768));
        _ = AssertEx.Throws<ArgumentOutOfRangeException>(() => VllmServerArgumentBuilder.Build(VllmServerTestValues.Request(gpuMemoryGiB: gib), Socket));
    }

    [Test]
    public void Build_RefusesValuesThatCouldSmuggleAFlag()
    {
        _ = AssertEx.Throws<ArgumentException>(() => VllmServerArgumentBuilder.Build(VllmServerTestValues.Request(toolCallParser: "--trust-remote-code"), Socket));
        _ = AssertEx.Throws<ArgumentException>(() => VllmServerArgumentBuilder.Build(VllmServerTestValues.Request(reasoningParser: "qwen3 --port"), Socket));
        _ = AssertEx.Throws<ArgumentException>(() => VllmServerArgumentBuilder.Build(VllmServerTestValues.Request(servedModelName: "--api-key"), Socket));
        _ = AssertEx.Throws<ArgumentException>(() => VllmServerArgumentBuilder.Build(VllmServerTestValues.Request(autoToolChoice: true), Socket));
        _ = AssertEx.Throws<ArgumentException>(() => VllmServerArgumentBuilder.Build(VllmServerTestValues.Request(switches: (VllmServerSwitches)2), Socket));
        var relative = new VllmServerStartRequest
        {
            Generation = 1,
            ModelDirectory = "models/rev",
            ServedModelName = "m",
            GpuUuid = VllmRuntimeHarness.GpuUuid,
            MaxModelLength = 1,
            MaxNumSeqs = 1,
            GpuMemoryGiB = 1,
            GpuMemoryTotalMiB = 32768,
            EnableAutoToolChoice = false
        };
        _ = AssertEx.Throws<ArgumentException>(() => VllmServerArgumentBuilder.Build(relative, Socket));
    }

    [Test]
    public void Describe_NamesNoNodePath_AndChangesWithTheLaunch()
    {
        var description = VllmServerLaunchSpec.Describe(VllmServerTestValues.Request(), "/nonexistent");

        AssertEx.False(description.Contains("/models/", StringComparison.Ordinal), "the model path is a placeholder");
        AssertEx.Contains(description, "--uds\n<socket>");
        AssertEx.Contains(description, "serve\n<model>");
        AssertEx.Contains(description, "\nenv:CUDA_CACHE_PATH,");
        AssertEx.Equal(description, VllmServerLaunchSpec.Describe(VllmServerTestValues.Request(), "/nonexistent"));
        AssertEx.True(!string.Equals(description, VllmServerLaunchSpec.Describe(VllmServerTestValues.Request(toolCallParser: "qwen3_coder"), "/nonexistent"), StringComparison.Ordinal),
            "a changed launch changes the description");
    }

    private static int IndexAfter(IReadOnlyList<string> arguments, string flag)
    {
        var index = arguments.ToList().IndexOf(flag);
        AssertEx.True(index >= 0 && index + 1 < arguments.Count, $"{flag} is present with a value");
        return index + 1;
    }
}
