namespace XE_Local_AI_Engine.Tests.Vllm;

using System.Text;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;
using XE_Local_AI_Engine.Providers.HuggingFace.Options;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Tests.Providers.HuggingFace;

/// <summary>Synthetic repos and GPUs for the custom-model inspector tests: a passing Qwen3 AWQ repo on a scripted Hub, and a faked GPU; every value is made up.</summary>
internal static class VllmCustomModelInspectorTestData
{
    /// <summary>A template carrying the Qwen3 tool and thinking markers, so the family picks both parsers.</summary>
    public const string QwenTemplate = "{% if tools %}<tool_call>{% endif %}<think>{% if enable_thinking %}{% endif %}{% for m in messages %}{{ m.content }}{% endfor %}";

    public const string Awq = ",\"quantization_config\":{\"quant_method\":\"awq\",\"bits\":4,\"version\":\"gemm\"}";

    public const string Fp8 = ",\"quantization_config\":{\"quant_method\":\"fp8\",\"activation_scheme\":\"dynamic\"}";

    public const long GpuMiB = 32_607;

    /// <summary>A Qwen3 repo with a config, a tokenizer config holding the template, a tokenizer and one listed weight file.</summary>
    public static SafetensorsHubFake Repo(string repo = "Qwen/Qwen3-4B-AWQ", string configExtra = Awq, string architecture = "Qwen3ForCausalLM", string modelType = "qwen3")
    {
        var hub = new SafetensorsHubFake
        {
            RepoId = repo,
            CanonicalId = repo
        };
        hub.Files["config.json"] = Bytes(VllmCustomModelTestData.Config(architecture, modelType, dtype: "bfloat16", configExtra));
        hub.Files["tokenizer_config.json"] = Bytes(VllmCustomModelTestData.TokenizerConfig(QwenTemplate));
        hub.Files["tokenizer.json"] = Bytes("{\"version\":\"1.0\"}");
        hub.Weights["model.safetensors"] = 2_600_000_000;
        return hub;
    }

    public static VllmCustomModelInspector Inspector(SafetensorsHubFake hub, string? token = null, string capability = "12.0", long memoryMiB = GpuMiB,
        HuggingFaceOptions? options = null, TimeProvider? time = null, IVllmRuntimeService? runtime = null)
    {
        var tokens = SafetensorsHubFake.Tokens(token);
        time ??= TimeProvider.System;
        if (runtime is null)
        {
            runtime = Substitute.For<IVllmRuntimeService>();
            runtime.GetStatus().Returns(new VllmRuntimeStatus
            {
                Phase = VllmRuntimePhase.Idle,
                IsRunning = false,
                Installed = null,
                InterpreterPresent = false,
                Mismatches = [],
                SanitizedError = null,
                LogLines = [],
                StartedAtUtc = null,
                CompletedAtUtc = null
            });
        }

        return new VllmCustomModelInspector(hub.Discovery(tokens, options, time), hub.CheckpointStore(options), tokens, Gpu(capability, memoryMiB), time, runtime);
    }

    /// <summary>A probe that reports one supported GPU, or none when <paramref name="capability" /> is <see langword="null" />.</summary>
    public static IVllmRuntimePrerequisiteProbe Gpu(string? capability, long memoryMiB = GpuMiB)
    {
        var probe = Substitute.For<IVllmRuntimePrerequisiteProbe>();
        probe.ProbeAsync(Arg.Any<CancellationToken>()).Returns(new VllmRuntimePrerequisiteReport
        {
            Supported = capability is not null,
            CanInstall = capability is not null,
            Items = [],
            Gpu = capability is null
                ? null
                : new VllmGpu
                {
                    Uuid = "GPU-00000000-0000-0000-0000-000000000000",
                    ComputeCapability = capability,
                    MemoryTotalMiB = memoryMiB,
                    DriverVersion = "1.0"
                }
        });
        return probe;
    }

    public static byte[] Bytes(string text) =>
        Encoding.UTF8.GetBytes(text);
}
