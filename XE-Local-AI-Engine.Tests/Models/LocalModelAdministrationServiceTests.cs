namespace XE_Local_AI_Engine.Tests.Models;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using XE_Local_AI_Engine.Client.Configuration;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.CloudProviders.Implementation;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders.Implementation;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.Models.Implementation;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.Validation;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Providers.OpenAICompat;
using XE_Local_AI_Engine.Tests.Testing;

[Category(TestCategories.Unit)]
public sealed class LocalModelAdministrationServiceTests
{
    [Test]
    public async Task SelectDefaultAsync_InstalledLocalOnly_RejectsMissingModelWithoutSaving()
    {
        var settings = new FakeNodeSettingsStore(new StoredNodeSettings());
        var harness = new Harness(settings);
        harness.GgufStore.ExistsAsync("missing", Arg.Any<CancellationToken>()).Returns(false);

        var result = await harness.Service
                                  .SelectDefaultAsync("rt:llamacpp/missing", LocalModelSelectionPolicy.InstalledLocalOnly);

        AssertEx.False(result.Succeeded);
        AssertEx.Equal(LocalModelAdministrationFailureCodes.ModelNotInstalled, result.FailureCode);
        AssertEx.Equal(expected: 0, settings.WriteCount, "a rejected selection must reach the file by no route at all, not merely skip UpdateAsync.");
    }

    [Test]
    public async Task SelectDefaultAsync_ConfiguredModel_PreservesExistingHttpPolicyAndInvalidatesCloudSelection()
    {
        var settings = new FakeNodeSettingsStore(new StoredNodeSettings
        {
            DefaultModelName = "old-cloud",
            CustomToolsEnabled = true
        });
        var harness = new Harness(settings);

        var result = await harness.Service
                                  .SelectDefaultAsync("rt:llamacpp/configured-only", LocalModelSelectionPolicy.ConfiguredModel);

        AssertEx.True(result.Succeeded);
        AssertEx.Equal("rt:llamacpp/configured-only", result.SelectedModelName);
        await harness.GgufStore.DidNotReceive().ExistsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        AssertEx.Equal(expected: 1, settings.WriteCount);
        AssertEx.Equal("rt:llamacpp/configured-only", settings.Current.DefaultModelName);
        AssertEx.Equal<bool?>(expected: true, settings.Current.CustomToolsEnabled, "an unrelated field must survive the selection write.");
        harness.CloudFactory.Received(1).InvalidateSelectionCache();
    }

    [Test]
    public async Task SelectDefaultAsync_WhenAnotherWriterLandsBetweenTheLoadAndTheWrite_KeepsItsFieldsAndReportsTheRealPrevious()
    {
        // Validation is async, so a whole-record save from settings loaded before it would roll back a concurrent write
        // (a boot-minted machine key); the previous name is read at write time so invalidation matches what hit disk.
        var settings = new FakeNodeSettingsStore(new StoredNodeSettings
            {
                DefaultModelName = "loaded-default"
            },
            siblingWriteBeforeTheUpdate: latest => latest with
            {
                MachineKey = "minted-while-validating",
                DefaultModelName = "selected-by-the-sibling"
            });
        var harness = new Harness(settings);

        var result = await harness.Service
                                  .SelectDefaultAsync("rt:llamacpp/configured-only", LocalModelSelectionPolicy.ConfiguredModel);

        AssertEx.True(result.Succeeded);
        AssertEx.Equal("rt:llamacpp/configured-only", settings.Current.DefaultModelName);
        AssertEx.Equal("minted-while-validating", settings.Current.MachineKey,
            "the key minted in the window must not be written back to null.");
        AssertEx.Equal("selected-by-the-sibling", result.PreviousModelName,
            "the previous name must come from the record at write time, not the one loaded before validation.");
    }

    [Test]
    public async Task SelectDefaultAsync_DecisionModel_IsRefusedAsNotChatWithoutSaving()
    {
        var settings = new FakeNodeSettingsStore(new StoredNodeSettings());
        var harness = new Harness(settings);
        harness.GgufStore.ListInstalledModelsAsync(Arg.Any<CancellationToken>())
               .Returns([Installed("org/Laya-GGUF:Q8_0", decisionType: "classify")]);

        var result = await harness.Service.SelectDefaultAsync("rt:llamacpp/org/Laya-GGUF:Q8_0", LocalModelSelectionPolicy.ConfiguredModel);

        AssertEx.False(result.Succeeded);
        AssertEx.Equal(LocalModelAdministrationFailureCodes.ModelKindNotChat, result.FailureCode);
        AssertEx.Equal(expected: 0, settings.WriteCount);
    }

    [Test]
    public async Task SelectDefaultAsync_ModelOverriddenToEmbedding_IsRefusedAsNotChat()
    {
        var settings = new FakeNodeSettingsStore(new StoredNodeSettings());
        var harness = new Harness(settings);
        harness.Classifications.GetByNameAsync("plain-model", Arg.Any<CancellationToken>())
               .Returns(Classification("plain-model", ModelKind.Unknown) with
               {
                   OverrideKind = ModelKind.Embedding
               });

        var result = await harness.Service.SelectDefaultAsync("rt:llamacpp/plain-model", LocalModelSelectionPolicy.ConfiguredModel);

        AssertEx.False(result.Succeeded);
        AssertEx.Equal(LocalModelAdministrationFailureCodes.ModelKindNotChat, result.FailureCode);
        AssertEx.Equal(expected: 0, settings.WriteCount);
    }

    // Nothing writes a detected kind any more, so an old row's value (even Embedding) no longer decides eligibility.
    [Test]
    [Arguments(ModelKind.Chat)]
    [Arguments(ModelKind.Unknown)]
    [Arguments(ModelKind.Embedding)]
    public async Task SelectDefaultAsync_StoredDetectedKindWithNoOverride_IsAccepted(ModelKind detectedKind)
    {
        var settings = new FakeNodeSettingsStore(new StoredNodeSettings());
        var harness = new Harness(settings);
        harness.GgufStore.ListInstalledModelsAsync(Arg.Any<CancellationToken>())
               .Returns([Installed("plain-model", decisionType: null)]);
        harness.Classifications.GetByNameAsync("plain-model", Arg.Any<CancellationToken>())
               .Returns(Classification("plain-model", detectedKind));

        var result = await harness.Service.SelectDefaultAsync("rt:llamacpp/plain-model", LocalModelSelectionPolicy.ConfiguredModel);

        AssertEx.True(result.Succeeded);
        AssertEx.Equal("rt:llamacpp/plain-model", settings.Current.DefaultModelName);
    }

    [Test]
    public async Task SelectDefaultAsync_ABareNameThatIsNoCloudModel_IsRefusedAsStaleWithoutSaving()
    {
        // A bare name is an id from before routing ids: refused in the shared words, never stored, even when a GGUF holds that key.
        var settings = new FakeNodeSettingsStore(new StoredNodeSettings());
        var harness = new Harness(settings);
        harness.GgufStore.ListInstalledModelsAsync(Arg.Any<CancellationToken>())
               .Returns([Installed("plain-model", decisionType: null)]);

        var result = await harness.Service.SelectDefaultAsync("plain-model", LocalModelSelectionPolicy.ConfiguredModel);

        AssertEx.False(result.Succeeded);
        AssertEx.Equal(LocalModelAdministrationFailureCodes.InvalidModelName, result.FailureCode);
        AssertEx.Equal(StaleModelReference.Describe("the node default", "plain-model"), result.DisplayMessage);
        AssertEx.Equal(expected: 0, settings.WriteCount);
    }

    [Test]
    public async Task SelectDefaultAsync_ABareCloudDeploymentName_IsStoredAsIs()
    {
        // Only the trust rule's positive Cloud answer keeps a bare name routable.
        var settings = new FakeNodeSettingsStore(new StoredNodeSettings());
        var harness = new Harness(settings);
        harness.CloudFactory.IsCloudProviderSelected("azure-gpt").Returns(true);

        var result = await harness.Service.SelectDefaultAsync("azure-gpt", LocalModelSelectionPolicy.ConfiguredModel);

        AssertEx.True(result.Succeeded, result.DisplayMessage);
        AssertEx.Equal("azure-gpt", settings.Current.DefaultModelName);
    }

    [Test]
    public async Task DeleteAsync_LlamaCppModel_UsesJournalledCoordinatorAndPurgesCommittedReceipt()
    {
        var harness = new Harness();
        var operationId = Guid.NewGuid();
        var receipt = new GgufDeletionStageReceipt(operationId, "local", [], [], [], "aliases", "members");
        var committed = new CommittedModelDeletion
        {
            OperationId = operationId,
            RequestedModelName = "local",
            RemovedModelNames = ["local"],
            StageReceipt = receipt
        };
        harness.DeletionCoordinator.CommitDeleteAsync("local", null, Arg.Any<CancellationToken>()).Returns(committed);

        // The llama.cpp routing id reaches the journalled coordinator as its artifact key.
        var result = await harness.Service.DeleteAsync("rt:llamacpp/local");

        AssertEx.True(result.Succeeded);
        AssertEx.True(result.Deleted);
        await harness.DeletionCoordinator.Received(1).PurgeAfterSuccessAsync(committed, CancellationToken.None);
    }

    [Test]
    public async Task DeleteAsync_WhenPostCommitPurgeFails_ReturnsLogicalSuccessForStartupReconciliation()
    {
        var harness = new Harness();
        var operationId = Guid.NewGuid();
        var receipt = new GgufDeletionStageReceipt(operationId, "local", [], [], [], "aliases", "members");
        var committed = new CommittedModelDeletion
        {
            OperationId = operationId,
            RequestedModelName = "local",
            RemovedModelNames = ["local"],
            StageReceipt = receipt
        };
        harness.DeletionCoordinator.CommitDeleteAsync("local", null, Arg.Any<CancellationToken>()).Returns(committed);
        harness.DeletionCoordinator.PurgeAfterSuccessAsync(committed, CancellationToken.None)
               .Returns(Task.FromException(new IOException("purge failed")));

        // The llama.cpp routing id reaches the journalled coordinator as its artifact key.
        var result = await harness.Service.DeleteAsync("rt:llamacpp/local");

        AssertEx.True(result.Succeeded);
        AssertEx.True(result.Deleted);
        await harness.DeletionCoordinator.Received(1).PurgeAfterSuccessAsync(committed, CancellationToken.None);
    }

    [Test]
    public async Task DeleteAsync_ABareName_NeverReachesTheGgufDeletionCoordinator()
    {
        // Only a llama.cpp routing id deletes a GGUF; any other id goes to the provider that serves it, which refuses a stale one.
        var harness = new Harness();

        _ = await harness.Service.DeleteAsync("local");

        await harness.DeletionCoordinator.DidNotReceive().CommitDeleteAsync(Arg.Any<string>(), null, Arg.Any<CancellationToken>());
        _ = await harness.ProviderResolver.Received(1).ResolveProviderNameForModelAsync("local", Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments("rt:vllm/held", true)]
    [Arguments("rt:vllm/typo", false)]
    public async Task DeleteAsync_AnotherRuntimesId_ReportsWhetherThatRuntimeHeldTheModel(string modelName, bool expected)
    {
        var vllm = new FakeInferenceRuntime(RuntimeIds.Vllm);
        vllm.Models["held"] = FakeInferenceRuntime.Behaviour();
        var engine = new EngineRuntimeModelProvider(FakeInferenceRuntime.Registry(vllm), TimeProvider.System, NullLogger<EngineRuntimeModelProvider>.Instance);
        var harness = new Harness();
        harness.ProviderResolver.ResolveProviderNameForModelAsync(modelName, Arg.Any<CancellationToken>()).Returns(EngineRuntimeModelProvider.Name);
        harness.ProviderResolver.ResolveProvider(EngineRuntimeModelProvider.Name).Returns(engine);

        var result = await harness.Service.DeleteAsync(modelName);

        AssertEx.True(result.Succeeded);
        AssertEx.Equal(expected, result.Deleted, "A delete the runtime could not apply must never read as a removal.");
        AssertEx.Equal(modelName["rt:vllm/".Length..], string.Join(",", vllm.Deleted));
    }

    [Test]
    public async Task DeleteAsync_BlankName_IsRejectedBeforeProviderResolution()
    {
        var harness = new Harness();

        var result = await harness.Service.DeleteAsync("  ");

        AssertEx.False(result.Succeeded);
        AssertEx.Equal(LocalModelAdministrationFailureCodes.InvalidModelName, result.FailureCode);
        await harness.ProviderResolver.DidNotReceive()
                     .ResolveProviderNameForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private static LocalModelDescriptor Installed(string modelName, string? decisionType) =>
        new()
        {
            ModelName = modelName,
            ProviderName = EngineRuntimeModelProvider.Name,
            IsAvailable = true,
            SizeBytes = null,
            ModifiedAt = null,
            MaxContextTokens = null,
            DecisionType = decisionType
        };

    private static ModelClassificationRecord Classification(string modelName, ModelKind detectedKind) =>
        new()
        {
            ModelName = modelName,
            Digest = null,
            DetectedKind = detectedKind,
            DetectedCapabilitiesJson = null,
            OverrideKind = null,
            DetectedAtUtc = null,
            UpdatedAtUtc = 1
        };

    private sealed class Harness
    {
        public Harness(INodeSettingsStore? settings = null)
        {
            Settings = settings ?? Substitute.For<INodeSettingsStore>();
            var modelNameValidator = new ModelNameValidator(Options.Create(new SecurityOptions()));
            var scopeFactory = new ServiceCollection().AddSingleton(Classifications)
                                                      .BuildServiceProvider()
                                                      .GetRequiredService<IServiceScopeFactory>();
            // The production trust rule: a bare name nobody claims is Unresolved, so the fail-closed cloud resolver would call it cloud.
            var trust = new ModelTrustResolver(new FakeExternalProviderRegistry(),
                Substitute.For<IExternalProviderRegistryCache>(),
                CloudFactory,
                FakeInferenceRuntime.Registry(),
                NullLogger<ModelTrustResolver>.Instance);
            CloudResolver = new CloudModelResolver(Substitute.For<ICloudCredentialStore>(), trust, NullLogger<CloudModelResolver>.Instance);
            var selectionPolicy = new DefaultModelSelectionPolicy(GgufStore, CloudResolver, CloudFactory, modelNameValidator, trust, scopeFactory);
            Service = new LocalModelAdministrationService(DeletionCoordinator,
                ProviderResolver,
                Settings,
                selectionPolicy,
                modelNameValidator,
                NullLogger<LocalModelAdministrationService>.Instance);
        }

        public ILocalModelDeletionCoordinator DeletionCoordinator { get; } = Substitute.For<ILocalModelDeletionCoordinator>();
        public ILocalModelProviderResolver ProviderResolver { get; } = Substitute.For<ILocalModelProviderResolver>();
        public IGgufModelStore GgufStore { get; } = Substitute.For<IGgufModelStore>();
        public IModelClassificationStore Classifications { get; } = Substitute.For<IModelClassificationStore>();
        public INodeSettingsStore Settings { get; }
        public ICloudModelResolver CloudResolver { get; }
        public IActiveCloudChatClientFactory CloudFactory { get; } = Substitute.For<IActiveCloudChatClientFactory>();
        public LocalModelAdministrationService Service { get; }
    }
}
