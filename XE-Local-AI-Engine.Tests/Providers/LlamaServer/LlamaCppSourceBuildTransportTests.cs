namespace XE_Local_AI_Engine.Tests.Providers.LlamaServer;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Endpoints.ModelFit.V1;
using XE_Local_AI_Engine.Client.Endpoints.ModelFit.V1.Mappers;
using XE_Local_AI_Engine.Client.Endpoints.ModelFit.V1.Validators;
using XE_Local_AI_Engine.Client.Hubs;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.ModelFit;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Builders;
using OS = TUnit.Core.Enums.OS;

[Category(TestCategories.Integration)]
public sealed class LlamaCppSourceBuildTransportTests
{
    private const string SourceBuildPrerequisitesRoute = "/api/local/v1/model-fit/llamacpp/source-build/prerequisites";

    private const string SourceBuildRemoveRoute = "/api/local/v1/model-fit/llamacpp/source-build/remove";

    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

    [Test]
    public void Mapper_PreservesBackendAndRevisionIntent()
    {
        var request = new StartLlamaCppSourceBuildRequest
        {
            Backend = LlamaCppSourceBackendDto.Vulkan,
            Source = LlamaCppSourceSelectionDto.Custom,
            Repository = "https://github.com/example/fork",
            Commit = "ABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCD",
            AcknowledgeCustomSourceRisk = true
        };

        var normalized = LlamaCppSourceBuildRequestValidation.Normalize(request.ToContract());

        AssertEx.Equal(LlamaCppSourceBackend.Vulkan, normalized.Backend);
        AssertEx.Equal(LlamaCppSourceSelection.Custom, normalized.Source);
        AssertEx.Equal("abcdefabcdefabcdefabcdefabcdefabcdefabcd", normalized.Commit);
    }

    [Test]
    public void Validator_RejectsCustomSourceWithoutRiskAcknowledgement()
    {
        var validator = new StartLlamaCppSourceBuildRequestValidator();
        var result = validator.Validate(new StartLlamaCppSourceBuildRequest
        {
            Backend = LlamaCppSourceBackendDto.Cpu,
            Source = LlamaCppSourceSelectionDto.Custom,
            Repository = "https://github.com/example/fork",
            AcknowledgeCustomSourceRisk = false
        });

        AssertEx.False(result.IsValid);
    }

    [Test]
    public void PrerequisiteValidator_RejectsUndefinedBackend()
    {
        var validator = new GetLlamaCppSourceBuildPrerequisitesRequestValidator();
        var result = validator.Validate(new GetLlamaCppSourceBuildPrerequisitesRequest
        {
            Backend = (LlamaCppSourceBackendDto)99
        });

        AssertEx.False(result.IsValid);
    }

    [Test]
    [Arguments(LlamaCppSourceBuildStartOutcome.AlreadyRunning, "already-building", 0)]
    [Arguments(LlamaCppSourceBuildStartOutcome.InsufficientDisk, "disk", 0)]
    [Arguments(LlamaCppSourceBuildStartOutcome.MissingPrerequisites, "prerequisites", 0)]
    [Arguments(LlamaCppSourceBuildStartOutcome.ProcessesRunning, "processes-running", 3)]
    [Arguments(LlamaCppSourceBuildStartOutcome.RuntimeBusy, "runtime-busy", 0)]
    public async Task StartEndpoint_MapsTypedAdmissionWithoutDuplicatingProbes(LlamaCppSourceBuildStartOutcome outcome,
        string expectedReason,
        int runningProcessCount)
    {
        if (OperatingSystem.IsWindows())
        {
            // The endpoint short-circuits with reason "not-linux" before it consults the service, so the substituted
            // admission outcome never reaches the response and every parameterised case reads back the same reason.
            Skip.Test("The source-build endpoint refuses with 'not-linux' before admission mapping runs.");
        }

        var service = Substitute.For<ILlamaCppSourceBuildService>();
        service.StartAsync(Arg.Any<LlamaCppSourceBuildRequest>(), Arg.Any<CancellationToken>())
               .Returns(new LlamaCppSourceBuildStartResult
               {
                   Outcome = outcome,
                   RunningProcessCount = runningProcessCount
               });
        var prerequisiteProbe = Substitute.For<ILlamaCppSourceBuildPrerequisiteProbe>();
        var supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
        await using var factory = new TestServerWebAppFactory
        {
            EnableDevelopmentMode = true,
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<ILlamaCppSourceBuildService>();
                services.AddSingleton(service);
                services.RemoveAll<ILlamaCppSourceBuildPrerequisiteProbe>();
                services.AddSingleton(prerequisiteProbe);
                services.RemoveAll<ILlamaServerProcessSupervisor>();
                services.AddSingleton(supervisor);
            }
        };
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/local/v1/model-fit/llamacpp/source-build")
        {
            Content = JsonContent.Create(new StartLlamaCppSourceBuildRequest
            {
                Backend = LlamaCppSourceBackendDto.Cpu,
                Source = LlamaCppSourceSelectionDto.Official,
                AcknowledgeCustomSourceRisk = false
            })
        };
        factory.AddNodeBearerToken(request);

        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        AssertEx.Equal(expectedReason, body.RootElement.GetProperty("reason").GetString());
        if (outcome == LlamaCppSourceBuildStartOutcome.ProcessesRunning)
        {
            AssertEx.Equal(runningProcessCount, body.RootElement.GetProperty("runningProcessCount").GetInt32());
        }

        await service.Received(1).StartAsync(Arg.Any<LlamaCppSourceBuildRequest>(), Arg.Any<CancellationToken>());
        await prerequisiteProbe.DidNotReceiveWithAnyArgs().ProbeAsync(default, default);
        _ = supervisor.DidNotReceiveWithAnyArgs().CountRunningProcesses();
        await supervisor.DidNotReceiveWithAnyArgs().AcquireRuntimeMutationLeaseOrNullAsync(default);
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task StartEndpoint_WhenKeepModelWarmEnabled_BlocksBeforeStartingBuild()
    {
        var service = Substitute.For<ILlamaCppSourceBuildService>();
        var runtimeSettings = StubNodeRuntimeSettings.Create()
                                                     .WithKeepModelWarm(enabled: true, modelName: "model-a")
                                                     .Build();
        await using var factory = new TestServerWebAppFactory
        {
            EnableDevelopmentMode = true,
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<ILlamaCppSourceBuildService>();
                services.AddSingleton(service);
                services.RemoveAll<INodeRuntimeSettings>();
                services.AddSingleton(runtimeSettings);
            }
        };
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/local/v1/model-fit/llamacpp/source-build")
        {
            Content = JsonContent.Create(new StartLlamaCppSourceBuildRequest
            {
                Backend = LlamaCppSourceBackendDto.Cpu,
                Source = LlamaCppSourceSelectionDto.Official,
                AcknowledgeCustomSourceRisk = false
            })
        };
        factory.AddNodeBearerToken(request);

        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        AssertEx.Equal("keep-model-warm-enabled", body.RootElement.GetProperty("reason").GetString());
        AssertEx.Contains(body.RootElement.GetProperty("message").GetString()!, "Disable Keep Model Warm", StringComparison.Ordinal);
        await service.DidNotReceive().StartAsync(Arg.Any<LlamaCppSourceBuildRequest>(), Arg.Any<CancellationToken>());
    }

    /// <summary>A body missing a required member names the member, never the request DTO's CLR type.</summary>
    [Test]
    public async Task StartEndpoint_WhenARequiredMemberIsMissing_NamesTheMemberNotTheClrType()
    {
        await using var factory = new TestServerWebAppFactory
        {
            EnableDevelopmentMode = true
        };
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/local/v1/model-fit/llamacpp/source-build")
        {
            Content = new StringContent("{\"backend\":\"cpu\",\"source\":\"official\"}", Encoding.UTF8, "application/json")
        };
        factory.AddNodeBearerToken(request);

        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        AssertEx.Contains(body, "The request body is missing required properties: 'acknowledgeCustomSourceRisk'.");
        AssertEx.False(body.Contains("XE_Local_AI_Engine", StringComparison.Ordinal), body);
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task StartEndpoint_OfficialSource_HandsTheServiceAnUnnormalizedRequestAndStarts()
    {
        // Regression: the endpoint must not normalize the request before calling the service, which normalizes again.
        // A second pass sees the repository the FIRST pass selected and rejects it as a client override, so every
        // official-source build would answer 409 {"reason":"prerequisites","message":"The official source repository is
        // selected by the server."}. Assert the endpoint forwards the raw request and that real normalization succeeds.
        var service = Substitute.For<ILlamaCppSourceBuildService>();
        service.StartAsync(Arg.Any<LlamaCppSourceBuildRequest>(), Arg.Any<CancellationToken>())
               .Returns(call =>
               {
                   // Mirrors what the production service does with whatever the endpoint handed it.
                   _ = LlamaCppSourceBuildRequestValidation.Normalize(call.Arg<LlamaCppSourceBuildRequest>());
                   return new LlamaCppSourceBuildStartResult
                   {
                       Outcome = LlamaCppSourceBuildStartOutcome.Started
                   };
               });
        service.GetStatus().Returns(new LlamaCppSourceBuildStatus
        {
            Phase = LlamaCppSourceBuildPhase.Cloning,
            IsRunning = true,
            Terminal = false,
            LogLines = [],
            LogStartSequence = 0,
            SanitizedError = null,
            CurrentBuild = null,
            StartedAtUtc = null,
            CompletedAtUtc = null
        });
        await using var factory = new TestServerWebAppFactory
        {
            EnableDevelopmentMode = true,
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<ILlamaCppSourceBuildService>();
                services.AddSingleton(service);
            }
        };
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/local/v1/model-fit/llamacpp/source-build")
        {
            Content = JsonContent.Create(new StartLlamaCppSourceBuildRequest
            {
                Backend = LlamaCppSourceBackendDto.Cpu,
                Source = LlamaCppSourceSelectionDto.Official,
                AcknowledgeCustomSourceRisk = false
            })
        };
        factory.AddNodeBearerToken(request);

        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        AssertEx.True(body.RootElement.GetProperty("started").GetBoolean());
        await service.Received(1).StartAsync(Arg.Is<LlamaCppSourceBuildRequest>(sourceRequest =>
                sourceRequest.Source == LlamaCppSourceSelection.Official && sourceRequest.Repository == null),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public void RuntimeMapper_PreservesExplicitInstalledSourceSelection()
    {
        var installed = new InstalledRuntimeState("b1", "source", "sha", GpuVariant.Cpu, DateTimeOffset.UtcNow,
            "/managed/source", LlamaCppSourceBuildRequestValidation.OfficialRepository, new string('a', 40),
            LlamaCppSourceRevisionMode.DefaultBranch, null, LlamaCppSourceSelection.Custom);

        var response = LlamaCppUpdateSnapshot.Empty.ToRuntimeStatusResponse(installed, "b1", runningProcessCount: 0, overrideVariant: null, GpuVariant.Cuda);

        AssertEx.Equal(LlamaCppSourceSelectionDto.Custom, response.Installed!.SourceSelection);
    }

    [Test]
    public void RuntimeMapper_ReportsOverrideVariantAsItsWireName()
    {
        var response = LlamaCppUpdateSnapshot.Empty.ToRuntimeStatusResponse(installed: null, "b1", runningProcessCount: 0, GpuVariant.Cuda, GpuVariant.Cuda);

        AssertEx.Equal("cuda", response.OverrideVariant);
    }

    [Test]
    public void StatusMapper_PreservesLogStartSequence()
    {
        var status = new LlamaCppSourceBuildStatus
        {
            Phase = LlamaCppSourceBuildPhase.Building,
            IsRunning = true,
            Terminal = false,
            LogLines = ["line"],
            LogStartSequence = 37,
            SanitizedError = null,
            CurrentBuild = null,
            StartedAtUtc = null,
            CompletedAtUtc = null
        };

        var response = status.ToResponse();

        AssertEx.Equal(expected: 37L, response.LogStartSequence);
        AssertEx.Equal("line", response.LogLines.Single());
    }

    [Test]
    public async Task Remove_AcquiresLeaseChecksProcessesRemovesAndDisposesInOrder()
    {
        var order = new List<string>();
#pragma warning disable CA2000 // Ownership transfers through the supervisor to the guard's TryRemoveAsync, which disposes the lease.
        var lease = new RecordingMutationLease(order);
#pragma warning restore CA2000
        var supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
        supervisor.AcquireRuntimeMutationLeaseOrNullAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            order.Add("acquire");
            return Task.FromResult<ILlamaServerRuntimeMutationLease?>(lease);
        });
        supervisor.CountRunningProcesses().Returns(_ =>
        {
            order.Add("count");
            return 0;
        });
        var binaryManager = Substitute.For<ILlamaCppBinaryManager>();
        var activity = Substitute.For<ILlamaCppSourceBuildActivity>();
        binaryManager.RemoveSourceBuildAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            order.Add("remove");
            return Task.CompletedTask;
        });

        var (removed, _, _) =
            await LlamaCppRuntimeOrchestrationService.TryRemoveAsync(supervisor,
                activity,
                binaryManager.RemoveSourceBuildAsync,
                CancellationToken.None);

        AssertEx.True(removed);
        AssertEx.Equal("acquire|count|remove|dispose", string.Join('|', order));
    }

    [Test]
    public async Task Remove_WhenLeaseCannotBeAcquired_ReturnsConflictSeamWithoutDeleting()
    {
        var supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
        supervisor.AcquireRuntimeMutationLeaseOrNullAsync(Arg.Any<CancellationToken>())
                  .Returns(Task.FromResult<ILlamaServerRuntimeMutationLease?>(null));
        supervisor.CountRunningProcesses().Returns(1);
        var binaryManager = Substitute.For<ILlamaCppBinaryManager>();
        var activity = Substitute.For<ILlamaCppSourceBuildActivity>();

        var (removed, runningProcessCount, _) =
            await LlamaCppRuntimeOrchestrationService.TryRemoveAsync(supervisor,
                activity,
                binaryManager.RemoveSourceBuildAsync,
                CancellationToken.None);

        AssertEx.False(removed);
        AssertEx.Equal(expected: 1, runningProcessCount);
        await binaryManager.DidNotReceiveWithAnyArgs().RemoveSourceBuildAsync(default);
    }

    [Test]
    public async Task Remove_WhenBuildIsActive_FailsBeforeLeaseWithoutDeleting()
    {
        var supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
        var binaryManager = Substitute.For<ILlamaCppBinaryManager>();
        var activity = Substitute.For<ILlamaCppSourceBuildActivity>();
        activity.ActiveBuildId.Returns(Guid.NewGuid());

        var (removed, _, buildActive) =
            await LlamaCppRuntimeOrchestrationService.TryRemoveAsync(supervisor,
                activity,
                binaryManager.RemoveSourceBuildAsync,
                CancellationToken.None);

        AssertEx.False(removed);
        AssertEx.True(buildActive);
        await supervisor.DidNotReceiveWithAnyArgs().AcquireRuntimeMutationLeaseOrNullAsync(default);
        await binaryManager.DidNotReceiveWithAnyArgs().RemoveSourceBuildAsync(default);
    }

    [Test]
    public async Task Remove_WhenBuildStartsWhileLeaseIsAcquired_RechecksAndDoesNotDelete()
    {
#pragma warning disable CA2000 // Ownership transfers through the supervisor to the guard's TryRemoveAsync, which disposes the lease.
        var lease = new RecordingMutationLease([]);
#pragma warning restore CA2000
        var supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
        supervisor.AcquireRuntimeMutationLeaseOrNullAsync(Arg.Any<CancellationToken>())
                  .Returns(Task.FromResult<ILlamaServerRuntimeMutationLease?>(lease));
        var binaryManager = Substitute.For<ILlamaCppBinaryManager>();
        var activity = Substitute.For<ILlamaCppSourceBuildActivity>();
        activity.ActiveBuildId.Returns((Guid?)null, Guid.NewGuid());

        var (removed, _, buildActive) =
            await LlamaCppRuntimeOrchestrationService.TryRemoveAsync(supervisor,
                activity,
                binaryManager.RemoveSourceBuildAsync,
                CancellationToken.None);

        AssertEx.False(removed);
        AssertEx.True(buildActive);
        await binaryManager.DidNotReceiveWithAnyArgs().RemoveSourceBuildAsync(default);
    }

    [Test]
    public async Task Publisher_ProjectsEveryBuildOntoTheSourceBuildHubWireShape()
    {
        object? genericPayload = null;
        var genericProxy = Substitute.For<IClientProxy>();
        var genericClients = Substitute.For<IHubClients>();
        genericClients.All.Returns(genericProxy);
        var genericHub = Substitute.For<IHubContext<LlamaCppSourceBuildHub>>();
        genericHub.Clients.Returns(genericClients);
        var publisher = new LlamaCppSourceBuildEventPublisher(genericHub);
        genericProxy.SendCoreAsync(LlamaCppSourceBuildHubEvents.StatusChanged, Arg.Any<object?[]>(), Arg.Any<CancellationToken>())
                    .Returns(callInfo =>
                    {
                        genericPayload = callInfo.ArgAt<object?[]>(1)[0];
                        return Task.CompletedTask;
                    });

        var buildId = Guid.Parse("11111111-1111-4111-8111-111111111111");
        var custom = new LlamaCppSourceBuildDescriptor
        {
            Variant = GpuVariant.Cpu,
            Source = LlamaCppSourceSelection.Custom,
            Repository = "https://github.com/example/fork",
            RevisionMode = LlamaCppSourceRevisionMode.DefaultBranch,
            RequestedCommit = null,
            ResolvedCommit = new string('a', 40),
            BuildId = buildId
        };
        await publisher.PublishStatusAsync(new LlamaCppSourceBuildStatusEvent
        {
            Phase = "Building",
            AppendedLogLines = [],
            AppendedLogStartSequence = 41,
            Terminal = false,
            SanitizedError = null,
            CurrentBuild = custom
        });

        await genericProxy.Received(1).SendCoreAsync(LlamaCppSourceBuildHubEvents.StatusChanged, Arg.Any<object?[]>(), Arg.Any<CancellationToken>());
        var payloadJson = JsonSerializer.Serialize(genericPayload, genericPayload!.GetType(), WebJsonOptions);
        using var payload = JsonDocument.Parse(payloadJson);
        var currentBuild = payload.RootElement.GetProperty("currentBuild");
        AssertEx.Equal(buildId, currentBuild.GetProperty("buildId").GetGuid());
        AssertEx.Equal("cpu", currentBuild.GetProperty("backend").GetString());
        AssertEx.Equal("custom", currentBuild.GetProperty("source").GetString());
        AssertEx.Equal("defaultBranch", currentBuild.GetProperty("revisionMode").GetString());
        AssertEx.Equal(expected: 41L, payload.RootElement.GetProperty("appendedLogStartSequence").GetInt64());

        var legacy = new LlamaCppSourceBuildDescriptor
        {
            Variant = GpuVariant.Cuda,
            Source = LlamaCppSourceSelection.Official,
            Repository = LlamaCppSourceBuildRequestValidation.OfficialRepository,
            RevisionMode = LlamaCppSourceRevisionMode.EnginePinned,
            RequestedCommit = null,
            ResolvedCommit = LlamaCppReleasePins.PinnedSourceCommitSha
        };
        await publisher.PublishStatusAsync(new LlamaCppSourceBuildStatusEvent
        {
            Phase = "Building",
            AppendedLogLines = ["line"],
            AppendedLogStartSequence = 42,
            Terminal = false,
            SanitizedError = null,
            CurrentBuild = legacy
        });

        // A pinned-official CUDA build is not special-cased: it reaches the same hub under the same event name.
        await genericProxy.Received(2).SendCoreAsync(LlamaCppSourceBuildHubEvents.StatusChanged, Arg.Any<object?[]>(), Arg.Any<CancellationToken>());
        var legacyJson = JsonSerializer.Serialize(genericPayload, genericPayload.GetType(), WebJsonOptions);
        using var legacyPayload = JsonDocument.Parse(legacyJson);
        AssertEx.Equal("cuda", legacyPayload.RootElement.GetProperty("currentBuild").GetProperty("backend").GetString());
        AssertEx.Equal("official", legacyPayload.RootElement.GetProperty("currentBuild").GetProperty("source").GetString());
    }

    [Test]
    public async Task SourceBuildPrerequisitesEndpoint_RefusesAnUndefinedBackendWithoutProbing()
    {
        // The refusal comes from the query BINDER, not from the request validator: an out-of-range value never binds to
        // the enum, so nothing undefined ever reaches the validator's Enum.IsDefined rule over HTTP (which is why
        // PrerequisiteValidator_RejectsUndefinedBackend above exercises that rule directly). Assert the problem names
        // the offending query parameter — the client maps the refusal by name, not by the binder's wording.
        var probe = Substitute.For<ILlamaCppSourceBuildPrerequisiteProbe>();

        var (status, body) = await SendOperatorRequestAsync(HttpMethod.Get,
            SourceBuildPrerequisitesRoute + "?backend=99",
            services => ReplaceSingleton(services, probe));

        AssertEx.Equal(HttpStatusCode.BadRequest, status);
        using var problem = JsonDocument.Parse(body);
        AssertEx.Equal("backend", problem.RootElement.GetProperty("errors")[0].GetProperty("name").GetString());
        await probe.DidNotReceiveWithAnyArgs().ProbeAsync(default, default);
    }

    [Test]
    public async Task SourceBuildPrerequisitesEndpoint_EchoesTheRequestedBackendWithTheReport()
    {
        var probe = Substitute.For<ILlamaCppSourceBuildPrerequisiteProbe>();
        probe.ProbeAsync(LlamaCppSourceBackend.Vulkan, Arg.Any<CancellationToken>())
             .Returns(new SourceBuildPrerequisiteReport
             {
                 CanBuild = true,
                 Items =
                 [
                     new SourceBuildPrerequisiteRow
                     {
                         Key = "cmake",
                         Satisfied = true,
                         Detail = "4.0.1"
                     },
                     new SourceBuildPrerequisiteRow
                     {
                         Key = "vulkan-sdk",
                         Satisfied = true,
                         Detail = "1.4"
                     }
                 ]
             });

        var (status, body) = await SendOperatorRequestAsync(HttpMethod.Get,
            SourceBuildPrerequisitesRoute + "?backend=vulkan",
            services => ReplaceSingleton(services, probe));

        AssertEx.Equal(HttpStatusCode.OK, status);
        using var payload = JsonDocument.Parse(body);
        AssertEx.Equal("vulkan", payload.RootElement.GetProperty("backend").GetString());
        AssertEx.True(payload.RootElement.GetProperty("canBuild").GetBoolean());
        var items = payload.RootElement.GetProperty("items");
        AssertEx.Equal(expected: 2, items.GetArrayLength());
        AssertEx.Equal("cmake", items[0].GetProperty("key").GetString());
        AssertEx.True(items[0].GetProperty("satisfied").GetBoolean());
        await probe.Received(1).ProbeAsync(LlamaCppSourceBackend.Vulkan, Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(SourceBuildRemoveRoute)]
    public async Task RemoveEndpoints_WhenKeepModelWarmEnabled_BlockBeforeTheRemoveGate(string route)
    {
        var runtimeSettings = StubNodeRuntimeSettings.Create()
                                                     .WithKeepModelWarm(enabled: true, modelName: "model-a")
                                                     .Build();
        var supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
        supervisor.CountRunningProcesses().Returns(2);
        var cacheInvalidator = Substitute.For<ILocalChatClientCacheInvalidator>();

        var (status, body) = await SendOperatorRequestAsync(HttpMethod.Post,
            route,
            services =>
            {
                ReplaceSingleton(services, runtimeSettings);
                ReplaceSingleton(services, supervisor);
                ReplaceSingleton(services, cacheInvalidator);
            });

        AssertEx.Equal(HttpStatusCode.Conflict, status);
        using var blocked = JsonDocument.Parse(body);
        AssertEx.Equal("keep-model-warm-enabled", blocked.RootElement.GetProperty("reason").GetString());
        AssertEx.Equal(expected: 2, blocked.RootElement.GetProperty("runningProcessCount").GetInt32());
        AssertEx.Contains(blocked.RootElement.GetProperty("message").GetString()!, "Disable Keep Model Warm", StringComparison.Ordinal);
        // The gate is never entered, so no mutation lease is taken and no cached chat client is dropped.
        await supervisor.DidNotReceiveWithAnyArgs().AcquireRuntimeMutationLeaseOrNullAsync(default);
        cacheInvalidator.DidNotReceive().ClearClientCache(Arg.Any<string>());
    }

    [Test]
    [Arguments(SourceBuildRemoveRoute)]
    public async Task RemoveEndpoints_WhenTheGatePasses_DropTheChatClientCacheAndReturnTheRecomposedStatus(string route)
    {
#pragma warning disable CA2000 // Ownership transfers through the supervisor to the shared remove gate, which disposes the lease.
        var lease = new RecordingMutationLease([]);
#pragma warning restore CA2000
        var supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
        supervisor.AcquireRuntimeMutationLeaseOrNullAsync(Arg.Any<CancellationToken>())
                  .Returns(Task.FromResult<ILlamaServerRuntimeMutationLease?>(lease));
        supervisor.CountRunningProcesses().Returns(0);
        var installedRuntimeStore = Substitute.For<IInstalledRuntimeStore>();
        installedRuntimeStore.ReadAsync(Arg.Any<CancellationToken>())
                             .Returns(new InstalledRuntimeState("b9999",
                                 "(source-build:cuda)",
                                 new string('a', 64),
                                 GpuVariant.Cuda,
                                 DateTimeOffset.UnixEpoch,
                                 "/managed/source"));
        var cacheInvalidator = Substitute.For<ILocalChatClientCacheInvalidator>();
        // Substituted so the gate's removal stays in memory: the real manager deletes the managed build tree under the
        // shared user-level cache root, which no test may touch. Which member each route removes through is already
        // pinned by the static remove-gate tests above.
        var binaryManager = Substitute.For<ILlamaCppBinaryManager>();

        var (status, body) = await SendOperatorRequestAsync(HttpMethod.Post,
            route,
            services =>
            {
                ReplaceSingleton(services, StubNodeRuntimeSettings.Create().Build());
                ReplaceSingleton(services, supervisor);
                ReplaceSingleton(services, installedRuntimeStore);
                ReplaceSingleton(services, binaryManager);
                ReplaceSingleton(services, cacheInvalidator);
            });

        AssertEx.Equal(HttpStatusCode.OK, status);
        var payload = AssertEx.NotNull(JsonSerializer.Deserialize<LlamaCppRuntimeStatusResponse>(body, WebJsonOptions));
        AssertEx.Equal("b9999", AssertEx.NotNull(payload.Installed).Tag);
        AssertEx.True(payload.IsSourceBuild);
        AssertEx.Equal(StoredNodeSettings.DefaultRecommendedLlamaCppTag, payload.RecommendedTag);
        AssertEx.Equal(expected: 0, payload.RunningProcessCount);
        // A cached deferred chat client still points at the removed binary's endpoint until this runs.
        cacheInvalidator.Received(1).ClearClientCache("rt:llamacpp/");
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendOperatorRequestAsync(HttpMethod method,
        string route,
        Action<IServiceCollection> configureServices)
    {
        await using var factory = new TestServerWebAppFactory
        {
            EnableDevelopmentMode = true,
            ConfigureAdditionalTestServices = configureServices
        };
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(method, route);
        factory.AddNodeBearerToken(request);

        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static void ReplaceSingleton<TService>(IServiceCollection services, TService instance)
        where TService : class
    {
        services.RemoveAll<TService>();
        services.AddSingleton(instance);
    }

    private sealed class RecordingMutationLease : ILlamaServerRuntimeMutationLease
    {
        private readonly List<string> _order;

        public RecordingMutationLease(List<string> order)
        {
            _order = order;
        }

        public ValueTask DisposeAsync()
        {
            _order.Add("dispose");
            return ValueTask.CompletedTask;
        }
    }
}
