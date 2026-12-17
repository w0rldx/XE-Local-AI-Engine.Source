namespace XE_Local_AI_Engine.Tests.Integration;

using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Endpoints.Swarms.V1.Mappers;
using XE_Local_AI_Engine.Client.Hubs;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Client.Services.Invocation;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.Swarms;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Testing.FakeOpenAiGateway;
using XE_Local_AI_Engine.Tests.Testing;

internal static class SwarmTestSupport
{
    internal const string Key = "my-model:Q4_K_M";
    internal const string Model = EngineRuntimeModelProvider.LlamaCppIdPrefix + Key;
    internal const string Root = "/api/local/v1/swarms";
    internal static readonly CancellationToken Token = CancellationToken.None;
    internal static Guid OperatorId => SwarmMapper.OwnerId(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "node-admin-test")])));

    internal static async Task<EngineRuntimeTestHost> StartAsync(bool manual = false, IInvocationRunner? runner = null, bool wide = false,
        bool? enableReleases = null, string? dataRoot = null, TimeProvider? clock = null, string? peerKey = null,
        Action<IServiceCollection>? configure = null, bool allowSummaries = false, ModelRole peerRole = ModelRole.Chat)
    {
        var supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
        string[] keys = peerKey is null ? [Key] : [Key, peerKey];
        IReadOnlyList<LlamaServerProcessHealth> resident =
        [
            .. keys.Select(key => new LlamaServerProcessHealth
            {
                ModelName = key,
                Role = key == peerKey ? peerRole : ModelRole.Chat,
                IsResponsive = true,
                Detail = "Ready",
                EffectiveContextTokens = 32768
            })
        ];
        supervisor.CheckHealthAsync(Arg.Any<CancellationToken>()).Returns(resident);
        var host = await EngineRuntimeTestHost.StartAsync(keys, services =>
            {
                services.RemoveAll<LlamaServerExternalEndpointOptions>();
                services.AddSingleton(new LlamaServerExternalEndpointOptions());
                if (enableReleases == false)
                {
                    services.RemoveAll<SwarmPrivileges>();
                    services.AddSingleton(new SwarmPrivileges());
                }

                services.RemoveAll<ILlamaServerProcessSupervisor>();
                services.AddSingleton(supervisor);
                if (wide)
                {
                    const long gib = 1024L * 1024 * 1024;
                    var profiler = Substitute.For<IHardwareProfiler>();
                    profiler.GetProfileAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(new HardwareProfile
                    {
                        GpuVendor = GpuVendor.Nvidia,
                        GpuAccelAvailable = true,
                        VramKnown = true,
                        VramBytes = 16 * gib,
                        AvailableVramBytes = 8 * gib,
                        TotalRamBytes = 32 * gib,
                        AvailableRamBytes = 16 * gib,
                        CpuCores = 8,
                        FreeDiskBytes = 10 * gib
                    });
                    services.RemoveAll<IHardwareProfiler>();
                    services.AddSingleton(profiler);
                    var memory = Substitute.For<ILiveMemorySampler>();
                    memory.SampleFreshAsync(Arg.Any<CancellationToken>()).Returns(new LiveMemorySample
                    {
                        TotalRamBytes = 32 * gib,
                        AvailableRamBytes = 16 * gib,
                        Gpus =
                        [
                            new GpuMemorySample
                            {
                                Index = 0,
                                TotalVramBytes = 16 * gib,
                                AvailableVramBytes = 8 * gib,
                                UsedVramBytes = 8 * gib
                            }
                        ]
                    });
                    services.RemoveAll<ILiveMemorySampler>();
                    services.AddSingleton(memory);
                }

                if (clock is not null)
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton(clock);
                }

                if (!manual)
                {
                    services.AddHostedService<SwarmSupervisor>();
                    services.AddHostedService<SwarmHubEventRelay>();
                }

                if (runner is not null)
                {
                    services.RemoveAll<IInvocationRunner>();
                    services.AddSingleton(runner);
                }

                configure?.Invoke(services);
            }, configuration: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["WorkSessions:Enabled"] = enableReleases.HasValue ? "true" : "false",
                ["Swarms:AllowReasoningSummaries"] = allowSummaries ? "true" : "false"
            },
            dataRoot: dataRoot, gatewayOptions: new FakeOpenAiGatewayOptions
            {
                AllowUnlistedModels = true,
                DefaultCompletionText = "A verified draft.",
                EmbeddingDimensions = peerRole == ModelRole.Embedding ? 768 : 384
            });
        foreach (var key in keys)
        {
            var role = key == peerKey ? peerRole : ModelRole.Chat;
            supervisor.GetRuntimeInfo(key, role).Returns(new LlamaServerRuntimeInfo
            {
                EffectiveContextTokens = 32768
            });
            var endpoint = new LlamaServerEndpoint
            {
                ModelName = key,
                Role = role,
                BaseAddress = host.Gateway.BaseAddress,
                ParallelSlots = wide ? 4 : 1,
                VerifiedSwarmPool = wide
            };
            supervisor.FindRunningEndpoint(key, role).Returns(endpoint);
            supervisor.IsGrantedProcessServing(endpoint).Returns(true);
            supervisor.EnsureRunningAsync(key, role, Arg.Any<CancellationToken>()).Returns(endpoint);
            supervisor.EnsureRunningAsync(key, role, Arg.Any<ModelResidencyIntent>(), Arg.Any<CancellationToken>()).Returns(endpoint);
            supervisor.TryAcquireInferenceLease(key, role)
                      .Returns(_ => LlamaServerLeaseAcquisition.Granted(Substitute.For<ILlamaServerInferenceLease>(), endpoint));
            supervisor.TryAcquireInferenceLease(key, role, Arg.Any<ModelResidencyIntent>())
                      .Returns(_ => LlamaServerLeaseAcquisition.Granted(Substitute.For<ILlamaServerInferenceLease>(), endpoint));
        }

        return host;
    }

    internal static Task<AgentDefinitionRecord> AddAgentAsync(IServiceProvider services) =>
        services.GetRequiredService<IAgentDefinitionStore>().AddAsync(Agent(), Token);

    internal static AgentDefinitionInput Agent() =>
        new()
        {
            Name = "Participant",
            Description = null,
            ModelProfile = null,
            Kind = AgentDefinitionKind.Single,
            Instructions = "Write concise text.",
            ReasoningEffort = "none",
            AllowedToolNames = ["ask_user"],
            ToolApprovals = new Dictionary<string, bool>(StringComparer.Ordinal),
            OrchestrationTopologyJson = null
        };

    internal static SwarmSetup Setup(Guid definitionId, string model = Model, bool forwardReference = false, string? effort = null, string? reviewerModel = null) =>
        new()
        {
            Title = "Shared drafts",
            Assignment = "Prepare a short field guide.",
            Model = model,
            OperationId = Guid.NewGuid(),
            Participants =
            [
                new SwarmRosterEntry
                {
                    DefinitionId = definitionId,
                    Label = "Author",
                    Objective = "Draft a paragraph.",
                    ReadFrom = forwardReference ? [1] : [],
                    ReasoningEffort = effort
                },
                new SwarmRosterEntry
                {
                    DefinitionId = definitionId,
                    Label = "Reviewer",
                    Model = reviewerModel,
                    Objective = "Review the paragraph.",
                    ReadFrom = [0]
                },
                new SwarmRosterEntry
                {
                    DefinitionId = definitionId,
                    Label = "Editor",
                    Objective = "Revise the paragraph.",
                    ReadFrom = [0, 1]
                }
            ]
        };

    internal static SwarmCommand Invite(SwarmParticipant parent, long version, string label, Guid? task = null, int? definitionVersion = null,
        string objective = "Check spelling", SwarmBudget? budget = null) =>
        new()
        {
            OperationId = Guid.NewGuid(),
            ExpectedVersion = version,
            Action = "Invite",
            TaskId = task,
            Invite = new SwarmRosterEntry
            {
                DefinitionId = parent.DefinitionId,
                DefinitionVersion = definitionVersion ?? parent.DefinitionVersion,
                Label = label,
                Budget = budget,
                Objective = objective,
                Model = parent.Model,
                ReasoningEffort = parent.ReasoningEffort
            }
        };

    internal static SwarmCommand Command(string action, long version, Guid? recipient = null, string? text = null, Guid? sender = null) =>
        new()
        {
            OperationId = Guid.NewGuid(),
            Action = action,
            ExpectedVersion = version,
            ParticipantId = recipient,
            SenderId = sender,
            Text = text
        };

    internal readonly record struct CompletedGroup(SwarmService Service, SwarmTurns Turns, SwarmDetail Detail);

    internal static async Task<CompletedGroup> CompletedAsync(IServiceProvider services, Guid owner)
    {
        var service = services.GetRequiredService<SwarmService>();
        var turns = services.GetRequiredService<SwarmTurns>();
        var definition = await AddAgentAsync(services);
        var id = (await service.CreateAsync(owner, Setup(definition.Id), Token)).WorkspaceId;
        _ = await service.CommandAsync(owner, id, Command("Resume", 1), Token);
        for (var index = 0; index < 3; index++)
        {
            var next = AssertEx.NotNull(await turns.ClaimAsync(Token));
            _ = await turns.StartAsync(next, Token);
            await turns.PublishAsync(next, Answer("completed draft"), Token);
        }

        return new CompletedGroup(service, turns, await service.GetAsync(owner, id, Token));
    }

    internal static SwarmAnswer Answer(string content) =>
        new()
        {
            Content = content,
            InputTokens = 32,
            OutputTokens = 8,
            FirstFragmentMs = 5
        };

    internal static void HoldRunningTurns(IInvocationRunner runner, IWorkerEventDispatcher dispatcher, TaskCompletionSource release)
    {
        _ = runner.RunAsync(Arg.Any<InvocationExecutionContext>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var token = call.ArgAt<CancellationToken>(1);
            var execution = call.ArgAt<InvocationExecutionContext>(0);
            var invocation = execution.Package.InvocationId;
            var decision = await AssertEx.NotNull(execution.GenerationAdmissionPolicy).EvaluateAsync(new InvocationGenerationAdmissionContext
            {
                InvocationId = invocation,
                RequestedContextTokens = 32768,
                EffectiveContextTokens = 32768,
                ModelId = Model
            }, token);
            AssertEx.True(decision.IsAllowed);
            await dispatcher.ReportInvocationStreamChunkAsync(invocation, invocation.ToString("N"));
            await release.Task.WaitAsync(token);
            await dispatcher.ReportInvocationCompletedAsync(invocation, 10, 4);
        });
    }

    internal static async Task<SwarmDetail> SettledAsync(SwarmService service, Guid owner, Guid id)
    {
        SwarmDetail? detail = null;
        await AssertEx.EventuallyAsync(async () =>
        {
            detail = await service.GetAsync(owner, id, Token);
            return detail.State.Status != "Running";
        }, TestBudgets.Contended);
        return AssertEx.NotNull(detail);
    }

    internal static SwarmCommand Run(long version, SwarmRunLimits limits) =>
        new()
        {
            OperationId = Guid.NewGuid(),
            ExpectedVersion = version,
            Action = "RunRounds",
            Limits = limits
        };

    internal static SwarmCommand Plan(string action, long version, SwarmRoundPlan plan) =>
        new()
        {
            OperationId = Guid.NewGuid(),
            ExpectedVersion = version,
            Action = action,
            Plan = plan
        };

    internal static void TwoSwarmSlots(IServiceCollection services)
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        dispatcher.SwarmSlots(Key).Returns(new SwarmSlotUsage(1, 2));
        services.AddSingleton(dispatcher);
    }

    internal static async Task<SwarmAttempt> OccupySlotAsync(IServiceProvider services, Guid owner)
    {
        var (service, turns, detail) = await SingleAsync(services, owner);
        _ = await service.CommandAsync(owner, detail.WorkspaceId, Command("Resume", detail.Version), Token);
        var active = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(active, Token);
        return active;
    }

    internal static async Task<CompletedGroup> SingleAsync(IServiceProvider services, Guid owner, SwarmBudget? budget = null)
    {
        var service = services.GetRequiredService<SwarmService>();
        var definition = await AddAgentAsync(services);
        var setup = new SwarmSetup
        {
            OperationId = Guid.NewGuid(),
            Title = "Session",
            Model = Model,
            ContinueRounds = true,
            Budget = budget,
            Assignment = "Check changes.",
            Participants = [Setup(definition.Id).Participants[0]]
        };
        var id = (await service.CreateAsync(owner, setup, Token)).WorkspaceId;
        return new CompletedGroup(service, services.GetRequiredService<SwarmTurns>(), await service.GetAsync(owner, id, Token));
    }

    internal static SwarmAnswer Fold(string content, string? finish = "stop") =>
        new()
        {
            Content = content,
            FinishReason = finish,
            InputTokens = 52,
            OutputTokens = 9,
            FirstFragmentMs = 3
        };

    internal static SwarmSourceRequest Paste(string text) =>
        new()
        {
            Kind = "Paste",
            Name = "Input",
            Text = text
        };

    internal static SwarmCommand Source(long version, SwarmSourceRequest source, string action = "AddSource") =>
        new()
        {
            Action = action,
            ExpectedVersion = version,
            OperationId = Guid.NewGuid(),
            Source = source
        };

    internal static SwarmCommand Share(long version, Guid id, Guid[] members, string mode = "Full", int? start = null, int? end = null) =>
        Source(version, new SwarmSourceRequest
        {
            Kind = "Access",
            SourceId = id,
            Mode = mode,
            Audience = members,
            Start = start,
            End = end
        }, "ShareSource");

    internal static SwarmCommand Remove(long version, Guid id) =>
        Source(version, new SwarmSourceRequest
        {
            Kind = "Access",
            SourceId = id
        }, "RemoveSource");
}
