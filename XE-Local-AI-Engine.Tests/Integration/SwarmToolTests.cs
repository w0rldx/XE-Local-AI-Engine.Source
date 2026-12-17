namespace XE_Local_AI_Engine.Tests.Integration;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Core.Exceptions;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Swarms.V1;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Swarms;
using XE_Local_AI_Engine.Tests.Testing;
using static SwarmTestSupport;

[Category(TestCategories.Integration)]
public sealed class SwarmToolTests
{
    private const string Calculate = "Calculate";
    private const string Arguments = """{"expression":"6*7"}""";

    [Test]
    public async Task AutomaticRounds_RequireLocalAssignmentsEvenAfterOneUseApproval()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var group = await CreateAsync(scope.ServiceProvider);
        var detail = await group.ReadAsync();
        var enabled = await group.SendAsync(Command("EnableRounds", detail.Version));
        var proposed = await group.SendAsync(Propose(detail.State.Tasks[0].Id, enabled, Calculate, Arguments));
        var effect = (await group.ReadAsync()).State.Effects.Single();
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => group.SendAsync(Run(proposed, new SwarmRunLimits
        {
            Mode = "Open"
        })));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => group.SendAsync(Command("EndRound", proposed)));
        var approved = await group.SendAsync(Decision(effect, proposed));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => group.SendAsync(Run(approved, new SwarmRunLimits
        {
            Mode = "Limited",
            Attempts = "1"
        })));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => group.SendAsync(Command("EndRound", approved)));
        AssertEx.Null(await group.Turns.ClaimAsync(Token));
        AssertEx.Equal("Approved", (await group.ReadAsync()).State.Effects.Single().Status);
    }

    [Test]
    public async Task PrivateApproval_ExecutesOneOfferedBuiltinWithoutAnInferenceOrPublicApproval()
    {
        await using var host = await StartAsync(manual: true, enableReleases: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var group = await CreateAsync(services);
        var detail = await group.ReadAsync();
        var task = detail.State.Tasks[0];
        AssertEx.Equal(Calculate, detail.ToolOffers.Single(item => item.ParticipantId == task.ParticipantId).Name);
        var proposal = Propose(task.Id, detail.Version, Calculate, Arguments);
        var version = await group.SendAsync(proposal);
        var effect = (await group.ReadAsync()).State.Effects.Single();
        AssertEx.Equal("Proposed", effect.Status);
        AssertEx.Equal("Local", effect.Destination);
        AssertEx.Equal(Arguments, effect.Request.ArgumentsJson);
        using var client = host.Factory.CreateClient();
        using var chat = await host.SendAsync(client, HttpMethod.Post, $"/{LocalApiRoutes.Prefix}/{LocalApiRoutes.LocalChat.ResolveApproval}",
            JsonContent.Create(new
            {
                requestId = effect.Id.ToString("D"),
                approved = true
            }));
        AssertEx.Equal(HttpStatusCode.OK, chat.StatusCode);
        AssertEx.Null(await group.Turns.ClaimAsync(Token));
        AssertEx.Equal("Proposed", (await group.ReadAsync()).State.Effects.Single().Status);
        var approval = Decision(effect, version);
        using var sibling = await host.SendAsync(client, HttpMethod.Post, $"{Root}/{group.Id}/commands",
            JsonContent.Create(new SwarmCommandRequest
            {
                Command = approval
            }));
        AssertEx.Equal(HttpStatusCode.NotFound, sibling.StatusCode);
        AssertEx.Equal("Proposed", (await group.ReadAsync()).State.Effects.Single().Status);
        var approved = await group.SendAsync(approval);
        AssertEx.Equal(approved, await group.SendAsync(approval));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => group.SendAsync(Decision(effect, approved)));
        _ = await group.SendAsync(Command("Resume", approved));
        var attempt = AssertEx.NotNull(await group.Turns.ClaimAsync(Token));
        AssertEx.Equal(effect.Id, attempt.InvocationId);
        AssertEx.Equal(Calculate, attempt.ToolName);
        var answer = await services.GetRequiredService<SwarmTurnRunner>().RunAsync(attempt, Token);
        AssertEx.Contains(answer.Content, "42");
        AssertEx.Equal("Tool", answer.Timing?.Admission);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => group.Turns.ClaimToolAsync(attempt, Token));
        await group.Turns.PublishAsync(attempt, answer, Token);
        var state = (await group.ReadAsync()).State;
        AssertEx.Equal("Completed", state.Effects.Single().Status);
        AssertEx.Equal("Ready", state.Tasks[1].Status);
        AssertEx.Equal(answer.Content, (await group.Service.ReadArtifactAsync(group.Owner, group.Id, AssertEx.NotNull(state.Tasks[0].Result).Id, Token)).Content);
        AssertEx.Empty(host.ChatRequests());
    }

    [Test]
    public async Task InvalidOrUnavailableCalls_NeverEnterTheApprovalQueue()
    {
        await using var host = await StartAsync(manual: true, enableReleases: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var group = await CreateAsync(scope.ServiceProvider);
        var detail = await group.ReadAsync();
        var id = detail.State.Tasks[0].Id;
        foreach (var json in new string?[]
                 {
                     null,
                     "{}",
                     "[]",
                     "false",
                     """{"expression":4}""",
                     """{"expression":"4","path":"."}""",
                     """{"expression":"4","expression":"5"}""",
                     """{"expression":{"value":4}}""",
                     new string('a', 4097)
                 })
        {
            _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => group.SendAsync(Propose(id, detail.Version, Calculate, json)));
        }

        foreach (var name in new[]
                 {
                     "GetCurrentTime",
                     "ask_user",
                     "run_python",
                     "run_in_agent_home",
                     "custom",
                     "calculate"
                 })
        {
            _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => group.SendAsync(Propose(id, detail.Version, name, "{}")));
        }

        AssertEx.Empty((await group.ReadAsync()).State.Effects);
        AssertEx.Empty(host.ChatRequests());
    }

    [Test]
    public async Task RoundInputFromAnotherParticipant_IsRejectedBeforeOfferingApproval()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var group = await CreateAsync(scope.ServiceProvider);
        var enabled = await group.SendAsync(Command("EnableRounds", 1));
        _ = await group.SendAsync(Command("Resume", enabled));
        var author = AssertEx.NotNull(await group.Turns.ClaimAsync(Token));
        _ = await group.Turns.StartAsync(author, Token);
        await group.Turns.PublishAsync(author, Answer(Arguments), Token);
        var detail = await group.ReadAsync();
        var paused = await group.SendAsync(Command("Pause", detail.Version));
        var reader = detail.State.Tasks[1];
        AssertEx.Equal("Ready", reader.Status);
        AssertEx.Equal(author.TaskId, reader.InputTaskIds.Single());
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => group.SendAsync(Propose(reader.Id, paused, Calculate, null)));
        var unchanged = await group.ReadAsync();
        AssertEx.Empty(unchanged.State.Effects);
        AssertEx.Equal(paused, unchanged.Version);
        AssertEx.Equal(1L, unchanged.State.Session?.Attempts);
    }

    [Test]
    public async Task AgentProposedArguments_PinOneRevisionAndCannotBeReplacedAfterApproval()
    {
        await using var host = await StartAsync(manual: true, enableReleases: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var group = await CreateAsync(scope.ServiceProvider);
        _ = await group.SendAsync(Command("Resume", 1));
        var author = AssertEx.NotNull(await group.Turns.ClaimAsync(Token));
        _ = await group.Turns.StartAsync(author, Token);
        await group.Turns.PublishAsync(author, Answer(Arguments), Token);
        var detail = await group.ReadAsync();
        var paused = await group.SendAsync(Command("Pause", detail.Version));
        var task = detail.State.Tasks[1];
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => group.SendAsync(Propose(task.Id, paused, Calculate, Arguments)));
        var version = await group.SendAsync(Propose(task.Id, paused, Calculate, null));
        var effect = (await group.ReadAsync()).State.Effects.Single();
        AssertEx.Null(effect.Request.ArgumentsJson);
        AssertEx.Equal(AssertEx.NotNull(detail.State.Tasks[0].Result).Id, effect.Lineage.Single());
        var approved = await group.SendAsync(Decision(effect, version));
        _ = await group.SendAsync(Command("Resume", approved));
        var attempt = AssertEx.NotNull(await group.Turns.ClaimAsync(Token));
        _ = await group.Turns.StartAsync(attempt, Token);
        AssertEx.Equal(Arguments, await group.Turns.ClaimToolAsync(attempt, Token));
        await group.Turns.RecoverAsync(Token);
        var recovered = await group.ReadAsync();
        AssertEx.Equal("Indeterminate", recovered.State.Effects.Single().Status);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => group.Turns.PublishAsync(attempt, Answer("forged"), Token));
        AssertEx.Null(await group.Turns.ClaimAsync(Token));
    }

    [Test]
    [Category(TestCategories.ExternalInfra)]
    public async Task ApprovedCompute_UsesTheRealBoundedSandboxAndRechecksWithdrawalAtDispatch()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("XE_COMPUTE_LIVE") != "1")
        {
            throw new SkipTestException("Set XE_COMPUTE_LIVE=1 on a Linux host with the isolated compute runtime.");
        }

        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var settings = services.GetRequiredService<INodeSettingsStore>();
        var runner = services.GetRequiredService<SwarmTurnRunner>();
        foreach (var withdraw in new[]
                 {
                     false,
                     true
                 })
        {
            var group = await CreateAsync(services);
            _ = await settings.UpdateAsync(value => value with
            {
                ComputeEnabled = true
            }, Token);
            var detail = await group.ReadAsync();
            var task = detail.State.Tasks[0];
            AssertEx.True(detail.ToolOffers.Any(item => item.ParticipantId == task.ParticipantId && item.Name == "run_python"),
                "Live compute requires isolation, enforced ceilings, a network policy and command cancellation.");
            var proposed = await group.SendAsync(Propose(task.Id, detail.Version, "run_python", """{"code":"print(6 * 7)"}"""));
            var effect = (await group.ReadAsync()).State.Effects.Single();
            var approved = await group.SendAsync(Decision(effect, proposed));
            _ = await group.SendAsync(Command("Resume", approved));
            var attempt = AssertEx.NotNull(await group.Turns.ClaimAsync(Token));
            if (withdraw)
            {
                _ = await settings.UpdateAsync(value => value with
                {
                    ComputeEnabled = false
                }, Token);
                _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => runner.RunAsync(attempt, Token));
                await group.Turns.FailAsync(attempt, "Refused", Token);
                var blocked = await group.ReadAsync();
                AssertEx.Equal("Refused", blocked.State.Effects.Single().Status);
                AssertEx.Null(blocked.State.Tasks[0].Result);
            }
            else
            {
                var answer = await runner.RunAsync(attempt, Token);
                using var result = JsonDocument.Parse(answer.Content);
                AssertEx.Equal(0, result.RootElement.GetProperty("ExitCode").GetInt32());
                AssertEx.Equal("42", result.RootElement.GetProperty("StandardOutput").GetString()?.Trim());
                await group.Turns.PublishAsync(attempt, answer, Token);
                var completed = await group.ReadAsync();
                AssertEx.Equal("Completed", completed.State.Effects.Single().Status);
                _ = await group.SendAsync(Command("Pause", completed.Version));
            }
        }

        AssertEx.Empty(host.ChatRequests());
    }

    private static async Task<Group> CreateAsync(IServiceProvider services)
    {
        var owner = Guid.NewGuid();
        var service = services.GetRequiredService<SwarmService>();
        var definition = await services.GetRequiredService<IAgentDefinitionStore>().AddAsync(Agent() with
        {
            AllowedToolNames = [Calculate, "run_python"]
        }, Token);
        _ = await services.GetRequiredService<INodeSettingsStore>().UpdateAsync(settings => settings with
        {
            ToolCapableModels = [Model]
        }, Token);
        var id = (await service.CreateAsync(owner, Setup(definition.Id), Token)).WorkspaceId;
        return new Group(owner, id, service, services.GetRequiredService<SwarmTurns>());
    }

    private readonly record struct Group(Guid Owner, Guid Id, SwarmService Service, SwarmTurns Turns)
    {
        internal Task<SwarmDetail> ReadAsync() =>
            Service.GetAsync(Owner, Id, Token);

        internal async Task<long> SendAsync(SwarmCommand command) =>
            (await Service.CommandAsync(Owner, Id, command, Token)).Sequence;
    }

    private static SwarmCommand Propose(Guid task, long version, string target, string? arguments) =>
        new()
        {
            OperationId = Guid.NewGuid(),
            ExpectedVersion = version,
            Action = "Propose",
            Proposal = new SwarmProposal
            {
                TaskId = task,
                Kind = "Tool",
                Target = target,
                ArgumentsJson = arguments
            }
        };

    private static SwarmCommand Decision(SwarmEffect effect, long version) =>
        new()
        {
            OperationId = Guid.NewGuid(),
            ExpectedVersion = version,
            Action = "ApproveAction",
            Decision = new SwarmDecision
            {
                EffectId = effect.Id,
                Digest = effect.Digest
            }
        };
}
