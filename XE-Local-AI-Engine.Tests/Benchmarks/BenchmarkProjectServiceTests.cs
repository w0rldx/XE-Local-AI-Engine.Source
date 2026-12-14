namespace XE_Local_AI_Engine.Tests.Benchmarks;

using System.Text;
using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Benchmarks;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Tests.Testing;

[Category(TestCategories.Unit)]
public sealed class BenchmarkProjectServiceTests
{
    private static readonly Guid ProjectId = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid RevisionId = new("22222222-2222-2222-2222-222222222222");

    [Test]
    public async Task Create_PreservesExactTaskPayload()
    {
        var context = new ServiceContext();

        _ = await context.Service.CreateAsync(new BenchmarkProjectDraft
        {
            Id = ProjectId,
            Name = "Benchmark",
            CoreTask = "  exact task  ",
            ContextTokens = 4096,
            AgentDefinitionId = context.AgentId
        });

        AssertEx.Equal("  exact task  ", BenchmarkProjectService.DecodeCoreTask(AssertEx.NotNull(context.CreatedInput).CoreTaskJson.Span));

        // Item 0 rides the SAME store call as the project, so a project never exists without a question to ask and no
        // read path has to invent one. The lazy backfill survives only for projects created before task items existed.
        var items = AssertEx.NotNull(context.CreatedItems);
        AssertEx.Equal(expected: 1, items.Count);
        AssertEx.Equal("  exact task  ", BenchmarkProjectService.DecodeCoreTask(items[0].PromptJson.Span), "Item 0 asks exactly what the core task asked.");
        AssertEx.Equal(BenchmarkTaskItemKinds.Prompt, items[0].Kind);
        _ = context.Stores.Judging.DidNotReceive().ActivateJudgePolicyAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<string>(),
            Arg.Any<BenchmarkJudgeAttemptSeed?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Create_NameLongerThanTheColumn_IsRejected_AndTheLimitItselfIsAccepted()
    {
        var context = new ServiceContext();

        // SQLite ignores the column's declared length, so only the service stands between a 201-character name and the table.
        var exception = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() =>
            context.Service.CreateAsync(new BenchmarkProjectDraft
            {
                Id = ProjectId,
                Name = new string('n', 201),
                CoreTask = "task",
                ContextTokens = 4096,
                AgentDefinitionId = context.AgentId
            }));
        AssertEx.Equal("The benchmark name must be at most 200 characters.", exception.Message);
        _ = context.Stores.Projects.DidNotReceive().CreateProjectAsync(Arg.Any<BenchmarkProjectInput>(), Arg.Any<BenchmarkJudgePolicyChangeInput?>(),
            Arg.Any<IReadOnlyList<BenchmarkTaskItemInput>?>(), Arg.Any<CancellationToken>());

        _ = await context.Service.CreateAsync(new BenchmarkProjectDraft
        {
            Id = ProjectId,
            Name = new string('n', 200),
            CoreTask = "task",
            ContextTokens = 4096,
            AgentDefinitionId = context.AgentId
        });
        AssertEx.Equal(expected: 200, AssertEx.NotNull(context.CreatedInput).Name.Length);
    }

    /// <summary>A window above the largest tier is refused naming the accepted tiers, so the author learns what to pick instead.</summary>
    [Test]
    public async Task Create_WhenTheContextIsNotATier_RefusesListingTheAcceptedTiers()
    {
        var context = new ServiceContext();

        var exception = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() =>
            context.Service.CreateAsync(new BenchmarkProjectDraft
            {
                Id = ProjectId,
                Name = "Benchmark",
                CoreTask = "task",
                ContextTokens = 200000,
                AgentDefinitionId = context.AgentId
            }));

        AssertEx.Contains(exception.Message, "65536");
        AssertEx.Contains(exception.Message, "2048");
    }

    [Test]
    public async Task Create_RejectsUnsupportedContextAndNonSingleAgentBeforePersistence()
    {
        var context = new ServiceContext(agentKind: AgentDefinitionKind.Orchestrator);

        _ = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() =>
            context.Service.CreateAsync(new BenchmarkProjectDraft
            {
                Id = ProjectId,
                Name = "Benchmark",
                CoreTask = "task",
                ContextTokens = 1234,
                AgentDefinitionId = context.AgentId
            }));
        _ = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() =>
            context.Service.CreateAsync(new BenchmarkProjectDraft
            {
                Id = ProjectId,
                Name = "Benchmark",
                CoreTask = "task",
                ContextTokens = 4096,
                AgentDefinitionId = context.AgentId
            }));

        _ = context.Stores.Projects.DidNotReceive().CreateProjectAsync(Arg.Any<BenchmarkProjectInput>(), Arg.Any<BenchmarkJudgePolicyChangeInput?>(), Arg.Any<IReadOnlyList<BenchmarkTaskItemInput>?>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Create_OutputBudgetMustFitInsideTheRequestedContext()
    {
        var context = new ServiceContext();

        // A budget at or above the window can never be honored — it would behave exactly like no budget, which is a
        // silently different measurement rather than an error the operator can see.
        _ = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() =>
            context.Service.CreateAsync(new BenchmarkProjectDraft
            {
                Id = ProjectId,
                Name = "Benchmark",
                CoreTask = "task",
                ContextTokens = 4096,
                AgentDefinitionId = context.AgentId,
                MaxOutputTokens = 4096
            }));
        _ = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() =>
            context.Service.CreateAsync(new BenchmarkProjectDraft
            {
                Id = ProjectId,
                Name = "Benchmark",
                CoreTask = "task",
                ContextTokens = 4096,
                AgentDefinitionId = context.AgentId,
                MaxOutputTokens = 0
            }));
        _ = context.Stores.Projects.DidNotReceive().CreateProjectAsync(Arg.Any<BenchmarkProjectInput>(), Arg.Any<BenchmarkJudgePolicyChangeInput?>(),
            Arg.Any<IReadOnlyList<BenchmarkTaskItemInput>?>(), Arg.Any<CancellationToken>());

        _ = await context.Service.CreateAsync(new BenchmarkProjectDraft
        {
            Id = ProjectId,
            Name = "Benchmark",
            CoreTask = "task",
            ContextTokens = 4096,
            AgentDefinitionId = context.AgentId,
            MaxOutputTokens = 2048
        });
        AssertEx.Equal<int?>(2048, AssertEx.NotNull(context.CreatedInput).MaxOutputTokens);

        _ = await context.Service.CreateAsync(new BenchmarkProjectDraft
        {
            Id = ProjectId,
            Name = "Benchmark",
            CoreTask = "task",
            ContextTokens = 4096,
            AgentDefinitionId = context.AgentId
        });
        AssertEx.Null(AssertEx.NotNull(context.CreatedInput).MaxOutputTokens, "An omitted budget stays absent: generation is context-limited.");
    }

    [Test]
    public async Task Create_ReasoningBudgetMustFitTheContextAlongsideTheOutputBudget()
    {
        var context = new ServiceContext();

        // Same rule as the output budget on its own.
        _ = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() =>
            context.Service.CreateAsync(new BenchmarkProjectDraft
            {
                Id = ProjectId,
                Name = "Benchmark",
                CoreTask = "task",
                ContextTokens = 4096,
                AgentDefinitionId = context.AgentId,
                ReasoningBudgetTokens = 4096
            }));
        _ = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() =>
            context.Service.CreateAsync(new BenchmarkProjectDraft
            {
                Id = ProjectId,
                Name = "Benchmark",
                CoreTask = "task",
                ContextTokens = 4096,
                AgentDefinitionId = context.AgentId,
                ReasoningBudgetTokens = 0
            }));

        // The pair is what actually bites: each budget fits on its own, but together with the prompt they cannot, so
        // every run this project could ever freeze would burn its window and be excluded from its own ranking.
        _ = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() =>
            context.Service.CreateAsync(new BenchmarkProjectDraft
            {
                Id = ProjectId,
                Name = "Benchmark",
                CoreTask = "task",
                ContextTokens = 4096,
                AgentDefinitionId = context.AgentId,
                MaxOutputTokens = 2048,
                ReasoningBudgetTokens = 2000
            }));
        _ = context.Stores.Projects.DidNotReceive().CreateProjectAsync(Arg.Any<BenchmarkProjectInput>(), Arg.Any<BenchmarkJudgePolicyChangeInput?>(),
            Arg.Any<IReadOnlyList<BenchmarkTaskItemInput>?>(), Arg.Any<CancellationToken>());

        _ = await context.Service.CreateAsync(new BenchmarkProjectDraft
        {
            Id = ProjectId,
            Name = "Benchmark",
            CoreTask = "task",
            ContextTokens = 4096,
            AgentDefinitionId = context.AgentId,
            MaxOutputTokens = 1024,
            ReasoningBudgetTokens = 2048
        });
        AssertEx.Equal<int?>(2048, AssertEx.NotNull(context.CreatedInput).ReasoningBudgetTokens);

        _ = await context.Service.CreateAsync(new BenchmarkProjectDraft
        {
            Id = ProjectId,
            Name = "Benchmark",
            CoreTask = "task",
            ContextTokens = 4096,
            AgentDefinitionId = context.AgentId
        });
        AssertEx.Null(AssertEx.NotNull(context.CreatedInput).ReasoningBudgetTokens,
            "An omitted budget stays absent: the reasoning keeps the effort ladder's ceiling.");
    }

    [Test]
    public async Task Create_GenerationTimeoutMustBePlausible()
    {
        var context = new ServiceContext();

        // The floor stops a typo from cancelling every run before the model even warms; the ceiling stops a runaway
        // run from owning the queue for a day.
        _ = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() =>
            context.Service.CreateAsync(new BenchmarkProjectDraft
            {
                Id = ProjectId,
                Name = "Benchmark",
                CoreTask = "task",
                ContextTokens = 4096,
                AgentDefinitionId = context.AgentId,
                InvocationTimeoutSeconds = 59
            }));
        _ = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() =>
            context.Service.CreateAsync(new BenchmarkProjectDraft
            {
                Id = ProjectId,
                Name = "Benchmark",
                CoreTask = "task",
                ContextTokens = 4096,
                AgentDefinitionId = context.AgentId,
                InvocationTimeoutSeconds = 7201
            }));
        _ = context.Stores.Projects.DidNotReceive().CreateProjectAsync(Arg.Any<BenchmarkProjectInput>(), Arg.Any<BenchmarkJudgePolicyChangeInput?>(),
            Arg.Any<IReadOnlyList<BenchmarkTaskItemInput>?>(), Arg.Any<CancellationToken>());

        _ = await context.Service.CreateAsync(new BenchmarkProjectDraft
        {
            Id = ProjectId,
            Name = "Benchmark",
            CoreTask = "task",
            ContextTokens = 4096,
            AgentDefinitionId = context.AgentId,
            InvocationTimeoutSeconds = 1800
        });
        AssertEx.Equal<int?>(1800, AssertEx.NotNull(context.CreatedInput).InvocationTimeoutSeconds);

        _ = await context.Service.CreateAsync(new BenchmarkProjectDraft
        {
            Id = ProjectId,
            Name = "Benchmark",
            CoreTask = "task",
            ContextTokens = 4096,
            AgentDefinitionId = context.AgentId
        });
        AssertEx.Null(AssertEx.NotNull(context.CreatedInput).InvocationTimeoutSeconds, "An omitted timeout takes the node default.");
    }

    [Test]
    public async Task Create_WithJudge_CarriesAHashedPolicyRevisionIntoTheProjectWriteItself()
    {
        var context = new ServiceContext();

        _ = await context.Service.CreateAsync(new BenchmarkProjectDraft
        {
            Id = ProjectId,
            Name = "Benchmark",
            CoreTask = "task",
            ContextTokens = 4096,
            AgentDefinitionId = context.AgentId,
            Judge = new BenchmarkJudgePolicyDraft
            {
                ModelName = "  judge-model  ",
                ContextTokens = 8192
            }
        });

        var change = AssertEx.NotNull(context.CreatedPolicy, "The judge is part of the create, not a second transaction.");
        AssertEx.True(change.PolicyJson is not null, "The create must carry the canonical policy bytes.");
        var policy = BenchmarkJudgeSerialization.DeserializePolicy(change.PolicyJson!.Value.Span);
        AssertEx.Equal(8192, policy.RequestedContextTokens);
        AssertEx.Equal(BenchmarkJudgePolicyVersions.PromptVersion, policy.PromptVersion);
        AssertEx.Equal(BenchmarkJudgeRubricDefaults.Default().Criteria.Count, policy.Rubric.Criteria.Count);
        AssertEx.Equal(BenchmarkJudgePolicyCanonicalizer.ComputePolicyHash(policy), change.PolicyHash);
        _ = context.Stores.Judging.DidNotReceive().ActivateJudgePolicyAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<string>(),
            Arg.Any<BenchmarkJudgeAttemptSeed?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Update_WithoutAJudge_DisablesItInTheSameProjectWrite()
    {
        var context = new ServiceContext();

        _ = await context.Service.UpdateAsync(ProjectId, 1, new BenchmarkProjectDraft
        {
            Id = ProjectId,
            Name = "Benchmark",
            CoreTask = "task",
            ContextTokens = 4096,
            AgentDefinitionId = context.AgentId
        });

        AssertEx.Equal(BenchmarkJudgePolicyChangeInput.Disabled, AssertEx.NotNull(context.UpdatedPolicy));
        _ = context.Stores.Judging.DidNotReceive().DisableJudgePolicyAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Create_WithAnAuxiliaryAssetJudgeModel_IsRejectedBeforePersistence()
    {
        var context = new ServiceContext(judgeCarriesProjector: true);

        var exception = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() =>
            context.Service.CreateAsync(new BenchmarkProjectDraft
            {
                Id = ProjectId,
                Name = "Benchmark",
                CoreTask = "task",
                ContextTokens = 4096,
                AgentDefinitionId = context.AgentId,
                Judge = new BenchmarkJudgePolicyDraft
                {
                    ModelName = "judge-model",
                    ContextTokens = 4096
                }
            }));

        AssertEx.True(exception.Message.Contains("auxiliary asset", StringComparison.Ordinal),
            "A judging from an aux-asset model can never be ranked, so it is refused at the policy.");
        _ = context.Stores.Projects.DidNotReceive().CreateProjectAsync(Arg.Any<BenchmarkProjectInput>(), Arg.Any<BenchmarkJudgePolicyChangeInput?>(), Arg.Any<IReadOnlyList<BenchmarkTaskItemInput>?>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Create_WithAnAuxiliaryAssetJudgeModel_AndAnAllVerifiableRubric_IsAccepted()
    {
        var context = new ServiceContext(judgeCarriesProjector: true);

        _ = await context.Service.CreateAsync(new BenchmarkProjectDraft
        {
            Id = ProjectId,
            Name = "Benchmark",
            CoreTask = "task",
            ContextTokens = 4096,
            AgentDefinitionId = context.AgentId,
            Judge = new BenchmarkJudgePolicyDraft
            {
                ModelName = "judge-model",
                ContextTokens = 4096,
                Rubric = BenchmarkJudgeRubricDefaults.Verifiable()
            }
        });

        // Verifiable criteria never spawn the judge, so the model that would not run is not held to the rank-cohort rule.
        AssertEx.NotNull(context.CreatedPolicy, "An all-verifiable rubric on an aux-asset judge model is accepted.");
    }

    [Test]
    public async Task Create_WithAnAuxiliaryAssetJudgeModel_AndAPairwiseVerifiableRubric_IsRefused()
    {
        var context = new ServiceContext(judgeCarriesProjector: true);

        var exception = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() => context.Service.CreateAsync(new BenchmarkProjectDraft
        {
            Id = ProjectId,
            Name = "Benchmark",
            CoreTask = "task",
            ContextTokens = 4096,
            AgentDefinitionId = context.AgentId,
            Judge = new BenchmarkJudgePolicyDraft
            {
                ModelName = "judge-model",
                ContextTokens = 4096,
                Rubric = BenchmarkJudgeRubricDefaults.Verifiable(),
                Mode = BenchmarkJudgePolicyModes.Pairwise
            }
        }));

        // Pairwise judging always spawns the judge, whatever the rubric says, so the rank-cohort rule applies.
        AssertEx.True(exception.Message.Contains("auxiliary asset", StringComparison.Ordinal), exception.Message);
    }

    [Test]
    public async Task Create_WithARubricWithoutCriteria_IsAValidationError()
    {
        var context = new ServiceContext();

        var exception = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() => context.Service.CreateAsync(new BenchmarkProjectDraft
        {
            Id = ProjectId,
            Name = "Benchmark",
            CoreTask = "task",
            ContextTokens = 4096,
            AgentDefinitionId = context.AgentId,
            Judge = new BenchmarkJudgePolicyDraft
            {
                ModelName = "judge-model",
                ContextTokens = 4096,
                Rubric = new BenchmarkJudgeRubricV1(BenchmarkJudgePolicyVersions.RubricVersion, null!)
            }
        }));

        // A malformed rubric reads as "the judge will run" before the validator refuses it as the validation error it always was, never a crash.
        AssertEx.False(exception.Message.Contains("auxiliary asset", StringComparison.Ordinal), exception.Message);
    }

    [Test]
    public async Task UpdateJudgePolicy_WithAnAuxiliaryAssetJudgeModel_AndAModelDecidedCriterion_IsRefused()
    {
        var context = new ServiceContext(judgeCarriesProjector: true);

        var exception = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() => context.Service.UpdateJudgePolicyAsync(ProjectId,
            1,
            new BenchmarkJudgePolicyDraft
            {
                ModelName = "judge-model",
                ContextTokens = 4096,
                Rubric = BenchmarkJudgeRubricDefaults.Default()
            },
            confirmRejudge: false));

        // The default rubric is model-decided, so the judge would spawn: the rule applies the moment it is reachable.
        AssertEx.True(exception.Message.Contains("auxiliary asset", StringComparison.Ordinal), exception.Message);
        _ = context.Stores.Judging.DidNotReceive().ActivateJudgePolicyAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<string>(),
            Arg.Any<BenchmarkJudgeAttemptSeed?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Create_WithAMissingOrIncompleteJudge_IsRejectedBeforePersistence()
    {
        var missing = new ServiceContext(judgeModelInstalled: false);
        _ = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() =>
            missing.Service.CreateAsync(new BenchmarkProjectDraft
            {
                Id = ProjectId,
                Name = "Benchmark",
                CoreTask = "task",
                ContextTokens = 4096,
                AgentDefinitionId = missing.AgentId,
                Judge = new BenchmarkJudgePolicyDraft
                {
                    ModelName = "gone",
                    ContextTokens = 4096
                }
            }));

        var incomplete = new ServiceContext();
        _ = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() =>
            incomplete.Service.CreateAsync(new BenchmarkProjectDraft
            {
                Id = ProjectId,
                Name = "Benchmark",
                CoreTask = "task",
                ContextTokens = 4096,
                AgentDefinitionId = incomplete.AgentId,
                Judge = new BenchmarkJudgePolicyDraft
                {
                    ModelName = "   ",
                    ContextTokens = 4096
                }
            }));

        _ = missing.Stores.Projects.DidNotReceive().CreateProjectAsync(Arg.Any<BenchmarkProjectInput>(), Arg.Any<BenchmarkJudgePolicyChangeInput?>(), Arg.Any<IReadOnlyList<BenchmarkTaskItemInput>?>(),
            Arg.Any<CancellationToken>());
        _ = incomplete.Stores.Projects.DidNotReceive().CreateProjectAsync(Arg.Any<BenchmarkProjectInput>(), Arg.Any<BenchmarkJudgePolicyChangeInput?>(),
            Arg.Any<IReadOnlyList<BenchmarkTaskItemInput>?>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task UpdateJudgePolicy_WithTheSameHash_IsANoOp()
    {
        var context = new ServiceContext();
        var draft = new BenchmarkJudgePolicyDraft
        {
            ModelName = "judge-model",
            ContextTokens = 4096
        };
        context.SetCurrentRevision(await context.BuildPolicyHashAsync(draft));

        _ = await context.Service.UpdateJudgePolicyAsync(ProjectId, 1, draft, confirmRejudge: false);

        _ = context.Stores.Judging.DidNotReceive().ActivateJudgePolicyAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<string>(),
            Arg.Any<BenchmarkJudgeAttemptSeed?>(), Arg.Any<CancellationToken>());
        _ = context.Stores.Judging.DidNotReceive().EnqueueJudgeAttemptAsync(Arg.Any<BenchmarkEnqueueJudgeAttemptCommand>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Create_CarriesTheFidelitySettingsAndResolvesTheBaseFingerprintServerSide()
    {
        // The fingerprint is an INPUT to the KLD comparability digest, so accepting one from the caller would let two
        // sets of numbers measured against different weights compare as if they were the same measurement. It is read
        // from the eligible-model catalog, which also proves the named base is an eligible local model at all.
        var context = new ServiceContext();

        _ = await context.Service.CreateAsync(Draft(context) with
        {
            FidelityEnabled = true,
            FidelityKldEnabled = true,
            FidelityChunks = 50,
            FidelityKldBaseModelName = $"  {ServiceContext.BaseModelName}  "
        });

        var input = AssertEx.NotNull(context.CreatedInput);
        AssertEx.True(input.FidelityEnabled);
        AssertEx.True(input.FidelityKldEnabled);
        AssertEx.Equal<int?>(50, input.FidelityChunks);
        AssertEx.Equal(ServiceContext.BaseModelName, input.FidelityKldBaseModelName);
        AssertEx.Equal(ServiceContext.BaseFingerprint, input.FidelityKldBaseFingerprint);
    }

    [Test]
    public async Task Create_WithNoFidelitySettings_PersistsNoBaseModelAndNoFingerprint()
    {
        var context = new ServiceContext();

        _ = await context.Service.CreateAsync(Draft(context));

        var input = AssertEx.NotNull(context.CreatedInput);
        AssertEx.False(input.FidelityEnabled);
        AssertEx.False(input.FidelityKldEnabled);
        AssertEx.Null(input.FidelityChunks);
        AssertEx.Null(input.FidelityKldBaseModelName);
        AssertEx.Null(input.FidelityKldBaseFingerprint);
        _ = context.Catalog.DidNotReceive().ListEligibleModelsAsync(Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Create_WithAnUnusableFidelityConfiguration_IsRefused()
    {
        var context = new ServiceContext();

        var tooFew = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() => context.Service.CreateAsync(Draft(context) with
        {
            FidelityChunks = BenchmarkFidelityPolicy.MinimumChunks - 1
        }));
        var tooMany = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() => context.Service.CreateAsync(Draft(context) with
        {
            FidelityChunks = BenchmarkFidelityPolicy.MaximumChunks + 1
        }));
        var noBase = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() => context.Service.CreateAsync(Draft(context) with
        {
            FidelityEnabled = true,
            FidelityKldEnabled = true
        }));
        var unknownBase = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() => context.Service.CreateAsync(Draft(context) with
        {
            FidelityKldEnabled = true,
            FidelityKldBaseModelName = "not-installed.gguf"
        }));

        AssertEx.Contains(tooFew.Message, "chunk count");
        AssertEx.Contains(tooMany.Message, "chunk count");
        AssertEx.Contains(noBase.Message, "requires a base model");
        AssertEx.Contains(unknownBase.Message, "not an eligible local model");
        AssertEx.Equal(BenchmarkFidelityPolicy.MinimumChunks, 50);
        AssertEx.Equal(BenchmarkFidelityPolicy.MaximumChunks, 655);
    }

    [Test]
    public async Task Create_AtTheChunkBoundaries_IsAccepted()
    {
        var context = new ServiceContext();

        _ = await context.Service.CreateAsync(Draft(context) with
        {
            FidelityChunks = BenchmarkFidelityPolicy.MinimumChunks
        });
        _ = await context.Service.CreateAsync(Draft(context) with
        {
            FidelityChunks = BenchmarkFidelityPolicy.MaximumChunks
        });

        AssertEx.Equal<int?>(BenchmarkFidelityPolicy.MaximumChunks, AssertEx.NotNull(context.CreatedInput).FidelityChunks);
    }

    [Test]
    public async Task UpdateFidelity_ResolvesTheFingerprintValidatesAndWakesTheQueueOnlyWhenItQueuedSomething()
    {
        // Same validation as the project write, through the same resolver — a second copy is how the two paths drift
        // into disagreeing about what a valid base model is.
        var context = new ServiceContext();
        BenchmarkProjectFidelityInput? input = null;
        context.Stores.Fidelity.UpdateProjectFidelityAsync(ProjectId, 1, Arg.Do<BenchmarkProjectFidelityInput>(value => input = value),
                   Arg.Any<bool>(), Arg.Any<CancellationToken>())
               .Returns(call => new BenchmarkProjectFidelityChange
               {
                   Project = ServiceContext.CurrentProject(),
                   EnqueuedRunIds = call.ArgAt<bool>(3) ? [Guid.NewGuid()] : []
               });

        var quiet = await context.Service.UpdateFidelityAsync(ProjectId, 1,
            new BenchmarkProjectFidelitySettings
            {
                Enabled = true,
                KldEnabled = true,
                Chunks = 50,
                KldBaseModelName = $"  {ServiceContext.BaseModelName}  "
            });

        AssertEx.Empty(quiet.EnqueuedRunIds);
        AssertEx.Equal(ServiceContext.BaseModelName, AssertEx.NotNull(input).FidelityKldBaseModelName);
        AssertEx.Equal(ServiceContext.BaseFingerprint, input!.FidelityKldBaseFingerprint);
        AssertEx.Equal<int?>(50, input.FidelityChunks);

        var measured = await context.Service.UpdateFidelityAsync(ProjectId, 1,
            new BenchmarkProjectFidelitySettings
            {
                Enabled = true,
                KldEnabled = false,
                Chunks = null,
                KldBaseModelName = null
            },
            measureExisting: true);

        AssertEx.Equal(1, measured.EnqueuedRunIds.Count);
        AssertEx.Null(AssertEx.NotNull(input).FidelityKldBaseFingerprint, "No base named, so nothing to resolve.");
    }

    [Test]
    public async Task UpdateFidelity_WithAnUnusableConfiguration_IsRefusedBeforeTheStoreIsTouched()
    {
        var context = new ServiceContext();

        var tooMany = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() => context.Service.UpdateFidelityAsync(ProjectId, 1,
            new BenchmarkProjectFidelitySettings
            {
                Enabled = true,
                KldEnabled = false,
                Chunks = BenchmarkFidelityPolicy.MaximumChunks + 1,
                KldBaseModelName = null
            }));
        var noBase = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() => context.Service.UpdateFidelityAsync(ProjectId, 1,
            new BenchmarkProjectFidelitySettings
            {
                Enabled = true,
                KldEnabled = true,
                Chunks = null,
                KldBaseModelName = null
            }));
        var unknownBase = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() => context.Service.UpdateFidelityAsync(ProjectId, 1,
            new BenchmarkProjectFidelitySettings
            {
                Enabled = true,
                KldEnabled = true,
                Chunks = null,
                KldBaseModelName = "not-installed.gguf"
            }));

        AssertEx.Contains(tooMany.Message, "chunk count");
        AssertEx.Contains(noBase.Message, "requires a base model");
        AssertEx.Contains(unknownBase.Message, "not an eligible local model");
        _ = context.Stores.Fidelity.DidNotReceiveWithAnyArgs().UpdateProjectFidelityAsync(Guid.Empty, 0, null!, false, CancellationToken.None);
    }

    [Test]
    public async Task UpdateFidelity_MeasuringExistingRunsAgainstAnotherModelsKldBase_IsRefusedBeforeAnythingIsQueued()
    {
        // Freeze and the executor already refuse a base of another model; without the same check here the write queued
        // one doomed KLD measurement per succeeded run, each failing only once the queue reached it.
        var context = new ServiceContext();
        context.Gguf.ResolveModelFootprintFactsAsync(ServiceContext.RunModelName, Arg.Any<CancellationToken>()).Returns(Footprint(blocks: 64));
        context.Gguf.ResolveModelFootprintFactsAsync(ServiceContext.BaseModelName, Arg.Any<CancellationToken>()).Returns(Footprint(blocks: 40));

        var refused = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() => context.Service.UpdateFidelityAsync(ProjectId, 1,
            new BenchmarkProjectFidelitySettings
            {
                Enabled = true,
                KldEnabled = true,
                Chunks = null,
                KldBaseModelName = ServiceContext.BaseModelName
            },
            measureExisting: true));

        AssertEx.Contains(refused.Message, $"'{ServiceContext.BaseModelName}' is not the same model as '{ServiceContext.RunModelName}' (40 vs 64 layers)");
        _ = context.Stores.Fidelity.DidNotReceiveWithAnyArgs().UpdateProjectFidelityAsync(Guid.Empty, 0, null!, false, CancellationToken.None);
    }

    [Test]
    public async Task UpdateFidelity_WhenOnlyAnAlreadyMeasuredModelMismatchesTheKldBase_SavesAndQueuesTheRest()
    {
        // Only the runs the write would enqueue are checked: a mismatched model measured earlier is not re-queued, so
        // refusing because of it blocked measuring the matching model and saving the settings at all.
        var context = new ServiceContext
        {
            MissingFidelityModelNames = [ServiceContext.RunModelName]
        };
        context.Gguf.ResolveModelFootprintFactsAsync("measured.gguf", Arg.Any<CancellationToken>()).Returns(Footprint(blocks: 40));
        context.Gguf.ResolveModelFootprintFactsAsync(ServiceContext.RunModelName, Arg.Any<CancellationToken>()).Returns(Footprint(blocks: 64));
        context.Gguf.ResolveModelFootprintFactsAsync(ServiceContext.BaseModelName, Arg.Any<CancellationToken>()).Returns(Footprint(blocks: 64));
        context.Stores.Fidelity.UpdateProjectFidelityAsync(ProjectId, 1, Arg.Any<BenchmarkProjectFidelityInput>(), true, Arg.Any<CancellationToken>())
               .Returns(new BenchmarkProjectFidelityChange
               {
                   Project = ServiceContext.CurrentProject(),
                   EnqueuedRunIds = [Guid.NewGuid()]
               });

        var change = await context.Service.UpdateFidelityAsync(ProjectId, 1,
            new BenchmarkProjectFidelitySettings
            {
                Enabled = true,
                KldEnabled = true,
                Chunks = null,
                KldBaseModelName = ServiceContext.BaseModelName
            },
            measureExisting: true);

        AssertEx.Equal(1, change.EnqueuedRunIds.Count);
        _ = await context.Gguf.DidNotReceive().ResolveModelFootprintFactsAsync("measured.gguf", Arg.Any<CancellationToken>());
    }

    private static GgufModelFootprintFacts Footprint(long blocks) =>
        new()
        {
            Quant = "Q4_K_M",
            FileSizeBytes = 1,
            ParamCount = null,
            BlockCount = blocks,
            AttentionHeadCount = null,
            AttentionHeadCountKV = null,
            EmbeddingLength = 4096,
            ContextLength = null,
            Architecture = "qwen3"
        };

    private static BenchmarkProjectDraft Draft(ServiceContext context) =>
        new()
        {
            Id = ProjectId,
            Name = "Benchmark",
            CoreTask = "task",
            ContextTokens = 4096,
            AgentDefinitionId = context.AgentId
        };

    [Test]
    public async Task Create_WhenRequiresReviewAndPairwise_Rejects()
    {
        var context = new ServiceContext();

        _ = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() => context.Service.CreateAsync(Draft(context) with
        {
            RequiresReview = true,
            Judge = PairwiseJudge()
        }));

        _ = context.Models.DidNotReceive().AcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        _ = context.Stores.Projects.DidNotReceive().CreateProjectAsync(Arg.Any<BenchmarkProjectInput>(), Arg.Any<BenchmarkJudgePolicyChangeInput?>(),
            Arg.Any<IReadOnlyList<BenchmarkTaskItemInput>?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Update_WhenRequiresReviewAndPairwise_Rejects()
    {
        var context = new ServiceContext();

        _ = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() => context.Service.UpdateAsync(ProjectId, 1, Draft(context) with
        {
            RequiresReview = true,
            Judge = PairwiseJudge()
        }));

        _ = context.Models.DidNotReceive().AcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        _ = context.Stores.Projects.DidNotReceive().UpdateProjectAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<BenchmarkProjectInput>(),
            Arg.Any<BenchmarkJudgePolicyChangeInput?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task UpdateJudgePolicy_WhenReviewProjectSwitchesToPairwise_Rejects()
    {
        // Comparisons in a review project would run for hours and never rank: refused before the verifying lease re-hashes the judge model.
        var context = new ServiceContext();
        context.Stores.Projects.GetProjectAsync(ProjectId, Arg.Any<CancellationToken>()).Returns(ServiceContext.CurrentProject() with
        {
            RequiresReview = true
        });

        _ = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() =>
            context.Service.UpdateJudgePolicyAsync(ProjectId, 1, PairwiseJudge(), confirmRejudge: true));

        _ = context.Models.DidNotReceive().AcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        _ = context.Stores.Judging.DidNotReceive().ActivateJudgePolicyAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<string>(),
            Arg.Any<BenchmarkJudgeAttemptSeed?>(), Arg.Any<CancellationToken>());
    }

    private static BenchmarkJudgePolicyDraft PairwiseJudge() =>
        new()
        {
            ModelName = "judge-model",
            ContextTokens = 4096,
            Mode = BenchmarkJudgePolicyModes.Pairwise
        };

    [Test]
    public async Task UpdateJudgePolicy_InPairwiseMode_ActivatesLikeAnyOtherMode()
    {
        // The mode is inside the policy hash, so switching to it mints a revision and re-judges the project — which is
        // the whole cost of the switch, and the pre-flight estimate is what puts that number in front of the operator.
        var context = new ServiceContext();

        _ = await context.Service.UpdateJudgePolicyAsync(ProjectId,
            1,
            new BenchmarkJudgePolicyDraft
            {
                ModelName = "judge-model",
                ContextTokens = 4096,
                Mode = BenchmarkJudgePolicyModes.Pairwise
            },
            confirmRejudge: false);

        _ = context.Stores.Judging.Received(1).ActivateJudgePolicyAsync(ProjectId, Arg.Any<long>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<string>(),
            Arg.Any<BenchmarkJudgeAttemptSeed?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task UpdateJudgePolicy_SwitchingAProjectWithRunsToPairwise_SeedsNoPointwiseAttempts()
    {
        // The activation runs BEFORE the planner enqueues a single comparison, so a seed that still carried a runtime
        // would queue one pointwise judging of every succeeded run — a second, cheaper answer to a question the
        // operator moved to pairwise precisely to stop asking that way.
        var context = new ServiceContext(runCount: 2, succeededRunIds: [Guid.NewGuid(), Guid.NewGuid()]);
        context.SetCurrentRevision("f" + new string('0', count: 63));

        _ = await context.Service.UpdateJudgePolicyAsync(ProjectId,
            1,
            new BenchmarkJudgePolicyDraft
            {
                ModelName = "judge-model",
                ContextTokens = 4096,
                Mode = BenchmarkJudgePolicyModes.Pairwise
            },
            confirmRejudge: true);

        var seed = AssertEx.NotNull(context.ActivatedSeed);
        AssertEx.False(seed.SeedPointwiseAttempts, "A pairwise cohort holds comparisons, never pointwise attempts.");
        AssertEx.Null(seed.RuntimeJson, "And the planner resolves the judge runtime itself, so activation does not pay for it twice.");
    }

    [Test]
    public async Task UpdateJudgePolicy_SwitchingBackToPointwise_SeedsAttemptsAgainAndPlansNoComparisons()
    {
        // The reverse of the case above, and the reason the flag lives on the seed rather than on the store call: a
        // project coming back to pointwise must get its attempts, and the planner must stay a no-op for it.
        var context = new ServiceContext(runCount: 2, succeededRunIds: [Guid.NewGuid(), Guid.NewGuid()]);
        await context.SetCurrentPolicyAsync(new BenchmarkJudgePolicyDraft
        {
            ModelName = "judge-model",
            ContextTokens = 4096,
            Mode = BenchmarkJudgePolicyModes.Pairwise
        });

        _ = await context.Service.UpdateJudgePolicyAsync(ProjectId,
            1,
            new BenchmarkJudgePolicyDraft
            {
                ModelName = "judge-model",
                ContextTokens = 4096,
                Mode = BenchmarkJudgePolicyModes.Pointwise
            },
            confirmRejudge: true);

        var seed = AssertEx.NotNull(context.ActivatedSeed);
        AssertEx.True(seed.SeedPointwiseAttempts, "Pointwise is judged by attempts, so the cohort reset must enqueue them.");
        AssertEx.True(seed.RuntimeJson is not null, "And every attempt of the cohort carries one runtime resolved once.");
    }

    [Test]
    public async Task RejudgeProject_InPairwiseMode_ResetsTheCohortWithoutQueueingPointwiseAttempts()
    {
        var context = new ServiceContext(runCount: 2, succeededRunIds: [Guid.NewGuid(), Guid.NewGuid()]);
        await context.SetCurrentPolicyAsync(new BenchmarkJudgePolicyDraft
        {
            ModelName = "judge-model",
            ContextTokens = 4096,
            Mode = BenchmarkJudgePolicyModes.Pairwise
        });

        _ = await context.Service.RejudgeProjectAsync(ProjectId, 1);

        var seed = AssertEx.NotNull(context.RejudgeSeed);
        AssertEx.False(seed.SeedPointwiseAttempts);
        AssertEx.Equal(RevisionId, seed.ExpectedJudgePolicyRevisionId, "The revision pin survives: it is what rolls a straddled re-judge back.");
    }

    [Test]
    public async Task UpdateJudgePolicy_WithAnAllVerifiableRubric_ActivatesAndStoresTheConfig()
    {
        var context = new ServiceContext();

        var change = await context.Service.UpdateJudgePolicyAsync(ProjectId,
            1,
            new BenchmarkJudgePolicyDraft
            {
                ModelName = "judge-model",
                ContextTokens = 4096,
                Rubric = BenchmarkJudgeRubricDefaults.Verifiable()
            },
            confirmRejudge: false);

        AssertEx.NotNull(change);
        _ = context.Stores.Judging.Received(1).ActivateJudgePolicyAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<string>(),
            Arg.Any<BenchmarkJudgeAttemptSeed?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task UpdateJudgePolicy_WithAnUnrunnableVerifierConfig_IsRefusedAtActivation()
    {
        var context = new ServiceContext();
        var rubric = new BenchmarkJudgeRubricV1(BenchmarkJudgePolicyVersions.RubricVersion,
        [
            new BenchmarkJudgeRubricCriterionV1("c0", "Title", "Description", 100, BenchmarkJudgeCriterionKinds.Regex,
                """{"pattern":"(?=lookahead)"}""")
        ]);

        var exception = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() =>
            context.Service.UpdateJudgePolicyAsync(ProjectId, 1, new BenchmarkJudgePolicyDraft
            {
                ModelName = "judge-model",
                ContextTokens = 4096,
                Rubric = rubric
            }, confirmRejudge: false));

        AssertEx.Contains(exception.Message, "linear time");
    }

    /// <summary>
    ///     A task item's verifier override names its criterion by id, so a rubric edit that drops or renames the
    ///     criterion strands it: the judge would apply nothing and grade that item under the policy's own
    ///     configuration. Refused, naming both halves of the fix — the rubric is not activated and the operator can
    ///     still clear the override or keep the criterion.
    /// </summary>
    [Test]
    public async Task UpdateJudgePolicy_WithARubricThatStrandsAnItemsVerifierOverride_IsRefused()
    {
        var context = new ServiceContext();
        context.Stores.TaskItems.ListTaskItemsAsync(ProjectId, Arg.Any<CancellationToken>())
               .Returns(new[]
               {
                   TaskItem(index: 0, verifierConfigJson: null),
                   TaskItem(index: 1, verifierConfigJson: Encoding.UTF8.GetBytes("""{"needle":{"expected":"AX-991"}}"""))
               });
        var rubric = new BenchmarkJudgeRubricV1(BenchmarkJudgePolicyVersions.RubricVersion,
        [
            new BenchmarkJudgeRubricCriterionV1("correctness", "Correctness", "Is the answer right?", 100)
        ]);

        var exception = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() =>
            context.Service.UpdateJudgePolicyAsync(ProjectId, 1, new BenchmarkJudgePolicyDraft
            {
                ModelName = "judge-model",
                ContextTokens = 4096,
                Rubric = rubric
            }, confirmRejudge: false));

        AssertEx.Contains(exception.Message, "needle", message: "The refusal names the criterion the item's override pointed at.");
        AssertEx.Contains(exception.Message, "2", message: "And the item, one-based, as the operator sees it in the list.");
        _ = context.Stores.Judging.DidNotReceive().ActivateJudgePolicyAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<string>(),
            Arg.Any<BenchmarkJudgeAttemptSeed?>(), Arg.Any<CancellationToken>());
    }

    /// <summary>A rubric that keeps the criterion the override names activates as it always did.</summary>
    [Test]
    public async Task UpdateJudgePolicy_WithARubricThatKeepsTheOverriddenCriterion_Activates()
    {
        var context = new ServiceContext();
        context.Stores.TaskItems.ListTaskItemsAsync(ProjectId, Arg.Any<CancellationToken>())
               .Returns(new[]
               {
                   TaskItem(index: 0, verifierConfigJson: Encoding.UTF8.GetBytes("""{"needle":{"expected":"AX-991"}}"""))
               });
        var rubric = new BenchmarkJudgeRubricV1(BenchmarkJudgePolicyVersions.RubricVersion,
        [
            new BenchmarkJudgeRubricCriterionV1("needle", "Needle", "Was the passcode recalled?", 100,
                BenchmarkJudgeCriterionKinds.Exact, """{"expected":"placeholder"}""")
        ]);

        _ = await context.Service.UpdateJudgePolicyAsync(ProjectId, 1, new BenchmarkJudgePolicyDraft
        {
            ModelName = "judge-model",
            ContextTokens = 4096,
            Rubric = rubric
        }, confirmRejudge: false);

        _ = context.Stores.Judging.Received(1).ActivateJudgePolicyAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<string>(),
            Arg.Any<BenchmarkJudgeAttemptSeed?>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    ///     The project write carries a judge draft too, so it changes the rubric on exactly the same terms — and owes
    ///     the item overrides the same check. Missing it, the frozen route would refuse a rubric the unfrozen route
    ///     accepted.
    /// </summary>
    [Test]
    public async Task Update_WithAJudgeRubricThatStrandsAnItemsVerifierOverride_IsRefused()
    {
        var context = new ServiceContext();
        context.Stores.TaskItems.ListTaskItemsAsync(ProjectId, Arg.Any<CancellationToken>())
               .Returns(new[]
               {
                   TaskItem(index: 0, verifierConfigJson: Encoding.UTF8.GetBytes("""{"needle":{"expected":"AX-991"}}"""))
               });
        var rubric = new BenchmarkJudgeRubricV1(BenchmarkJudgePolicyVersions.RubricVersion,
        [
            new BenchmarkJudgeRubricCriterionV1("correctness", "Correctness", "Is the answer right?", 100)
        ]);

        _ = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() => context.Service.UpdateAsync(ProjectId,
            1,
            new BenchmarkProjectDraft
            {
                Id = ProjectId,
                Name = "Benchmark",
                CoreTask = "task",
                ContextTokens = 4096,
                AgentDefinitionId = context.AgentId,
                Judge = new BenchmarkJudgePolicyDraft
                {
                    ModelName = "judge-model",
                    ContextTokens = 4096,
                    Rubric = rubric
                }
            }));

        _ = context.Stores.Projects.DidNotReceive().UpdateProjectAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<BenchmarkProjectInput>(),
            Arg.Any<BenchmarkJudgePolicyChangeInput?>(), Arg.Any<CancellationToken>());
    }

    private static BenchmarkTaskItemRecord TaskItem(int index, byte[]? verifierConfigJson) =>
        new()
        {
            Id = Guid.NewGuid(),
            ProjectId = ProjectId,
            ParentItemId = null,
            Index = index,
            Kind = BenchmarkTaskItemKinds.Prompt,
            Revision = 1,
            InputHash = "v1:hash",
            CountsTowardScore = true,
            PromptJson = Encoding.UTF8.GetBytes("\"prompt\""),
            ReferenceAnswerJson = null,
            VerifierConfigJson = verifierConfigJson,
            GeneratorConfigJson = null,
            Version = 1,
            CreatedAtUtc = 0,
            UpdatedAtUtc = 0
        };

    [Test]
    public async Task UpdateJudgePolicy_WithADifferentHashOnAProjectWithRuns_RequiresConfirmation()
    {
        var context = new ServiceContext(runCount: 2);
        context.SetCurrentRevision("f" + new string('0', count: 63));

        var exception = await AssertEx.ThrowsAsync<BenchmarkConflictException>(() =>
            context.Service.UpdateJudgePolicyAsync(ProjectId, 1, new BenchmarkJudgePolicyDraft
            {
                ModelName = "judge-model",
                ContextTokens = 4096
            }, confirmRejudge: false));

        AssertEx.Equal("RejudgeRequired", exception.Code);
        _ = context.Stores.Judging.DidNotReceive().ActivateJudgePolicyAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<string>(),
            Arg.Any<BenchmarkJudgeAttemptSeed?>(), Arg.Any<CancellationToken>());

        // The refusal must cost nothing: taking the lease VERIFIES the model by re-hashing every member file, which
        // made this 409 take 57 s to return for a 22 GB judge.
        _ = context.Models.DidNotReceive().AcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(BenchmarkJudgeCriterionKinds.MathAnswer)]
    [Arguments(BenchmarkJudgeCriterionKinds.JsonSchema)]
    [Arguments(BenchmarkJudgePolicyModes.Pairwise)]
    public async Task UpdateJudgePolicy_ChangedScoringRequiresConfirmationThenSeparatesTheRevision(string kind)
    {
        var context = new ServiceContext(runCount: 2);
        var config = kind == BenchmarkJudgeCriterionKinds.MathAnswer ? """{"expected":0.5}""" : """{"schema":{"type":"integer"}}""";
        var draft = kind == BenchmarkJudgePolicyModes.Pairwise
            ? PairwiseJudge()
            : new BenchmarkJudgePolicyDraft
            {
                ModelName = "judge-model",
                ContextTokens = 4096,
                Rubric = new BenchmarkJudgeRubricV1(BenchmarkJudgePolicyVersions.RubricVersion,
                [
                    new BenchmarkJudgeRubricCriterionV1("result", "Result", "Check the output.", 100, kind, config)
                ])
            };
        await context.SetCurrentPolicyAsync(draft, priorScoring: true);
        var original = AssertEx.NotNull(await context.Stores.Judging.GetCurrentJudgePolicyRevisionAsync(ProjectId));
        context.Models.ClearReceivedCalls();

        var conflict = await AssertEx.ThrowsAsync<BenchmarkConflictException>(() =>
            context.Service.UpdateJudgePolicyAsync(ProjectId, 1, draft, confirmRejudge: false));
        AssertEx.Equal("RejudgeRequired", conflict.Code);
        _ = context.Models.DidNotReceive().AcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        var historical = BenchmarkJudgeSerialization.DeserializePolicy(original.PolicyJson!.Value.Span);
        AssertEx.False(BenchmarkJudgePolicyValidator.VersionsAreCurrent(historical));
        AssertEx.Equal(original.PolicyHash, BenchmarkJudgePolicyCanonicalizer.ComputePolicyHash(historical));
        AssertEx.Throws<BenchmarkJudgePolicyValidationException>(() => BenchmarkJudgePolicyValidator.Validate(historical));

        _ = await context.Service.UpdateJudgePolicyAsync(ProjectId, 1, draft, confirmRejudge: true);
        var upgraded = BenchmarkJudgeSerialization.DeserializePolicy(context.ActivatedPolicyJson!.Value.Span);
        BenchmarkJudgePolicyValidator.Validate(upgraded);
        AssertEx.True(BenchmarkJudgePolicyValidator.VersionsAreCurrent(upgraded));
        AssertEx.NotEqual(original.PolicyHash, context.ActivatedHash);
        AssertEx.Equal(AssertEx.NotNull(context.ActivatedHash), BenchmarkJudgePolicyCanonicalizer.ComputePolicyHash(upgraded));

        await context.SetCurrentPolicyAsync(draft);
        context.Models.ClearReceivedCalls();
        var noChange = await context.Service.UpdateJudgePolicyAsync(ProjectId, 1, draft, confirmRejudge: false);
        AssertEx.Empty(noChange.EnqueuedRunIds);
        _ = context.Models.DidNotReceive().AcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Rejudge_StalePolicyCannotResetTheCohortOrEnqueueWork()
    {
        var context = new ServiceContext(runCount: 2);
        await context.SetCurrentPolicyAsync(PairwiseJudge(), priorScoring: true);

        await AssertEx.ThrowsAsync<BenchmarkValidationException>(() => context.Service.RejudgeProjectAsync(ProjectId, 1));
        await AssertEx.ThrowsAsync<BenchmarkValidationException>(() => context.Service.RejudgeRunAsync(Guid.NewGuid(), 1, force: true));

        AssertEx.Null(context.RejudgeSeed);
        AssertEx.Empty(context.Enqueued);
        AssertEx.Equal(0, context.RuntimeResolutions);
    }

    [Test]
    public async Task UpdateJudgePolicy_ReSavingTheSameJudgeOnAProjectWithRuns_IsANoOpWithoutVerifyingTheModel()
    {
        // Re-saving an unchanged judge is not a change, so it must not demand the re-judge confirmation — and it must
        // reach that answer without the verifying lease, which is the 57 s this ordering exists to avoid.
        var context = new ServiceContext(runCount: 2);
        var draft = new BenchmarkJudgePolicyDraft
        {
            ModelName = "judge-model",
            ContextTokens = 4096
        };
        await context.SetCurrentPolicyAsync(draft);
        context.Models.ClearReceivedCalls();

        var change = await context.Service.UpdateJudgePolicyAsync(ProjectId, 1, draft, confirmRejudge: false);

        AssertEx.Equal<int?>(1, change.CohortGeneration, "The project keeps the cohort it already had.");
        _ = context.Models.DidNotReceive().AcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        _ = context.Stores.Judging.DidNotReceive().ActivateJudgePolicyAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<string>(),
            Arg.Any<BenchmarkJudgeAttemptSeed?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task UpdateJudgePolicy_EditingTheJudgeOnAProjectWithRuns_RequiresConfirmationWithoutVerifyingTheModel()
    {
        // The same path against a REAL stored policy, so the refusal comes from the comparison answering "different"
        // rather than from a revision it could not read.
        var context = new ServiceContext(runCount: 2);
        await context.SetCurrentPolicyAsync(new BenchmarkJudgePolicyDraft
        {
            ModelName = "judge-model",
            ContextTokens = 4096
        });
        context.Models.ClearReceivedCalls();

        var exception = await AssertEx.ThrowsAsync<BenchmarkConflictException>(() =>
            context.Service.UpdateJudgePolicyAsync(ProjectId, 1, new BenchmarkJudgePolicyDraft
            {
                ModelName = "judge-model",
                ContextTokens = 8192
            }, confirmRejudge: false));

        AssertEx.Equal("RejudgeRequired", exception.Code);
        _ = context.Models.DidNotReceive().AcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task UpdateJudgePolicy_WhenConfirmed_ActivatesAndEnqueuesOneAttemptPerSucceededRun()
    {
        var context = new ServiceContext(runCount: 2, succeededRunIds: [Guid.NewGuid(), Guid.NewGuid()]);
        context.SetCurrentRevision("f" + new string('0', count: 63));

        var change = await context.Service.UpdateJudgePolicyAsync(ProjectId, 1, new BenchmarkJudgePolicyDraft
        {
            ModelName = "judge-model",
            ContextTokens = 4096
        }, confirmRejudge: true);

        AssertEx.Equal(expected: 2, change.EnqueuedRunIds.Count);
        AssertEx.True(AssertEx.NotNull(context.ActivatedSeed).RuntimeJson is not null, "A resolvable runtime is frozen onto every attempt of the cohort.");
        AssertEx.Equal(expected: 1, context.RuntimeResolutions, "The runtime depends only on the policy, so it is resolved once per activation.");
        _ = context.Stores.Judging.DidNotReceive().EnqueueJudgeAttemptAsync(Arg.Any<BenchmarkEnqueueJudgeAttemptCommand>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task UpdateJudgePolicy_WhenTheJudgeRuntimeCannotBeResolved_EnqueuesAttemptsCarryingTheReason()
    {
        var context = new ServiceContext(runCount: 1, succeededRunIds: [Guid.NewGuid()], judgeRuntimeResolves: false);
        context.SetCurrentRevision("f" + new string('0', count: 63));

        _ = await context.Service.UpdateJudgePolicyAsync(ProjectId, 1, new BenchmarkJudgePolicyDraft
        {
            ModelName = "judge-model",
            ContextTokens = 4096
        }, confirmRejudge: true);

        var seed = AssertEx.NotNull(context.ActivatedSeed);
        AssertEx.Null(seed.RuntimeJson, "An unresolvable runtime is a failed attempt, not a refused activation.");
        AssertEx.Equal("judge runtime is unavailable", seed.RuntimeUnresolvedReason);
    }

    [Test]
    public async Task RejudgeProject_ResolvesTheRuntimeOnceAndPinsTheRevisionItWasResolvedFor()
    {
        var context = new ServiceContext(runCount: 2, succeededRunIds: [Guid.NewGuid(), Guid.NewGuid()]);
        await context.SetCurrentPolicyAsync(new BenchmarkJudgePolicyDraft
        {
            ModelName = "judge-model",
            ContextTokens = 4096
        });

        var change = await context.Service.RejudgeProjectAsync(ProjectId, 1);

        var seed = AssertEx.NotNull(context.RejudgeSeed);
        AssertEx.Equal(RevisionId, seed.ExpectedJudgePolicyRevisionId, "A revision swap between resolve and reset must roll the whole re-judge back.");
        AssertEx.True(seed.RuntimeJson is not null, "The cohort's runtime is resolved once, before the reset.");
        AssertEx.Equal(expected: 2, change.EnqueuedRunIds.Count);
        AssertEx.Equal(expected: 1, context.RuntimeResolutions);
        _ = context.Stores.Judging.DidNotReceive().EnqueueJudgeAttemptAsync(Arg.Any<BenchmarkEnqueueJudgeAttemptCommand>(), Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RejudgeRun_PairwiseRequiresAProjectRejudge(bool force)
    {
        var context = new ServiceContext(runCount: 2);
        await context.SetCurrentPolicyAsync(PairwiseJudge());

        var error = await AssertEx.ThrowsAsync<BenchmarkValidationException>(() => context.Service.RejudgeRunAsync(Guid.NewGuid(), 1, force));

        AssertEx.Contains(error.Message, "pairwise");
        AssertEx.Empty(context.Enqueued);
        AssertEx.Equal(0, context.RuntimeResolutions);
        _ = await context.Service.RejudgeProjectAsync(ProjectId, 1);
        AssertEx.False(AssertEx.NotNull(context.RejudgeSeed).SeedPointwiseAttempts);
    }

    [Test]
    public async Task RejudgeRun_WithoutACurrentPolicy_IsRefused()
    {
        var context = new ServiceContext();

        var exception = await AssertEx.ThrowsAsync<BenchmarkConflictException>(() => context.Service.RejudgeRunAsync(Guid.NewGuid(), 1, force: false));

        AssertEx.Equal("JudgeDisabled", exception.Code);
    }

    private sealed class ServiceContext
    {
        public ServiceContext(AgentDefinitionKind agentKind = AgentDefinitionKind.Single,
            bool judgeModelInstalled = true,
            bool judgeCarriesProjector = false,
            bool judgeRuntimeResolves = true,
            int runCount = 0,
            IReadOnlyList<Guid>? succeededRunIds = null)
        {
            AgentId = Guid.NewGuid();
            Stores.Projects.CreateProjectAsync(Arg.Do<BenchmarkProjectInput>(input => CreatedInput = input),
                      Arg.Do<BenchmarkJudgePolicyChangeInput?>(change => CreatedPolicy = change),
                      Arg.Do<IReadOnlyList<BenchmarkTaskItemInput>?>(items => CreatedItems = items),
                      Arg.Any<CancellationToken>())
                  .Returns(call => Project(call.Arg<BenchmarkProjectInput>()));
            Stores.Projects.UpdateProjectAsync(ProjectId,
                      Arg.Any<long>(),
                      Arg.Any<BenchmarkProjectInput>(),
                      Arg.Do<BenchmarkJudgePolicyChangeInput?>(change => UpdatedPolicy = change),
                      Arg.Any<CancellationToken>())
                  .Returns(call => Project(call.Arg<BenchmarkProjectInput>()));
            Stores.Projects.GetProjectAsync(ProjectId, Arg.Any<CancellationToken>()).Returns(_ => CurrentProject());
            Stores.Runs.CountRunsAsync(ProjectId, Arg.Any<CancellationToken>()).Returns(runCount);
            Stores.Judging.GetCurrentJudgePolicyRevisionAsync(ProjectId, Arg.Any<CancellationToken>()).Returns(_ => _currentRevision);
            Stores.Runs.GetRunAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call => Run(call.Arg<Guid>()));
            Stores.Judging.ActivateJudgePolicyAsync(ProjectId,
                      Arg.Any<long>(),
                      Arg.Any<ReadOnlyMemory<byte>>(),
                      Arg.Any<string>(),
                      Arg.Any<BenchmarkJudgeAttemptSeed?>(),
                      Arg.Any<CancellationToken>())
                  .Returns(call =>
                  {
                      ActivatedPolicyJson = call.ArgAt<ReadOnlyMemory<byte>>(2);
                      ActivatedHash = call.ArgAt<string>(3);
                      ActivatedSeed = call.ArgAt<BenchmarkJudgeAttemptSeed?>(4);
                      return new BenchmarkJudgePolicyActivation
                      {
                          Revision = Revision(ActivatedHash),
                          WasCreated = true,
                          SucceededRunIds = succeededRunIds ?? []
                      };
                  });
            Stores.Judging.BeginProjectRejudgeAsync(ProjectId, Arg.Any<long>(), Arg.Any<BenchmarkJudgeAttemptSeed?>(), Arg.Any<CancellationToken>())
                  .Returns(call =>
                  {
                      RejudgeSeed = call.ArgAt<BenchmarkJudgeAttemptSeed?>(2);
                      return new BenchmarkJudgePolicyActivation
                      {
                          Revision = Revision(_currentRevision?.PolicyHash),
                          WasCreated = false,
                          SucceededRunIds = succeededRunIds ?? []
                      };
                  });
            Stores.Judging.EnqueueJudgeAttemptAsync(Arg.Do<BenchmarkEnqueueJudgeAttemptCommand>(command => Enqueued.Add(command)), Arg.Any<CancellationToken>())
                  .Returns(call => Attempt(call.Arg<BenchmarkEnqueueJudgeAttemptCommand>()));

            var agents = Substitute.For<IAgentDefinitionStore>();
            agents.GetByIdAsync(AgentId, Arg.Any<CancellationToken>()).Returns(Definition(AgentId, agentKind));

            Models = Substitute.For<IBenchmarkInstalledModelLeaseProvider>();
            if (judgeModelInstalled)
            {
                Models.AcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                      .Returns(call => Task.FromResult<IBenchmarkInstalledModelLease>(new JudgeLease(Installed(call.ArgAt<string>(0), judgeCarriesProjector))));
            }
            else
            {
                Models.AcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                      .Returns<Task<IBenchmarkInstalledModelLease>>(_ => throw new KeyNotFoundException());
            }

            var runtimes = Substitute.For<IBenchmarkJudgeRuntimeResolver>();
            runtimes.ResolveAsync(Arg.Any<BenchmarkJudgePolicyV1>(), Arg.Any<CancellationToken>())
                    .Returns(call =>
                    {
                        RuntimeResolutions++;
                        return judgeRuntimeResolves
                            ? Resolution(call.Arg<BenchmarkJudgePolicyV1>())
                            : throw new BenchmarkEligibilityException("judge runtime is unavailable");
                    });

            Catalog = Substitute.For<IBenchmarkCatalogService>();
            Catalog.ListEligibleModelsAsync(Arg.Any<int?>(), Arg.Any<CancellationToken>())
                   .Returns<IReadOnlyList<BenchmarkEligibleModel>>(_ =>
                   [
                       new BenchmarkEligibleModel
                       {
                           ModelName = BaseModelName,
                           MaxContextTokens = 32768,
                           EffectiveContextTokens = null,
                           Origin = null,
                           ModelContentFingerprint = BaseFingerprint,
                           SupportsTools = true
                       }
                   ]);

            Stores.Fidelity.ListMissingFidelityModelNamesAsync(ProjectId, Arg.Any<CancellationToken>())
                  .Returns(_ => MissingFidelityModelNames);

            Service = new BenchmarkProjectService(Stores.Projects,
                Stores.TaskItems,
                Stores.Runs,
                Stores.Judging,
                Stores.Fidelity,
                agents, Models, runtimes, Catalog, Substitute.For<IModelClassificationStore>(), Gguf);
        }

        public const string BaseModelName = "base.gguf";
        public const string RunModelName = "model.gguf";

        /// <summary>Resolves no header facts unless a test sets them, so the KLD base check passes by default.</summary>
        public IGgufModelStore Gguf { get; } = Substitute.For<IGgufModelStore>();

        /// <summary>The models the store reports a <c>measureExisting</c> write would enqueue.</summary>
        public IReadOnlyList<string> MissingFidelityModelNames { get; set; } = [RunModelName];

        public const string BaseFingerprint = "v1:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        public IBenchmarkCatalogService Catalog { get; }

        public Guid AgentId { get; }
        public BenchmarkStoreSubstitutes Stores { get; } = new();
        public IBenchmarkInstalledModelLeaseProvider Models { get; }
        public IBenchmarkProjectService Service { get; }
        public BenchmarkProjectInput? CreatedInput { get; private set; }
        public IReadOnlyList<BenchmarkTaskItemInput>? CreatedItems { get; private set; }
        public BenchmarkJudgePolicyChangeInput? CreatedPolicy { get; private set; }
        public BenchmarkJudgePolicyChangeInput? UpdatedPolicy { get; private set; }
        public ReadOnlyMemory<byte>? ActivatedPolicyJson { get; private set; }
        public string? ActivatedHash { get; private set; }
        public BenchmarkJudgeAttemptSeed? ActivatedSeed { get; private set; }
        public BenchmarkJudgeAttemptSeed? RejudgeSeed { get; private set; }
        public int RuntimeResolutions { get; private set; }
        public List<BenchmarkEnqueueJudgeAttemptCommand> Enqueued { get; } = [];

        private BenchmarkJudgePolicyRevisionRecord? _currentRevision;

        public void SetCurrentRevision(string policyHash) =>
            _currentRevision = Revision(policyHash);

        /// <summary>Puts a real, deserializable policy revision on the project, the way an activation would have.</summary>
        public async Task SetCurrentPolicyAsync(BenchmarkJudgePolicyDraft draft, bool priorScoring = false)
        {
            var policy = await BuildPolicyAsync(draft);
            if (priorScoring)
            {
                policy = policy with
                {
                    ScoringVersion = 0
                };
            }

            _currentRevision = new BenchmarkJudgePolicyRevisionRecord
            {
                Id = RevisionId,
                ProjectId = ProjectId,
                Revision = 1,
                PolicyJson = BenchmarkJudgeSerialization.SerializePolicy(policy),
                PolicyHash = BenchmarkJudgePolicyCanonicalizer.ComputePolicyHash(policy),
                ReferenceExecutionKey = null,
                CohortGeneration = 1,
                CreatedAtUtc = 1
            };
        }

        /// <summary>The hash the service computes for <paramref name="draft" />, built the same way it does.</summary>
        public async Task<string> BuildPolicyHashAsync(BenchmarkJudgePolicyDraft draft) =>
            BenchmarkJudgePolicyCanonicalizer.ComputePolicyHash(await BuildPolicyAsync(draft));

        private async Task<BenchmarkJudgePolicyV1> BuildPolicyAsync(BenchmarkJudgePolicyDraft draft)
        {
            await using var lease = await Models.AcquireAsync(draft.ModelName, CancellationToken.None);
            return new BenchmarkJudgePolicyV1(BenchmarkJudgePolicyModelV1.FromSnapshot(BenchmarkInstalledModelSnapshotMapper.ToSnapshot(lease.Snapshot)),
                draft.ContextTokens,
                BenchmarkJudgePolicyVersions.PromptVersion,
                BenchmarkJudgePolicyVersions.OutputSchemaVersion,
                BenchmarkJudgePolicySamplingV1.FromSnapshot(BenchmarkFrozenPolicies.DeterministicSampling()),
                draft.Rubric ?? BenchmarkJudgeRubricDefaults.Default(),
                draft.ReferenceAnswer,

                // The mode is inside the policy hash, so a harness that dropped it would store a POINTWISE revision for
                // a pairwise draft and every mode-switch assertion below would be made against the wrong stored policy.
                BenchmarkJudgePolicyModes.Normalize(draft.Mode),
                ScoringVersion: BenchmarkJudgePolicyValidator.ScoringVersionFor(draft.Rubric, draft.Mode));
        }

        internal static BenchmarkProjectRecord CurrentProject() =>
            new()
            {
                Id = ProjectId,
                Name = "Benchmark",
                CoreTaskJson = Encoding.UTF8.GetBytes("\"task\""),
                ContextTokens = 4096,
                AgentDefinitionId = Guid.NewGuid(),
                JudgeEnabled = true,
                CurrentJudgePolicyRevisionId = RevisionId,
                IsFrozen = true,
                Version = 1,
                CreatedAtUtc = 1,
                UpdatedAtUtc = 1
            };

        private static BenchmarkJudgePolicyRevisionRecord Revision(string? policyHash) =>
            new()
            {
                Id = RevisionId,
                ProjectId = ProjectId,
                Revision = 1,
                PolicyJson = Encoding.UTF8.GetBytes("{}"),
                PolicyHash = policyHash ?? new string('a', count: 64),
                ReferenceExecutionKey = null,
                CohortGeneration = 1,
                CreatedAtUtc = 1
            };

        private static BenchmarkJudgeRuntimeResolution Resolution(BenchmarkJudgePolicyV1 policy) =>
            new()
            {
                Runtime = new BenchmarkJudgeRuntimeV1(BenchmarkJudgeRuntimeV1.CurrentSchemaVersion,
                    BenchmarkInstalledModelSnapshotMapper.ToSnapshot(Installed(policy.Model.ModelName, carriesProjector: false)),
                    policy.RequestedContextTokens,
                    new BenchmarkLlamaRuntimeSnapshotV1(GpuVariant.Cpu, policy.RequestedContextTokens, null, null, null, null, null, false,
                        LlamaServerBenchmarkLaunchPolicy.DeterministicV1),
                    BenchmarkFrozenPolicies.DeterministicSampling()),
                Intent = new BenchmarkRunLaunchIntent
                {
                    Variant = "cpu",
                    KvCacheType = "f16",
                    KvCacheTypeSource = "auto",
                    KvAutoReason = "cpu-variant",
                    FlashAttentionMode = "auto",
                    IntendedLaunchIdentity = new string('c', count: 64),
                    IntendedExecutableSha256 = null
                }
            };

        private static BenchmarkRunRecord Run(Guid runId) =>
            new()
            {
                Id = runId,
                ProjectId = ProjectId,
                RuntimeSnapshotJson = new byte[]
                {
                    1
                },
                PrimaryModelName = RunModelName,
                PrimaryModelOrigin = LocalModelOrigin.Imported,
                ModelContentFingerprint = $"v1:{new string('a', count: 64)}",
                AgentName = "Agent",
                AgentDefinitionId = Guid.Empty,
                AgentVersion = 1,
                RequestedContextTokens = 4096,
                PrimaryStatus = BenchmarkPrimaryStatus.Succeeded,
                EffectiveContextTokens = null,
                DurationMs = null,
                TotalTokens = null,
                TokensPerSecond = null,
                OutputPartsJson = null,
                LastStreamSequence = 0,
                UserScore = null,
                PrimaryErrorMessage = null,
                Version = 3,
                CreatedAtUtc = 1,
                StartedAtUtc = 1,
                PrimaryCompletedAtUtc = null,
                UpdatedAtUtc = 1
            };

        private static BenchmarkJudgeAttemptRecord Attempt(BenchmarkEnqueueJudgeAttemptCommand command) =>
            new()
            {
                Id = Guid.NewGuid(),
                RunId = command.RunId,
                Sequence = 1,
                PolicyRevisionId = command.PolicyRevisionId,
                CohortGeneration = 1,
                JudgeRuntimeJson = command.RuntimeJson,
                JudgeExecutionKey = null,
                Status = command.RuntimeJson is null ? BenchmarkJudgeAttemptStatus.Failed : BenchmarkJudgeAttemptStatus.Queued,
                ResultJson = null,
                Score = null,
                ErrorMessage = command.RuntimeUnresolvedReason,
                EnqueuedAtUtc = 1,
                StartedAtUtc = null,
                CompletedAtUtc = null,
                Version = 1
            };

        private static BenchmarkProjectRecord Project(BenchmarkProjectInput input) =>
            new()
            {
                Id = input.Id,
                Name = input.Name,
                CoreTaskJson = input.CoreTaskJson,
                ContextTokens = input.ContextTokens,
                AgentDefinitionId = input.AgentDefinitionId,
                JudgeEnabled = false,
                CurrentJudgePolicyRevisionId = null,
                IsFrozen = false,
                Version = 1,
                CreatedAtUtc = 1,
                UpdatedAtUtc = 1
            };

        private static AgentDefinitionRecord Definition(Guid id, AgentDefinitionKind kind) =>
            new()
            {
                Id = id,
                Name = "Agent",
                Description = null,
                Instructions = "instructions",
                ModelProfile = null,
                ReasoningEffort = null,
                Kind = kind,
                AllowedToolNames = [],
                ToolApprovals = new Dictionary<string, bool>(),
                OrchestrationTopologyJson = null,
                Version = 1,
                CreatedAtUtc = 1,
                UpdatedAtUtc = 1
            };

        private static InstalledModelSnapshot Installed(string modelName, bool carriesProjector)
        {
            var revision = $"v1:{new string('a', count: 64)}";
            InstalledModelPhysicalMember[] members = carriesProjector
                ?
                [
                    Member(modelName, InstalledModelPhysicalMemberRole.Weight),
                    Member($"{modelName}-mmproj", InstalledModelPhysicalMemberRole.Projector)
                ]
                : [Member(modelName, InstalledModelPhysicalMemberRole.Weight)];
            return new InstalledModelSnapshot(modelName,
                revision,
                [],
                revision,
                members,
                revision,
                LocalModelOrigin.Imported,
                "llamacpp",
                "map-revision",
                "repo/judge",
                "revision",
                "Q4_K_M",
                GgufRole.Chat,
                revision);

            InstalledModelPhysicalMember Member(string path, InstalledModelPhysicalMemberRole role) =>
                new(path, role, 12, new string('b', count: 64), $"sha256:{new string('b', count: 64)}:12", [modelName], true, null);
        }

        private sealed class JudgeLease : IBenchmarkInstalledModelLease
        {
            public JudgeLease(InstalledModelSnapshot snapshot)
            {
                Snapshot = snapshot;
            }

            public InstalledModelSnapshot Snapshot { get; }

            public ValueTask DisposeAsync() =>
                ValueTask.CompletedTask;
        }
    }
}
