namespace XE_Local_AI_Engine.Tests.Endpoints.LocalModels;

using XE_Local_AI_Engine.Client.Endpoints.LocalModels.V1;
using XE_Local_AI_Engine.Client.Endpoints.LocalModels.V1.Mappers;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.OpenAICompat;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The chat model list carries external OpenAI-compatible models as their own family, and carries the four
///     connection facts (<c>displayLabel</c>, <c>externalConnectionId</c>, <c>externalConnectionName</c>,
///     <c>declaredLocality</c>) that a bare <c>provider: "external"</c> tag cannot express.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class LocalModelsExternalMappingTests
{
    [Test]
    public void ExternalProviderTag_MatchesTheProvidersOwnName()
    {
        // The DTO layer restates the constant rather than referencing the provider assembly (the layer tests freeze
        // that graph). If the two ever diverge, the picker would tag entries with a provider name the resolver has
        // never heard of — and nothing else in the build would notice.
        AssertEx.Equal(ExternalProviderConstants.ProviderName, LocalModelProviders.External);
    }

    [Test]
    public void ToExternalProviderModelResponses_CarriesTheDeclaredCapabilitiesAndTheConnectionIdentity()
    {
        var responses = LocalModelsMapper.ToExternalProviderModelResponses([
                Registration(ExternalProviderLocality.Local,
                    supportsTools: true,
                    supportsVision: true,
                    supportsReasoning: true)
            ],
            selectedModelName: null);

        var model = responses.Single();
        AssertEx.Equal("ext:unsloth-box/qwen3-27b", model.ModelName);
        AssertEx.Equal(LocalModelProviders.External, model.Provider);
        AssertEx.Equal("Qwen3 27B", model.DisplayLabel);
        AssertEx.Equal("unsloth-box", model.ExternalConnectionId);
        AssertEx.Equal("Unsloth box", model.ExternalConnectionName);
        AssertEx.Equal(LocalModelDeclaredLocalities.Local, model.DeclaredLocality);
        AssertEx.Equal(ModelKind.Chat.ToString(), model.Kind);
        AssertEx.True(model.IsToolCapable);
        AssertEx.True(model.IsMultimodalCapable);
        AssertEx.True(model.IsReasoningCapable);

        // Native reasoning is a llama.cpp chat-template concept: an external model must never be diverted out of the
        // graded reasoning_effort path by claiming it.
        AssertEx.False(model.IsNativeReasoningCapable);

        // Vacuously enforceable: this provider emits no budget marker, so there is no cap for a server to ignore.
        AssertEx.True(model.ReasoningBudgetEnforceable);

        // Size and install time describe node-local weights; the node holds none for these.
        AssertEx.Null(model.SizeBytes);
        AssertEx.Null(model.ModifiedAtUtc);
    }

    [Test]
    public void ToExternalProviderModelResponses_SeparatesGradedEffortFromPlainReasoning()
    {
        var graded = LocalModelsMapper.ToExternalProviderModelResponses([Registration(ExternalProviderLocality.Local, supportsReasoning: true, supportsReasoningEffort: true)],
            selectedModelName: null);
        var ungraded = LocalModelsMapper.ToExternalProviderModelResponses([Registration(ExternalProviderLocality.Local, supportsReasoning: true)],
            selectedModelName: null);

        // Both models reason; only one honors reasoning_effort. Without this pair the composer offers a graded menu
        // of levels to an endpoint that ignores every one of them.
        AssertEx.Equal(expected: true, graded.Single().IsReasoningEffortCapable);
        AssertEx.Equal(expected: false, ungraded.Single().IsReasoningEffortCapable);
    }

    [Test]
    [Arguments(ExternalProviderApiSurface.ChatCompletions, true, true)]
    [Arguments(ExternalProviderApiSurface.ChatCompletions, false, false)]
    [Arguments(ExternalProviderApiSurface.Responses, true, false)]
    [Arguments(ExternalProviderApiSurface.Responses, false, false)]
    public void ThinkingSwitch_ListAndDetailsReportOnlySupportedSwitches(ExternalProviderApiSurface surface, bool declared, bool expected)
    {
        var registration = Registration(ExternalProviderLocality.Local, supportsReasoning: true, surface: surface, thinkingSwitch: declared);

        var listed = LocalModelsMapper.ToExternalProviderModelResponses([registration], selectedModelName: null).Single();

        AssertEx.Equal(expected, listed.IsThinkingSwitchCapable);
        AssertEx.Equal(expected, registration.ToDetailsResponse().IsThinkingSwitchCapable);
    }

    [Test]
    public void ToExternalProviderModelResponses_ReportsADeclaredCloudConnectionAsCloud()
    {
        var responses = LocalModelsMapper.ToExternalProviderModelResponses([Registration(ExternalProviderLocality.Cloud)], selectedModelName: null);

        AssertEx.Equal(LocalModelDeclaredLocalities.Cloud, responses.Single().DeclaredLocality);
    }

    [Test]
    public void ToExternalProviderModelResponses_MarksTheSelectedExternalModel()
    {
        var responses = LocalModelsMapper.ToExternalProviderModelResponses([Registration(ExternalProviderLocality.Local)],
            "ext:unsloth-box/qwen3-27b");

        AssertEx.True(responses.Single().IsSelected);
    }

    [Test]
    public void ToListResponse_AppendsExternalModelsAfterTheLocalAndCloudFamilies()
    {
        var localModels = new[]
        {
            new LocalModelDescriptor
            {
                ModelName = "qwen3:8b",
                ProviderName = LocalModelProviders.Engine,
                IsAvailable = true,
                SizeBytes = 1024,
                ModifiedAt = null,
                MaxContextTokens = null
            }
        };
        var cloud = LocalModelsMapper.ToCodexCloudModelResponses(null);
        var external = LocalModelsMapper.ToExternalProviderModelResponses([Registration(ExternalProviderLocality.Local)], selectedModelName: null);

        var response = LocalModelsMapper.ToListResponse(selectedModelName: null,
            configuredDefaultModelName: null,
            new Dictionary<string, ModelClassificationRecord>(),
            cloud,
            localModels,
            external);

        AssertEx.Equal("rt:llamacpp/qwen3:8b", response.Items[0].ModelName);

        // Undeclared, not false: a local model's graded control follows its template's `thinking` capability, and this
        // field must never be read as an answer for a provider that never declared one.
        AssertEx.Null(response.Items[0].IsReasoningEffortCapable);
        AssertEx.Null(response.Items[0].IsThinkingSwitchCapable);
        AssertEx.Equal(LocalModelProviders.External, response.Items[^1].Provider);
        AssertEx.Equal(expected: 1, response.Items.Count(static item => item.Provider == LocalModelProviders.External));
    }

    [Test]
    public void ToListResponse_WithNoGguf_StillCarriesExternalModels()
    {
        // An external model is served by someone else's endpoint, so a node with no GGUF must keep offering it enabled.
        var external = LocalModelsMapper.ToExternalProviderModelResponses([Registration(ExternalProviderLocality.Local)], selectedModelName: null);

        var response = LocalModelsMapper.ToListResponse(selectedModelName: null,
            configuredDefaultModelName: null,
            new Dictionary<string, ModelClassificationRecord>(),
            cloudModels: null,
            ggufModels: null,
            external);

        AssertEx.Equal(LocalModelProviders.External, response.Items.Single().Provider);
    }

    [Test]
    public void ToAzureFoundryCloudModelResponses_CarriesTheStoredDisplayLabel()
    {
        // The regression this fixes: the operator sets the label in the Azure settings editor, it round-trips through
        // settings, and until the list DTO had a field for it, it was dropped before the picker ever saw it.
        var connection = new StoredAzureFoundryConnection
        {
            Models =
            [
                new StoredAzureFoundryModel
                {
                    DeploymentName = "gpt-5-deployment",
                    DisplayLabel = "GPT-5 (prod)"
                }
            ]
        };

        var responses = LocalModelsMapper.ToAzureFoundryCloudModelResponses(connection, selectedModelName: null);

        AssertEx.Equal("GPT-5 (prod)", responses.Single().DisplayLabel);
    }

    private static ExternalProviderModelRegistration Registration(ExternalProviderLocality locality,
        bool supportsTools = false,
        bool supportsVision = false,
        bool supportsReasoning = false,
        bool supportsReasoningEffort = false,
        ExternalProviderApiSurface surface = ExternalProviderApiSurface.ChatCompletions,
        bool thinkingSwitch = false)
    {
        return new ExternalProviderModelRegistration
        {
            Connection = new ExternalProviderConnectionDescriptor
            {
                Id = "unsloth-box",
                DisplayName = "Unsloth box",
                BaseUrl = new Uri("http://127.0.0.1:18099/v1/"),
                Locality = locality,
                CloudGrants = ExternalProviderCloudGrants.None
            },
            Model = new ExternalProviderModelDescriptor
            {
                WireId = "qwen3-27b",
                DisplayName = "Qwen3 27B",
                ContextLength = 32768,
                SupportsTools = supportsTools,
                SupportsVision = supportsVision,
                SupportsReasoning = supportsReasoning,
                ApiSurface = surface,
                ThinkingSwitch = thinkingSwitch,
                SupportsReasoningEffort = supportsReasoningEffort
            }
        };
    }
}
