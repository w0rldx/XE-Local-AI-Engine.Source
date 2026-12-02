namespace XE_Local_AI_Engine.Tests.Runtimes.Llama;

using NSubstitute;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.HuggingFace.Implementation;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Tests.Providers.HuggingFace;
using XE_Local_AI_Engine.Tests.Testing;
using Infra = XE_Local_AI_Engine.Tests.Providers.HuggingFace.GgufStoreTestInfrastructure;

/// <summary>
///     Verify of a LoRA adapter probes what the child serves: the base's chat template. The adapter GGUF has no template
///     of its own, so reading its header would skip the tool probe on a tool-capable base.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class LlamaAdapterVerifyTests
{
    private const string Model = LlamaLoadTestRig.Model;
    private const string BaseModel = "org/Base-GGUF:Q4_K_M";

    [Test]
    public async Task Verify_OfAnAdapterOverAToolCapableBase_ProbesTheToolCall_AndFailsOnAFailedCall()
    {
        using var rig = new LlamaLoadTestRig(realRegistry: true);
        var registry = (GgufModelRegistry)rig.Registry;
        var directory = Path.GetDirectoryName(rig.ModelPath)!;
        var installed = AssertEx.NotNull(await registry.FindAsync(Model, CancellationToken.None));
        var basePath = Path.Combine(directory, "base.gguf");
        await File.WriteAllBytesAsync(basePath, new GgufHeaderBytesBuilder()
                                                .WithString("general.architecture", "llama")
                                                .WithString("tokenizer.chat_template",
                                                    "{%- if tools %}{%- for tool in tools %}{{- tool | tojson }}{%- endfor %}{%- endif %}"
                                                    + "{%- for message in messages %}{%- if message.tool_calls %}<tool_call>{%- endif %}{%- endfor %}")
                                                .Build());
        await registry.UpsertAsync(installed with
        {
            ModelName = BaseModel,
            RepoId = "org/Base-GGUF",
            FileName = "base.gguf",
            LocalPath = basePath,
            SizeBytes = new FileInfo(basePath).Length,
            RegistryRevision = null
        }, CancellationToken.None);
        // The rig's model becomes a LoRA adapter over that base: its own GGUF carries no chat template.
        await File.WriteAllBytesAsync(rig.ModelPath, new GgufHeaderBytesBuilder()
                                                     .WithString("general.architecture", "llama")
                                                     .WithString("general.type", "adapter")
                                                     .Build());
        var adapterSize = new FileInfo(rig.ModelPath).Length;
        await registry.UpsertAsync(installed with
        {
            SizeBytes = adapterSize,
            AdapterFileName = installed.FileName,
            AdapterSizeBytes = adapterSize,
            BaseModelName = BaseModel,
            RegistryRevision = null
        }, CancellationToken.None);
        var options = Infra.Options(directory);
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler(static (_, _) => throw new InvalidOperationException("Listing installed models must not download."));
        using var http = new HttpClient(handler);
        var store = Infra.Store(Infra.DownloadClient(http, Infra.NoTokenStore(), Infra.AbundantSpace(), options), Infra.DiscoveryWith(), registry, options);
        rig.ModelStore.ListInstalledModelsAsync(Arg.Any<CancellationToken>()).Returns(call => store.ListInstalledModelsAsync(call.Arg<CancellationToken>()));

        var descriptor = (await store.ListInstalledModelsAsync(CancellationToken.None)).Single(d => d.ModelName == Model);
        AssertEx.True(descriptor.IsToolCapable, "the adapter lists the base's tool support.");

        var result = await rig.LoadTest.RunAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Failed, result.Outcome);
        AssertEx.Equal("Tool call: the model returned no parsed call to the offered tool.", result.Message);
        AssertEx.NotNull(rig.Chat.Requests[^1]["tools"], "the Verify offered the tool.");
        AssertEx.False(await rig.IsVerifiedAsync());
    }
}
