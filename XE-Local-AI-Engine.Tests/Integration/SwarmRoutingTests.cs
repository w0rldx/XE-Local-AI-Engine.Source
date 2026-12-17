namespace XE_Local_AI_Engine.Tests.Integration;

using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TUnit.Core.Enums;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Swarms;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Testing.FakeOpenAiGateway;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Vllm;
using static SwarmTestSupport;

[Category(TestCategories.Integration)]
public sealed class SwarmRoutingTests
{
    [Test]
    public async Task RepeatedDefinition_BindsDistinctInstalledModels_WithoutSendingAReviewerNoteToTheAuthor()
    {
        const string other = "review:Q4_K_M";
        var reviewerModel = RuntimeModelId.Format(RuntimeIds.LlamaCpp, other);
        await using var host = await StartAsync(peerKey: other);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SwarmService>();
        var definition = await AddAgentAsync(scope.ServiceProvider);
        var owner = Guid.NewGuid();
        var id = (await service.CreateAsync(owner, Setup(definition.Id, reviewerModel: reviewerModel), Token)).WorkspaceId;
        var members = (await service.GetAsync(owner, id, Token)).State.Participants;
        AssertEx.Equal(Model, members[0].Model);
        AssertEx.Equal(reviewerModel, members[1].Model);
        var sent = await service.CommandAsync(owner, id, Command("Steer", 1, members[1].Id, "only-reviewer"), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", sent.Sequence), Token);
        var completed = await SettledAsync(service, owner, id);
        AssertEx.Equal("Completed", completed.State.Status, completed.State.Reason);
        var requests = host.ChatRequests();
        AssertEx.True(requests.Select(item => item.Model).SequenceEqual(new[]
        {
            Key,
            other,
            Key
        }));
        AssertEx.Contains(requests[1].Body, "only-reviewer");
        AssertEx.False(AssertEx.NotNull(requests[0].Body).Contains("only-reviewer", StringComparison.Ordinal));
        AssertEx.False(AssertEx.NotNull(requests[2].Body).Contains("only-reviewer", StringComparison.Ordinal));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Attempt_RechecksTheAuthorAndItsInputsButIgnoresAnUnrelatedIdleDefinition(bool changeSource)
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SwarmService>();
        var turns = scope.ServiceProvider.GetRequiredService<SwarmTurns>();
        var agents = scope.ServiceProvider.GetRequiredService<IAgentDefinitionStore>();
        var author = await AddAgentAsync(scope.ServiceProvider);
        var reviewer = await agents.AddAsync(Agent() with
        {
            Name = "Reviewer"
        }, Token);
        var owner = Guid.NewGuid();
        var setup = new SwarmSetup
        {
            OperationId = Guid.NewGuid(),
            Title = "Drafts",
            Assignment = "Check the text.",
            Model = Model,
            Participants =
            [
                new SwarmRosterEntry
                {
                    DefinitionId = author.Id,
                    Label = "Author",
                    Objective = "Draft."
                },
                new SwarmRosterEntry
                {
                    DefinitionId = reviewer.Id,
                    Label = "Reviewer",
                    Objective = "Review.",
                    ReadFrom = [0]
                }
            ]
        };
        var id = (await service.CreateAsync(owner, setup, Token)).WorkspaceId;
        _ = await service.CommandAsync(owner, id, Command("Resume", 1), Token);
        var first = AssertEx.NotNull(await turns.ClaimAsync(Token));
        host.Store.ClearReceivedCalls();
        if (!changeSource)
        {
            _ = await agents.UpdateAsync(reviewer.Id, Agent() with
            {
                Name = "Reviewer",
                Instructions = "Changed"
            }, Token);
        }

        _ = await turns.StartAsync(first, Token);
        await turns.PublishAsync(first, Answer("Draft"), Token);
        await host.Store.DidNotReceive().ListInstalledModelsAsync(Arg.Any<CancellationToken>());
        await host.Store.Received(2).ReadInstalledModelAsync(Key, Arg.Any<CancellationToken>());
        var second = AssertEx.NotNull(await turns.ClaimAsync(Token));
        if (changeSource)
        {
            _ = await turns.StartAsync(second, Token);
            var current = await turns.CurrentAsync(second, "Running", Token);
            var task = current.State.Tasks.Single(item => item.Id == second.TaskId);
            _ = await agents.UpdateAsync(author.Id, Agent() with
            {
                Instructions = "Changed"
            }, Token);

            _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => service.CommitAsync(current, "Published", Token, task));
            _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => turns.PublishAsync(second, Answer("Review"), Token));
        }
        else
        {
            _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => turns.StartAsync(second, Token));
        }

        var detail = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("Completed", detail.State.Tasks[0].Status);
        AssertEx.Null(detail.State.Tasks[1].Result);
    }

    [Test]
    [Arguments("auto")]
    [Arguments("minimal")]
    [Arguments("xhigh")]
    public async Task SavedAgent_WithUnsupportedLocalEffort_NamesTheAllowedValuesAndAcceptsAnOverride(string effort)
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var agents = scope.ServiceProvider.GetRequiredService<IAgentDefinitionStore>();
        var saved = await agents.AddAsync(Agent() with
        {
            ReasoningEffort = effort
        }, Token);
        var bindings = scope.ServiceProvider.GetRequiredService<SwarmBindings>();
        var entry = Setup(saved.Id).Participants[0];
        var error = await AssertEx.ThrowsAsync<SwarmValidationException>(() =>
            SwarmAssignments.BindAsync(entry, Model, [], bindings, Token));

        AssertEx.Contains(error.Message, "none, on, low, medium or high");
        var approved = await SwarmAssignments.BindAsync(Setup(saved.Id, effort: " Medium ").Participants[0], Model, [], bindings, Token);
        AssertEx.Equal("medium", approved.ReasoningEffort);
    }

    [Test]
    public async Task ReplacingContentUnderTheSameName_BlocksTheNextAttempt()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SwarmService>();
        var definition = await AddAgentAsync(scope.ServiceProvider);
        var owner = Guid.NewGuid();
        var id = (await service.CreateAsync(owner, Setup(definition.Id), Token)).WorkspaceId;
        var store = scope.ServiceProvider.GetRequiredService<IGgufModelStore>();
        var previous = AssertEx.NotNull(await store.ReadInstalledModelAsync(Key, Token));
        store.ReadInstalledModelAsync(Key, Arg.Any<CancellationToken>()).Returns(previous with
        {
            ModelContentFingerprint = "different"
        });
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => service.CommandAsync(owner, id, Command("Resume", 1), Token));
        AssertEx.Equal(0, (await service.GetAsync(owner, id, Token)).State.Attempts);
        AssertEx.Empty(host.ChatRequests());
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task VerifiedManagedModel_UsesOnlyTheBoundSocket_AndReleasesBothLeases()
    {
        using var root = new TempDirectory("xsw", root: "/tmp");
        var path = Path.Combine(root.Path, "test.sock");
        await using var socket = await FakeOpenAiGatewayServer.StartAsync(new FakeOpenAiGatewayOptions
        {
            UnixSocketPath = path,
            AllowUnlistedModels = true,
            DefaultCompletionText = "Managed review"
        });
        await using var vllm = await VllmCoordinatorHarness.CreateAsync(socketPath: path, verified: false);
        await using var host = await StartAsync(configure: services =>
        {
            services.AddSingleton(vllm.Store);
            services.AddSingleton(vllm.Coordinator);
            services.AddSingleton<IVllmRuntimeService>(vllm.Runtime.Service);
        });
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SwarmService>();
        var definition = await AddAgentAsync(scope.ServiceProvider);
        var owner = Guid.NewGuid();
        var key = VllmCoordinatorHarness.Entry.Id;
        var setup = Setup(definition.Id, reviewerModel: RuntimeModelId.Format(RuntimeIds.Vllm, key));
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => service.CreateAsync(owner, setup, Token));
        AssertEx.Empty(socket.RecordedRequests);
        await VllmCoordinatorHarness.VerifyAsync(vllm.Store, key);
        var id = (await service.CreateAsync(owner, setup, Token)).WorkspaceId;
        _ = await service.CommandAsync(owner, id, Command("Resume", 1), Token);
        var completed = await SettledAsync(service, owner, id);
        AssertEx.Equal("Completed", completed.State.Status, completed.State.Reason);
        var request = socket.RecordedRequests.Single();
        AssertEx.Equal(key, request.Model);
        AssertEx.False(request.Headers.ContainsKey("Authorization"));
        AssertEx.Equal(0, request.ToolCount);
        AssertEx.Equal(2, host.ChatRequests().Count);
        AssertEx.Equal(0, vllm.Coordinator.State.Leases);
        AssertEx.Equal(1, vllm.Supervisor.Starts.Count);
        AssertEx.Null(completed.State.Tasks[1].Timing!.Slot);
    }
}
