namespace XE_Local_AI_Engine.Client.Services.Swarms;

using System.Text;
using System.Text.Json;
using XE_Local_AI_Engine.AI.Agent.Tools;
using XE_Local_AI_Engine.AI.Agent.Tools.Implementation;
using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Models.Enums;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.Compute;
using XE_Local_AI_Engine.Client.Services.Invocation.Implementation;
using XE_Local_AI_Engine.Client.Services.Sandbox;
using XE_Local_AI_Engine.Client.Services.Tools.Implementation;

public sealed class SwarmTools
{
    private const SandboxProviderCapabilities Required = SandboxProviderCapabilities.SupportsFilesystemIsolation
                                                         | SandboxProviderCapabilities.SupportsNetworkPolicy | SandboxProviderCapabilities.SupportsResourceLimits
                                                         | SandboxProviderCapabilities.SupportsCommandCancellation | SandboxProviderCapabilities.SupportsKill;

    private readonly SwarmPrivileges _privileges;
    private readonly SwarmBindings _bindings;
    private readonly ILocalToolOfferProvider _offers;
    private readonly IToolApprovalPolicy _policy;
    private readonly ToolApprovalCoordinator _approvals;
    private readonly IAgentSandboxRuntimeProvider _sandbox;

    public SwarmTools(SwarmPrivileges privileges, SwarmBindings bindings, ILocalToolOfferProvider offers, IToolApprovalPolicy policy,
        ToolApprovalCoordinator approvals, IAgentSandboxRuntimeProvider sandbox)
    {
        ArgumentNullException.ThrowIfNull(privileges);
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(offers);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(approvals);
        ArgumentNullException.ThrowIfNull(sandbox);
        _privileges = privileges;
        _bindings = bindings;
        _offers = offers;
        _policy = policy;
        _approvals = approvals;
        _sandbox = sandbox;
    }

    internal async Task<IReadOnlyList<SwarmToolOffer>> ListAsync(SwarmState state, CancellationToken cancellationToken)
    {
        var tools = new List<SwarmToolOffer>();
        foreach (var member in state.Participants.Where(item => !item.Retired && !item.ParentId.HasValue && _privileges.Enabled))
        {
            try
            {
                foreach (var offer in await OfferedAsync(state, member, false, cancellationToken))
                {
                    tools.Add(new SwarmToolOffer
                    {
                        ParticipantId = member.Id,
                        Name = offer.Name,
                        ParameterSchema = offer.ParameterSchema!
                    });
                }
            }
            catch (SwarmValidationException)
            {
                // A missing model or definition must not make existing private artifacts unreadable.
            }
        }

        return tools;
    }

    private async Task<IEnumerable<AllowedToolDto>> OfferedAsync(SwarmState state, SwarmParticipant member, bool dispatch, CancellationToken cancellationToken)
    {
        var model = SwarmBindings.Model(state, member);
        var definition = await _bindings.DefinitionAsync(member.DefinitionId, member.DefinitionVersion, model, cancellationToken);
        if (!definition.AllowedToolNames.Any(Supported) || (!dispatch && !_offers.IsToolCapable(model))
                                                        || (dispatch && !(await _bindings.ModelAsync(model, cancellationToken)).Capabilities.SupportsTools))
        {
            return [];
        }

        var offers = await _offers.GetOfferedToolsForProfileAsync(model, isCloudModel: false, cancellationToken: cancellationToken);
        if (!_offers.IsToolCapable(model))
        {
            return [];
        }

        var compute = _privileges.ComputeEnabled && (_sandbox.Capabilities & Required) == Required;
        return offers.Where(offer =>
        {
            if (!Supported(offer.Name) || offer.Location != ToolLocation.ClientLocal || string.IsNullOrEmpty(offer.ParameterSchema)
                || !definition.AllowedToolNames.Contains(offer.Name, StringComparer.Ordinal) || offers.Count(item => item.Name == offer.Name) != 1)
            {
                return false;
            }

            var approval = _policy.RequiresApproval(offer.Name, offer.Category, offer.RequiresApproval);
            if (offer.Name == ComputeToolDefinition.ToolName)
            {
                return compute && offer.Category == ToolCategory.WriteExecute && approval && offer.ParameterSchema == ComputeToolDefinition.ParameterSchema;
            }

            return offer.Category == ToolCategory.ReadLocal && !approval && !definition.ToolApprovals.GetValueOrDefault(offer.Name);
        });

        static bool Supported(string name) =>
            name is "GetCurrentTime" or "Calculate" or ComputeToolDefinition.ToolName;
    }

    internal async Task<AllowedToolDto> ValidateAsync(SwarmState state, SwarmParticipant member, string name, string arguments, CancellationToken cancellationToken)
    {
        var tool = (await OfferedAsync(state, member, true, cancellationToken)).SingleOrDefault(item => item.Name == name);
        if (!_privileges.Enabled || member.ParentId.HasValue || member.Retired || tool is null)
        {
            throw new SwarmValidationException("This tool is unavailable for this participant.");
        }

        using var schema = JsonDocument.Parse(tool.ParameterSchema!);
        if (string.IsNullOrWhiteSpace(arguments) || Encoding.UTF8.GetByteCount(arguments) > 4096
                                                 || !ToolInvocationService.TryParseArguments(arguments, out var bag, out _, uniqueStringsOnly: true)
                                                 || (name == ComputeToolDefinition.ToolName && !bag.ContainsKey("code"))
                                                 || !ToolArgumentValidator.CoerceAndValidate(schema.RootElement, bag, rejectUnknownProperties: true).IsValid)
        {
            throw new SwarmValidationException("Supply one object matching the offered tool schema, up to 4096 bytes.");
        }

        return tool;
    }

    internal string Destination(string name) =>
        name == ComputeToolDefinition.ToolName ? _sandbox.ProviderName : "Local";

    internal Task AuditAsync(SwarmEffect effect, bool approved, long now, CancellationToken cancellationToken) =>
        _approvals.RecordPrivateDecisionAsync(effect.Id, effect.Request.Target,
            effect.Request.Target == ComputeToolDefinition.ToolName ? ToolCategory.WriteExecute : ToolCategory.ReadLocal, approved,
            Math.Max(0, now - effect.CreatedAtUtc), cancellationToken);
}
