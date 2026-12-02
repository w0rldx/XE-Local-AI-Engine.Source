namespace XE_Local_AI_Engine.Tests.Benchmarks;

using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Benchmarks;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Tests.Testing;

[Category(TestCategories.Unit)]
public sealed class BenchmarkCapacityAdmissionTests
{
    [Test]
    public async Task Admit_WhenTheModelIsNotInstalled_FailsOnTheFirstDecisionWithoutACapacityClaim()
    {
        const string notInstalled = "Model 'absent' is not installed on this node.";
        var capacity = Substitute.For<ICapacityService>();
        capacity.DecideAsync(Arg.Any<CapacityRequest>(), Arg.Any<CancellationToken>()).Returns(new CapacityDecision
        {
            Verdict = CapacityVerdict.RejectInsufficient,
            Reason = notInstalled,
            IsNotInstalled = true
        });
        var budget = new BenchmarkWaitBudget(new BenchmarkAdmissionRetry
        {
            MaxRetries = 3,
            Interval = TimeSpan.Zero
        });

        var exception = await AssertEx.ThrowsAsync<BenchmarkExecutionException>(() => BenchmarkCapacityAdmission.AdmitAsync(capacity,
            new CapacityRequest
            {
                ModelName = "absent",
                Role = ModelRole.Chat
            },
            new BenchmarkAdmissionContext
            {
                RunId = Guid.NewGuid(),
                Phase = "primary",
                RequestedContextTokens = 8192,
                KvCacheType = "f16",
                RejectedMessage = "The benchmark could not reserve enough local model memory."
            },
            budget,
            NullLogger.Instance,
            CancellationToken.None));

        AssertEx.Equal(notInstalled, exception.Message);
        AssertEx.Equal(3, budget.Remaining);
        await capacity.Received(1).DecideAsync(Arg.Any<CapacityRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Admit_HandsCapacityTheLlamaRoutingId_SoACloudNameNeverExemptsTheRun()
    {
        var capacity = Substitute.For<ICapacityService>();
        capacity.DecideAsync(Arg.Any<CapacityRequest>(), Arg.Any<CancellationToken>()).Returns(new CapacityDecision
        {
            Verdict = CapacityVerdict.Allow,
            Reason = "Capacity available."
        });

        _ = await BenchmarkCapacityAdmission.AdmitAsync(capacity,
            new CapacityRequest
            {
                ModelName = "org/model-GGUF:Q4_K_M",
                Role = ModelRole.Chat,
                RequiredContextTokens = 4096
            },
            new BenchmarkAdmissionContext
            {
                RunId = Guid.NewGuid(),
                Phase = "primary",
                RequestedContextTokens = 4096,
                KvCacheType = "f16",
                RejectedMessage = "The benchmark could not reserve enough local model memory."
            },
            new BenchmarkWaitBudget(new BenchmarkAdmissionRetry
            {
                MaxRetries = 0,
                Interval = TimeSpan.Zero
            }),
            NullLogger.Instance,
            CancellationToken.None);

        await capacity.Received(1).DecideAsync(Arg.Is<CapacityRequest>(request => request.ModelName == "rt:llamacpp/org/model-GGUF:Q4_K_M"
                                                                                  && request.RequiredContextTokens == 4096), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Admit_WhenACloudDeploymentSharesTheKeyUnderAMemoryShortfall_IsStillRefused()
    {
        // Capacity admits the bare key as a cloud name and refuses the routing id on memory: only the routing id may reach it.
        var capacity = Substitute.For<ICapacityService>();
        capacity.DecideAsync(Arg.Is<CapacityRequest>(request => request.ModelName == "org/model-GGUF:Q4_K_M"), Arg.Any<CancellationToken>())
                .Returns(new CapacityDecision
                {
                    Verdict = CapacityVerdict.Allow,
                    Reason = "Cloud provider selected; no local capacity needed."
                });
        capacity.DecideAsync(Arg.Is<CapacityRequest>(request => request.ModelName == "rt:llamacpp/org/model-GGUF:Q4_K_M"), Arg.Any<CancellationToken>())
                .Returns(new CapacityDecision
                {
                    Verdict = CapacityVerdict.RejectInsufficient,
                    Reason = "not enough free memory for another model"
                });

        await AssertEx.ThrowsAsync<BenchmarkExecutionException>(() => BenchmarkCapacityAdmission.AdmitAsync(capacity,
            new CapacityRequest
            {
                ModelName = "org/model-GGUF:Q4_K_M",
                Role = ModelRole.Chat
            },
            new BenchmarkAdmissionContext
            {
                RunId = Guid.NewGuid(),
                Phase = "primary",
                RequestedContextTokens = 4096,
                KvCacheType = "f16",
                RejectedMessage = "The benchmark could not reserve enough local model memory."
            },
            new BenchmarkWaitBudget(new BenchmarkAdmissionRetry
            {
                MaxRetries = 0,
                Interval = TimeSpan.Zero
            }),
            NullLogger.Instance,
            CancellationToken.None));
    }
}
