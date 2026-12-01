namespace XE_Local_AI_Engine.Client.Services.Mcp.Implementation;

using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using XE_Local_AI_Engine.AI.Agent.Instructions;
using XE_Local_AI_Engine.AI.Agent.Tools;
using XE_Local_AI_Engine.Client.Common;
using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Models.Enums;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Services.Agents;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.Coder.Tools;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.WebAccess;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>Produces the repeatable, keyed execution binding used exclusively by inbound MCP execution.</summary>
/// <remarks>
///     Delegate saved agents and bare models are model-visible tool-less; only the forge-proof seeded Coder may receive its exact three
///     workspace-read tools. Agentic saved-agent bindings retain the complete resolved allowed-tool snapshot.
/// </remarks>
internal sealed class McpExecutionBindingResolver : IMcpExecutionBindingResolver
{
    private const int AgenticFingerprintVersion = 2;
    private const int DelegateFingerprintVersion = 1;

    private const string DefaultSubAgentPersonaInstructions =
        "You are a focused sub-agent. Complete the delegated task and return a concise result.";

    private static readonly HashSet<string> CoderToolNames =
    [
        CoderToolDefinition.ListFilesToolName,
        CoderToolDefinition.ReadFileToolName,
        CoderToolDefinition.SearchTextToolName
    ];

    private readonly IAgentDefinitionResolver _agentDefinitionResolver;
    private readonly IAgentDefinitionService _agentDefinitionService;
    private readonly IGgufModelStore _ggufModelStore;
    private readonly IAgentInstructionProvider _instructionProvider;
    private readonly IModelCapabilityResolver _modelCapabilityResolver;
    private readonly INodeSqliteKeyHolder _nodeKey;
    private readonly ILocalModelProviderResolver _providers;
    private readonly IModelTrustResolver _trust;

    public McpExecutionBindingResolver(IAgentDefinitionService agentDefinitionService,
        IAgentDefinitionResolver agentDefinitionResolver,
        IGgufModelStore ggufModelStore,
        IAgentInstructionProvider instructionProvider,
        IModelCapabilityResolver modelCapabilityResolver,
        INodeSqliteKeyHolder nodeKey,
        ILocalModelProviderResolver providers,
        IModelTrustResolver trust)
    {
        ArgumentNullException.ThrowIfNull(trust);
        _trust = trust;
        ArgumentNullException.ThrowIfNull(agentDefinitionService);
        _agentDefinitionService = agentDefinitionService;
        ArgumentNullException.ThrowIfNull(agentDefinitionResolver);
        _agentDefinitionResolver = agentDefinitionResolver;
        ArgumentNullException.ThrowIfNull(ggufModelStore);
        _ggufModelStore = ggufModelStore;
        ArgumentNullException.ThrowIfNull(instructionProvider);
        _instructionProvider = instructionProvider;
        ArgumentNullException.ThrowIfNull(modelCapabilityResolver);
        _modelCapabilityResolver = modelCapabilityResolver;
        ArgumentNullException.ThrowIfNull(nodeKey);
        _nodeKey = nodeKey;
        ArgumentNullException.ThrowIfNull(providers);
        _providers = providers;
    }

    public async Task<McpExecutionBindingResolution> ResolveAsync(McpExecutionBindingRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var hasAgent = !string.IsNullOrWhiteSpace(request.AgentKey);
        var hasModel = !string.IsNullOrWhiteSpace(request.ModelId);
        if (hasAgent == hasModel || (!hasAgent && !string.IsNullOrWhiteSpace(request.ModelOverrideId)))
        {
            return Reject(McpExecutionFailureCodes.InvalidRequest, "Cannot run: provide exactly one of agent or model.");
        }

        return hasModel
            ? await ResolveBareModelAsync(request, cancellationToken)
            : await ResolveSavedAgentAsync(request, cancellationToken);
    }

    // The queued-run executor's rule, so both name the same ids stale; a cloud name is not stale, and the availability check below refuses it.
    private async Task<McpExecutionBindingResolution?> StaleRefusalOrNullAsync(string? modelId, CancellationToken cancellationToken) =>
        StaleModelReference.IsStale(modelId, _trust)
            ? Reject(McpExecutionFailureCodes.ModelNotAvailable,
                await StaleModelReference.DescribeAsync("this MCP run", modelId!, _providers.DefaultProvider, cancellationToken))
            : null;

    private async Task<bool> IsInstalledGgufAsync(string modelId, CancellationToken cancellationToken) =>
        RuntimeModelId.TryParse(modelId, out var runtimeId, out var artifactKey)
        && string.Equals(runtimeId, RuntimeIds.LlamaCpp, StringComparison.Ordinal)
        && await _ggufModelStore.ExistsAsync(artifactKey, cancellationToken);

    private async Task<McpExecutionBindingResolution> ResolveBareModelAsync(McpExecutionBindingRequest request, CancellationToken cancellationToken)
    {
        var modelId = request.ModelId ?? throw new InvalidOperationException("A bare-model binding is resolved only for a request that names a model.");
        if (await StaleRefusalOrNullAsync(modelId, cancellationToken) is { } stale)
        {
            return stale;
        }

        if (!await IsInstalledGgufAsync(modelId, cancellationToken))
        {
            return Reject(McpExecutionFailureCodes.ModelNotAvailable, "Cannot run: the requested local model is not available.");
        }

        var instructions = string.IsNullOrWhiteSpace(request.Instructions)
            ? BaseInstructionComposer.Compose(_instructionProvider.GetBaseScaffold(), DefaultSubAgentPersonaInstructions)
            : request.Instructions;
        var binding = CreateBinding(modelId,
            instructions,
            agentDefinitionId: null,
            agentDefinitionVersion: null,
            [],
            reasoningEffort: null,
            supportsThinking: false,
            // A bare-model binding carries no reasoning at all (ChildReasoning is null for it), so the flag is never
            // read; keep it at the value that would be correct if it ever were.
            reasoningBudgetEnforceable: true,
            request.InboundContext);
        return McpExecutionBindingResolution.Success(binding);
    }

    private async Task<McpExecutionBindingResolution> ResolveSavedAgentAsync(McpExecutionBindingRequest request, CancellationToken cancellationToken)
    {
        var agentKey = request.AgentKey ?? throw new InvalidOperationException("A saved-agent binding is resolved only for a request that names an agent.");
        var definition = await _agentDefinitionService.GetByKeyAsync(agentKey, cancellationToken);
        if (definition is null)
        {
            return Reject(McpExecutionFailureCodes.AgentNotFound, "Cannot run: the requested saved agent was not found.");
        }

        if (!string.IsNullOrWhiteSpace(request.ModelOverrideId) && !string.IsNullOrWhiteSpace(definition.ModelProfile))
        {
            return Reject(McpExecutionFailureCodes.ModelOverrideNotAllowed, "Cannot run: a model override is allowed only for an agent without a pinned model.");
        }

        var modelId = definition.ModelProfile ?? request.ModelOverrideId;
        if (await StaleRefusalOrNullAsync(modelId, cancellationToken) is { } staleAgentModel)
        {
            return staleAgentModel;
        }

        if (string.IsNullOrWhiteSpace(modelId)
            || !await IsInstalledGgufAsync(modelId, cancellationToken))
        {
            return Reject(McpExecutionFailureCodes.ModelNotAvailable, "Cannot run: the agent's local model is not available.");
        }

        var capabilities = await _modelCapabilityResolver.ResolveAsync(modelId, cancellationToken);
        var (supportsThinking, supportsTools, _) = capabilities;
        // Only a binding that carries tools has a requirement: a non-agentic caller's binding is tool-less by design, the seeded Coder aside.
        var isSeededCoder = definition.Source == AgentDefinitionSource.Seeded
                            && string.Equals(definition.SeedSlug, AgentDefaults.CoderAgentSeedSlug, StringComparison.Ordinal);
        var bindsTools = request.InboundContext.IsAgentic || isSeededCoder;
        if (!supportsTools && bindsTools && AgentModelRequirements.RequiresTools(definition.AllowedToolNames, definition.Kind))
        {
            return Reject(McpExecutionFailureCodes.ModelNotAvailable,
                "Cannot run: the agent needs tool calling, which its local model is not known to support; pick a tool-capable model or remove the agent's tools.");
        }

        var resolved = await _agentDefinitionResolver.ResolveAsync(definition.Id,
            modelId,
            supportsTools: supportsTools,
            honorModelProfile: !string.IsNullOrWhiteSpace(definition.ModelProfile),
            cancellationToken: cancellationToken);
        if (resolved is null || resolved.AgentDefinitionVersion != definition.Version)
        {
            return Reject(McpExecutionFailureCodes.AgentConfigChanged, "Cannot run: the saved agent configuration changed while it was being resolved.");
        }

        IReadOnlyList<AllowedToolDto> allowedTools;
        if (request.InboundContext.IsAgentic)
        {
            // Agentic runs auto-approve every call, which would skip the web result review: the web tools never enter the binding.
            allowedTools = [.. resolved.AllowedTools.Where(static tool => !WebAccessToolCatalog.IsWebTool(tool.Name))];
        }
        else if (!isSeededCoder)
        {
            allowedTools = [];
        }
        else if (TryProjectExactCoderTools(resolved.AllowedTools, out var projectedTools))
        {
            allowedTools = projectedTools;
        }
        else
        {
            return Reject(McpExecutionFailureCodes.AgentConfigChanged,
                "Cannot run: the saved Coder capability configuration is incomplete or unsafe.");
        }

        var binding = CreateBinding(modelId,
            resolved.ResolvedSystemPrompt,
            definition.Id,
            definition.Version,
            allowedTools,
            resolved.ReasoningEffort,
            supportsThinking,
            capabilities.ReasoningBudgetEnforceable,
            request.InboundContext);
        return McpExecutionBindingResolution.Success(binding);
    }

    private static bool TryProjectExactCoderTools(IReadOnlyList<AllowedToolDto> resolvedTools, [NotNullWhen(true)] out IReadOnlyList<AllowedToolDto>? projectedTools)
    {
        // The shared resolver may append capabilities such as ask_user after applying the saved definition's allowed names; they are irrelevant to
        // inbound Coder execution and never enter its binding. The three expected names stay fail-closed: each occurs exactly once, read-only.
        var coderTools = resolvedTools.Where(static tool => CoderToolNames.Contains(tool.Name)).ToArray();
        if (coderTools.Length != CoderToolNames.Count
            || coderTools.Select(static tool => tool.Name).Distinct(StringComparer.Ordinal).Count() != CoderToolNames.Count
            || coderTools.Any(static tool => tool.Category != ToolCategory.ReadLocal
                                             || tool.Location != ToolLocation.ClientLocal
                                             || tool.RequiresApproval))
        {
            projectedTools = null;
            return false;
        }

        var toolsByName = coderTools.ToDictionary(static tool => tool.Name, StringComparer.Ordinal);
        projectedTools = Array.AsReadOnly(CoderToolDefinition.Descriptors
                                                             .OrderBy(static descriptor => descriptor.Name, StringComparer.Ordinal)
                                                             .Select(descriptor => new AllowedToolDto
                                                             {
                                                                 Id = toolsByName[descriptor.Name].Id,
                                                                 Name = descriptor.Name,
                                                                 Location = ToolLocation.ClientLocal,
                                                                 Description = descriptor.Description,
                                                                 ParameterSchema = descriptor.ParameterSchema,
                                                                 RequiresApproval = false,
                                                                 Category = ToolCategory.ReadLocal
                                                             })
                                                             .ToArray());
        return true;
    }

    private McpExecutionBinding CreateBinding(string modelId,
        string instructions,
        Guid? agentDefinitionId,
        int? agentDefinitionVersion,
        IReadOnlyList<AllowedToolDto> allowedTools,
        string? reasoningEffort,
        bool supportsThinking,
        bool reasoningBudgetEnforceable,
        McpInboundExecutionContext inboundContext)
    {
        IReadOnlyList<AllowedToolDto> immutableAllowedTools = Array.AsReadOnly(allowedTools.ToArray());
        var canonical = Utf8JsonBuffer.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", inboundContext.IsAgentic ? AgenticFingerprintVersion : DelegateFingerprintVersion);
            writer.WriteString("modelId", modelId);
            writer.WriteString("instructions", instructions);
            if (agentDefinitionId is { } definitionId)
            {
                writer.WriteString("agentDefinitionId", definitionId);
            }
            else
            {
                writer.WriteNull("agentDefinitionId");
            }

            if (agentDefinitionVersion is { } definitionVersion)
            {
                writer.WriteNumber("agentDefinitionVersion", definitionVersion);
            }
            else
            {
                writer.WriteNull("agentDefinitionVersion");
            }

            writer.WriteString("reasoningEffort", reasoningEffort);
            writer.WriteBoolean("supportsThinking", supportsThinking);
            if (inboundContext.IsAgentic)
            {
                writer.WriteString("mcpScope", inboundContext.Scope.ToString());
                writer.WriteString("mcpKeyPrefix", inboundContext.KeyPrefix);
            }

            writer.WriteStartArray("tools");
            foreach (var tool in immutableAllowedTools.OrderBy(static tool => tool.Name, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("name", tool.Name);
                writer.WriteString("location", tool.Location.ToString());
                writer.WriteString("category", tool.Category.ToString());
                writer.WriteBoolean("requiresApproval", tool.RequiresApproval);
                // An agentic binding carries the offer's tools, whose description every stored binding_fingerprint row was computed over as
                // null: kept null so those rows still match, and a description-only change stays outside binding drift as before.
                writer.WriteString("description", inboundContext.IsAgentic ? null : tool.Description);
                writer.WriteString("parameterSchema", tool.ParameterSchema);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        });

        var fingerprint = Convert.ToHexString(HMACSHA256.HashData(_nodeKey.Key.Span, canonical));
        return new McpExecutionBinding
        {
            BindingFingerprint = fingerprint,
            ModelId = modelId,
            Instructions = instructions,
            AgentDefinitionId = agentDefinitionId,
            AgentDefinitionVersion = agentDefinitionVersion,
            AllowedTools = immutableAllowedTools,
            ReasoningEffort = reasoningEffort,
            SupportsThinking = supportsThinking,
            // NOT written into the canonical fingerprint payload above: it is derived from modelId, which is already
            // hashed, so folding it in would invalidate every recorded binding fingerprint for no added identity.
            ReasoningBudgetEnforceable = reasoningBudgetEnforceable
        };
    }

    private static McpExecutionBindingResolution Reject(string failureCode, string displayMessage) =>
        McpExecutionBindingResolution.Rejected(failureCode, displayMessage);
}
