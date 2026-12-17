namespace XE_Local_AI_Engine.Tests.Integration;

using Microsoft.Extensions.DependencyInjection;
using XE_Local_AI_Engine.AI.Agent.DependencyInjection;
using XE_Local_AI_Engine.Client.Services.Swarms;
using XE_Local_AI_Engine.Tests.Testing;
using static SwarmTestSupport;

[Category(TestCategories.Integration)]
public sealed class SwarmBudgetTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Budget_ResolvesEachFieldAtClaim_AndKeepsLargeUtf8Answers(bool overRecipientLimit)
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var service = services.GetRequiredService<SwarmService>();
        var turns = services.GetRequiredService<SwarmTurns>();
        var runner = services.GetRequiredService<SwarmTurnRunner>();
        var definition = await AddAgentAsync(services);
        var owner = Guid.NewGuid();
        var setup = new SwarmSetup
        {
            OperationId = Guid.NewGuid(),
            Assignment = "Read the passage.",
            Title = "Notes",
            Model = Model,
            Budget = new SwarmBudget
            {
                TimeoutSeconds = 175
            },
            Participants =
            [
                new SwarmRosterEntry
                {
                    DefinitionId = definition.Id,
                    Label = "Analyst",
                    Objective = "Find details.",
                    Budget = new SwarmBudget
                    {
                        ContextTokens = 32768,
                        MaxOutputTokens = 4000,
                        TimeoutSeconds = 240
                    }
                },
                new SwarmRosterEntry
                {
                    DefinitionId = definition.Id,
                    Label = "Reviewer",
                    Objective = "Be concise."
                }
            ]
        };
        var id = (await service.CreateAsync(owner, setup, Token)).WorkspaceId;
        var analyst = (await service.GetAsync(owner, id, Token)).State.Participants[0].Id;
        var budget = new SwarmCommand
        {
            OperationId = Guid.NewGuid(),
            ExpectedVersion = 1,
            Action = "Budget",
            RoundBudget = new SwarmRoundBudget
            {
                Defaults = new SwarmBudget
                {
                    MaxOutputTokens = 128
                },
                Participants =
                [
                    new SwarmParticipantBudget
                    {
                        ParticipantId = analyst,
                        Budget = new SwarmBudget
                        {
                            MaxOutputTokens = 8192
                        }
                    }
                ]
            }
        };
        var updated = await service.CommandAsync(owner, id, budget, Token);
        AssertEx.True((await service.CommandAsync(owner, id, budget, Token)).Replayed);
        var reviewer = (await service.GetAsync(owner, id, Token)).State.Participants[1].Id;
        var grant = await service.CommandAsync(owner, id, Command("Grant", updated.Sequence, reviewer, sender: analyst), Token);
        var subscribed = await service.CommandAsync(owner, id, Command("Subscribe", grant.Sequence, reviewer, sender: analyst), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", subscribed.Sequence), Token);
        var first = AssertEx.NotNull(await turns.ClaimAsync(Token));
        var request = await runner.PackageAsync(first, Token);
        AssertEx.Equal(32768, request.SamplingOptions?.NumCtx);
        AssertEx.Equal(32768, first.InputTokenLimit);
        AssertEx.Equal(8192, request.SamplingOptions?.MaxOutputTokens);
        AssertEx.Equal(240, request.Timeouts.InvocationTimeoutSeconds);
        AssertEx.True(request.RequireCompleteContext);
        _ = await turns.StartAsync(first, Token);
        var answer = overRecipientLimit ? string.Concat(Enumerable.Repeat(" international", 5000)) : new string('界', 6000);
        await turns.PublishAsync(first, Answer(answer), Token);
        var revision = AssertEx.NotNull((await service.GetAsync(owner, id, Token)).State.Tasks[0].Result);
        AssertEx.Equal(answer, (await service.ReadArtifactAsync(owner, id, revision.Id, Token)).Content);
        var next = AssertEx.NotNull(await turns.ClaimAsync(Token));
        if (overRecipientLimit)
        {
            _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => runner.PackageAsync(next, Token));
            await turns.FailAsync(next, "TurnRejected", Token);
            var held = await service.GetAsync(owner, id, Token);
            AssertEx.Equal(0L, held.State.Subscriptions.Single().AcknowledgedThrough);
            AssertEx.Equal(1, SwarmTopics.Unread(held.State, reviewer, held.Version, 0).Count);
        }
        else
        {
            var second = await runner.PackageAsync(next, Token);
            AssertEx.True(second.ConversationContext[^1].Content.Contains(answer, StringComparison.Ordinal));
            AssertEx.Equal(128, second.SamplingOptions?.MaxOutputTokens);
            AssertEx.Equal(175, second.Timeouts.InvocationTimeoutSeconds);
            _ = await turns.StartAsync(next, Token);
            await turns.PublishAsync(next, Answer("Checked"), Token);
            AssertEx.True((await service.GetAsync(owner, id, Token)).State.Subscriptions.Single().AcknowledgedThrough > 0);
        }
    }

    [Test]
    [Arguments("Document")]
    [Arguments("Compact")]
    [Arguments("History")]
    public async Task ModelDefault_AllowsLongInputsWithinTheMeasuredWindow(string input)
    {
        // The gateway host replaces IChatClient. Restore the production budget guard for this boundary.
        await using var host = await StartAsync(manual: true, configure: services => services.DecorateChatClientPipeline());
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var largeAnswer = input != "Document";
        var budget = largeAnswer
            ? new SwarmBudget
            {
                MaxOutputTokens = 20_000
            }
            : null;
        var (service, turns, detail) = await SingleAsync(scope.ServiceProvider, owner, budget);
        var member = detail.State.Participants.Single().Id;
        var id = detail.WorkspaceId;
        var text = string.Concat(Enumerable.Repeat("a short line", 6000));
        _ = await service.CommandAsync(owner, id, Command("Resume", detail.Version), Token);
        var first = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(first, Token);
        await turns.PublishAsync(first, new SwarmAnswer
        {
            Content = largeAnswer ? text : "Short",
            InputTokens = 32,
            OutputTokens = largeAnswer ? 18_000 : 2,
            FirstFragmentMs = 5,
            Timing = new SwarmTiming
            {
                ContextTokens = 32_768
            }
        }, Token);
        var done = await service.GetAsync(owner, id, Token);
        if (input == "Compact")
        {
            _ = await service.CommandAsync(owner, id, Command("Compact", done.Version, member), Token);
        }
        else if (input == "History")
        {
            var plan = new SwarmRoundPlan
            {
                Roles =
                [
                    new SwarmRole
                    {
                        ParticipantId = member,
                        Compaction = "Off",
                        Instruction = "Review."
                    }
                ]
            };
            var next = await service.CommandAsync(owner, id, Plan("NextRound", done.Version, plan), Token);
            var limited = await service.CommandAsync(owner, id, Window(next.Sequence, null), Token);
            _ = await service.CommandAsync(owner, id, Command("Resume", limited.Sequence), Token);
        }
        else
        {
            _ = await service.CommandAsync(owner, id, Source(done.Version, Paste(text)), Token);
            var saved = await service.GetAsync(owner, id, Token);
            var document = AssertEx.NotNull(saved.State.Session).Sources.Single().Id;
            var shared = await service.CommandAsync(owner, id, Share(saved.Version, document, [member]), Token);
            var plan = new SwarmRoundPlan
            {
                Roles =
                [
                    new SwarmRole
                    {
                        ParticipantId = member,
                        Independent = true,
                        Instruction = "Read.",
                        Sources = [document]
                    }
                ]
            };
            var next = await service.CommandAsync(owner, id, Plan("NextRound", shared.Sequence, plan), Token);
            var limited = await service.CommandAsync(owner, id, Window(next.Sequence, 8192), Token);
            _ = await service.CommandAsync(owner, id, Command("Resume", limited.Sequence), Token);
            AssertEx.Null(await turns.ClaimAsync(Token));
            var held = await service.GetAsync(owner, id, Token);
            AssertEx.Equal("ContextTooSmall", held.State.Reason);
            AssertEx.Empty(host.ChatRequests());
            var cleared = await service.CommandAsync(owner, id, Window(held.Version, null), Token);
            _ = await service.CommandAsync(owner, id, Command("Resume", cleared.Sequence), Token);
        }

        var attempt = AssertEx.NotNull(await turns.ClaimAsync(Token));
        var answer = await scope.ServiceProvider.GetRequiredService<SwarmTurnRunner>().RunAsync(attempt, Token);
        AssertEx.Equal(32_768, answer.Timing?.ContextTokens);
        AssertEx.Contains(host.ChatRequests().Single().Body, text);

        static SwarmCommand Window(long version, int? size) =>
            new()
            {
                OperationId = Guid.NewGuid(),
                ExpectedVersion = version,
                Action = "Budget",
                RoundBudget = new SwarmRoundBudget
                {
                    Defaults = new SwarmBudget
                    {
                        ContextTokens = size,
                        MaxOutputTokens = 2048
                    }
                }
            };
    }

    [Test]
    public async Task NextRound_ClearingAnOverrideRestoresInputSpaceForDocuments()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await SingleAsync(scope.ServiceProvider, owner);
        var member = detail.State.Participants.Single().Id;
        var id = detail.WorkspaceId;
        var budget = await service.CommandAsync(owner, id, new SwarmCommand
        {
            OperationId = Guid.NewGuid(),
            ExpectedVersion = detail.Version,
            Action = "Budget",
            RoundBudget = new SwarmRoundBudget
            {
                Defaults = new SwarmBudget
                {
                    ContextTokens = 2048,
                    MaxOutputTokens = 128
                }
            }
        }, Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", budget.Sequence), Token);
        var shortTurn = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(shortTurn, Token);
        await turns.PublishAsync(shortTurn, new SwarmAnswer
        {
            Content = "Short",
            InputTokens = 32,
            OutputTokens = 2,
            FirstFragmentMs = 5,
            Timing = new SwarmTiming
            {
                ContextTokens = 2048
            }
        }, Token);
        var done = await service.GetAsync(owner, id, Token);
        _ = await service.CommandAsync(owner, id, Source(done.Version, Paste("Meeting on Monday")), Token);
        var saved = await service.GetAsync(owner, id, Token);
        var document = AssertEx.NotNull(saved.State.Session).Sources.Single().Id;
        var shared = await service.CommandAsync(owner, id, Share(saved.Version, document, [member]), Token);
        var plan = new SwarmRoundPlan
        {
            Roles =
            [
                new SwarmRole
                {
                    ParticipantId = member,
                    Independent = true,
                    Instruction = "Find dates.",
                    Sources = [document]
                }
            ]
        };
        var next = await service.CommandAsync(owner, id, Plan("NextRound", shared.Sequence, plan), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", next.Sequence), Token);
        var reader = AssertEx.NotNull(await turns.ClaimAsync(Token));
        var request = await scope.ServiceProvider.GetRequiredService<SwarmTurnRunner>().PackageAsync(reader, Token);
        AssertEx.Null(request.SamplingOptions?.NumCtx);
        AssertEx.Equal(2048, request.SamplingOptions?.MaxOutputTokens);
        AssertEx.True(request.ConversationContext.Single().Content.Contains("Meeting on Monday", StringComparison.Ordinal));
    }

    [Test]
    public async Task Invite_ValidatesThePermanentBudgetEvenDuringALargerRound()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await SingleAsync(scope.ServiceProvider, owner, new SwarmBudget
        {
            ContextTokens = 4096
        });
        var id = detail.WorkspaceId;
        var parent = detail.State.Participants.Single();
        var changed = await service.CommandAsync(owner, id, new SwarmCommand
        {
            OperationId = Guid.NewGuid(),
            ExpectedVersion = detail.Version,
            Action = "Budget",
            RoundBudget = new SwarmRoundBudget
            {
                Defaults = new SwarmBudget
                {
                    ContextTokens = 8192
                }
            }
        }, Token);
        var invalid = Invite(parent, changed.Sequence, "Guest", budget: new SwarmBudget
        {
            MaxOutputTokens = 4096
        });
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => service.CommandAsync(owner, id, invalid, Token));
        var valid = Invite(parent, changed.Sequence, "Guest", budget: new SwarmBudget
        {
            MaxOutputTokens = 1024
        });
        var invited = await service.CommandAsync(owner, id, valid, Token);
        var guest = (await service.GetAsync(owner, id, Token)).State.Participants[^1];
        var ended = await service.CommandAsync(owner, id, Command("EndRound", invited.Sequence), Token);
        var plan = new SwarmRoundPlan
        {
            Roles =
            [
                new SwarmRole
                {
                    ParticipantId = guest.Id,
                    Instruction = "Read."
                }
            ]
        };
        var next = await service.CommandAsync(owner, id, Plan("NextRound", ended.Sequence, plan), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", next.Sequence), Token);
        var turn = AssertEx.NotNull(await turns.ClaimAsync(Token));
        var request = await scope.ServiceProvider.GetRequiredService<SwarmTurnRunner>().PackageAsync(turn, Token);
        AssertEx.Equal(4096, request.SamplingOptions?.NumCtx);
        AssertEx.Equal(1024, request.SamplingOptions?.MaxOutputTokens);
    }

    [Test]
    public async Task RetiringAGuest_DropsOnlyTheirOverrideAndPermitsAReplacement()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, _, detail) = await SingleAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var parent = detail.State.Participants.Single();
        var invite = await service.CommandAsync(owner, id, Invite(parent, detail.Version, "Guest"), Token);
        var guest = (await service.GetAsync(owner, id, Token)).State.Participants[^1];
        var budget = new SwarmBudget
        {
            MaxOutputTokens = 1024
        };
        var changed = await service.CommandAsync(owner, id, new SwarmCommand
        {
            OperationId = Guid.NewGuid(),
            ExpectedVersion = invite.Sequence,
            Action = "Budget",
            RoundBudget = new SwarmRoundBudget
            {
                Defaults = new SwarmBudget
                {
                    ContextTokens = 8192
                },
                Participants =
                [
                    new SwarmParticipantBudget
                    {
                        ParticipantId = parent.Id,
                        Budget = budget
                    },
                    new SwarmParticipantBudget
                    {
                        ParticipantId = guest.Id,
                        Budget = budget
                    }
                ]
            }
        }, Token);
        var retired = await service.CommandAsync(owner, id, Command("Retire", changed.Sequence, guest.Id), Token);
        _ = await service.CommandAsync(owner, id, Invite(parent, retired.Sequence, "Replacement"), Token);
        var saved = AssertEx.NotNull((await service.GetAsync(owner, id, Token)).State.RoundBudget);
        AssertEx.Equal(8192, saved.Defaults?.ContextTokens);
        AssertEx.Equal(parent.Id, saved.Participants.Single().ParticipantId);
    }

    [Test]
    public async Task Budget_RejectsInvalidLimitsAndActiveEdits_WithoutConsumingOperations()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SwarmService>();
        var definition = await AddAgentAsync(scope.ServiceProvider);
        var owner = Guid.NewGuid();
        var id = (await service.CreateAsync(owner, Setup(definition.Id), Token)).WorkspaceId;
        foreach (var invalid in new[]
                 {
                     new SwarmBudget
                     {
                         TimeoutSeconds = 0
                     },
                     new SwarmBudget
                     {
                         MaxOutputTokens = -1
                     },
                     new SwarmBudget
                     {
                         ContextTokens = 512,
                         MaxOutputTokens = 50
                     },
                     new SwarmBudget
                     {
                         ContextTokens = 4096,
                         MaxOutputTokens = 4096
                     }
                 })
        {
            _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => service.CommandAsync(owner, id, Change(invalid, 1), Token));
        }

        _ = await service.CommandAsync(owner, id, Command("Resume", 1), Token);
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => service.CommandAsync(owner, id, Change(new SwarmBudget(), 2), Token));

        static SwarmCommand Change(SwarmBudget value, long version) =>
            new()
            {
                OperationId = Guid.NewGuid(),
                ExpectedVersion = version,
                Action = "Budget",
                RoundBudget = new SwarmRoundBudget
                {
                    Defaults = value
                }
            };
    }
}
