namespace XE_Local_AI_Engine.Tests.Training.Runs;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Common;
using XE_Local_AI_Engine.Client.Services.Training.Datasets;
using XE_Local_AI_Engine.Client.Services.Training.Runs;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     Run creation against the real stores and the real canonical export writer. The freeze is the point: what a run
///     trained on has to stay answerable after the dataset moves on, which is a claim only a real store can support.
/// </summary>
[Category(TestCategories.Integration)]
public sealed class TrainingRunServiceTests : IDisposable
{
    private readonly IJobCreatedPublisher _jobCreated = Substitute.For<IJobCreatedPublisher>();
    private readonly TrainingRunEventBuffer _events = new(Options.Create(new TrainingRunEventBufferOptions()));
    private readonly FixedNodeSqliteKeyHolder _keyHolder = new(RandomNumberGenerator.GetBytes(32));
    private readonly string _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        _keyHolder.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Test]
    public async Task RunCreate_WithoutLicenseConfirmation_IsRejectedAndQueuesNothing()
    {
        await using var provider = await BuildProviderAsync(Guid.NewGuid().ToString("N"));
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var fixture = await SeedAsync(context);
        var service = BuildService(context);

        var rejection = await AssertEx.ThrowsAsync<TrainingRunRejectedException>(() =>
            service.CreateAsync(new CreateTrainingRunCommand
            {
                DatasetId = fixture.DatasetId,
                ExpectedDatasetVersion = fixture.DatasetVersion,
                BaseArtifactId = fixture.BaseArtifactId,
                LicenseConfirmed = false
            }));

        AssertEx.True(rejection.Message.Contains("licensing", StringComparison.OrdinalIgnoreCase), "The refusal has to name the licensing gate.");
        var runStore = new TrainingRunStore(context, TimeProvider.System);
        AssertEx.Equal(expected: 0, (await runStore.ListAsync(new TrainingRunQuery
            {
                Page = 1,
                PageSize = 50
            })).TotalCount,
            "A refused creation must leave no run behind.");
        AssertEx.Null(await runStore.ClaimNextAsync(), "A refused creation must queue nothing for the consumer to pick up.");
        AssertEx.False(Directory.Exists(Path.Combine(_root, "training", "datasets", fixture.DatasetId.ToString(), "frozen")),
            "A refused creation must not leave a frozen copy on disk either.");
        await _jobCreated.DidNotReceiveWithAnyArgs().PublishCreatedAsync(default, Guid.Empty, default);
    }

    [Test]
    public async Task RunCreate_WithAStaleDatasetVersion_IsRefusedAndLeavesNoOrphanFreeze()
    {
        await using var provider = await BuildProviderAsync(Guid.NewGuid().ToString("N"));
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var fixture = await SeedAsync(context);
        var service = BuildService(context);

        // The wizard's confirmation dialog was opened before somebody edited a sample.
        _ = await AssertEx.ThrowsAsync<TrainingConflictException>(() =>
            service.CreateAsync(new CreateTrainingRunCommand
            {
                DatasetId = fixture.DatasetId,
                ExpectedDatasetVersion = fixture.DatasetVersion + 1,
                BaseArtifactId = fixture.BaseArtifactId,
                LicenseConfirmed = true
            }));

        var frozenDirectory = Path.Combine(_root, "training", "datasets", fixture.DatasetId.ToString(), "frozen");
        AssertEx.True(!Directory.Exists(frozenDirectory) || Directory.GetFiles(frozenDirectory).Length == 0,
            "The freeze is only meaningful behind a run; an orphan copy is dead plaintext at rest.");
    }

    [Test]
    public async Task RunCreate_WhenTheHoldoutWouldBeEmpty_IsRejectedWithTheCountsAndLeavesNothingBehind()
    {
        // Three samples sharing one prompt form one group, which can only train. Such a run is refused, since it could
        // only dead-end later: evaluation refuses an empty hold-out, so its artifacts could never pass the quality gate.
        await using var provider = await BuildProviderAsync(Guid.NewGuid().ToString("N"));
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var fixture = await SeedAsync(context, sampleCount: 3, sharedPrompt: "the same question");
        var service = BuildService(context);

        var rejection = await AssertEx.ThrowsAsync<TrainingRunRejectedException>(() =>
            service.CreateAsync(new CreateTrainingRunCommand
            {
                DatasetId = fixture.DatasetId,
                ExpectedDatasetVersion = fixture.DatasetVersion,
                BaseArtifactId = fixture.BaseArtifactId,
                LicenseConfirmed = true
            }));

        AssertEx.Equal(TrainingRunService.HoldoutTooSmallMessage(3), rejection.Message);
        AssertEx.Contains(rejection.Message, "has 3 usable samples");
        AssertEx.Contains(rejection.Message, "at least one sample kind needs two distinct prompts");
        var runStore = new TrainingRunStore(context, TimeProvider.System);
        AssertEx.Null(await runStore.ClaimNextAsync(), "A refused creation must queue nothing.");
        var frozenDirectory = Path.Combine(_root, "training", "datasets", fixture.DatasetId.ToString(), "frozen");
        AssertEx.True(!Directory.Exists(frozenDirectory) || Directory.GetFiles(frozenDirectory).Length == 0,
            "A refused creation must not leave a frozen copy on disk.");
    }

    [Test]
    public async Task RunCreate_ABadSampleTheSplitWouldHoldOut_StaysInTheFileButJoinsNeitherSide()
    {
        // Five samples at a quarter: the every-Nth pick takes index 0, which is the Bad one.
        await using var provider = await BuildProviderAsync(Guid.NewGuid().ToString("N"));
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var fixture = await SeedAsync(context, sampleCount: 5, badCount: 1);
        var service = BuildService(context);
        var samples = await new TrainingDatasetStore(context, TimeProvider.System).ListAllSamplesAsync(fixture.DatasetId);
        var bad = samples.Single(sample => sample.Label == TrainingSampleLabel.Bad);
        AssertEx.True(TrainingRunService.Split(samples, holdoutFraction: 0.25).Holdout.Contains(bad.Id),
            "Precondition: without the label filter the split holds the Bad sample out.");

        var run = await service.CreateAsync(new CreateTrainingRunCommand
        {
            DatasetId = fixture.DatasetId,
            ExpectedDatasetVersion = fixture.DatasetVersion,
            BaseArtifactId = fixture.BaseArtifactId,
            LicenseConfirmed = true
        });

        var freeze = ReadFreeze(run);
        AssertEx.False(freeze.HoldoutSampleIds.Contains(bad.Id), "A Bad sample would be scored as the target answer.");
        AssertEx.False(freeze.TrainSampleIds.Contains(bad.Id), "The split covers only usable samples.");
        AssertEx.Equal(expected: 1, freeze.HoldoutSampleIds.Count);
        AssertEx.Equal(expected: 3, freeze.TrainSampleIds.Count);
        // The coverage is stored on the freeze, over the eligible samples only.
        AssertEx.Equal(new TrainingSplitKindCoverageV1
            {
                Kind = "tool-call",
                Samples = 4,
                Groups = 4,
                Train = 3,
                Holdout = 1
            },
            freeze.SplitCoverage.Single());
        AssertEx.Empty(freeze.SplitWarnings);
        var plaintext = await BuildWorkspace().ReadFrozenDatasetAsync(fixture.DatasetId, freeze.FreezeId, CancellationToken.None);
        var lines = FrozenTrainingCorpus.Read(plaintext.Span, freeze);
        AssertEx.Equal(expected: 5, lines.Count, "The frozen file stays the canonical export, Bad rows included.");
        AssertEx.Equal(TrainingSampleLabel.Bad, lines.Single(line => line.Id == bad.Id).Label);
    }

    [Test]
    public async Task RunCreate_WhenEverySampleIsBad_IsRefusedWithItsOwnMessage()
    {
        await using var provider = await BuildProviderAsync(Guid.NewGuid().ToString("N"));
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var fixture = await SeedAsync(context, sampleCount: 8, badCount: 8);
        var service = BuildService(context);

        var rejection = await AssertEx.ThrowsAsync<TrainingRunRejectedException>(() =>
            service.CreateAsync(new CreateTrainingRunCommand
            {
                DatasetId = fixture.DatasetId,
                ExpectedDatasetVersion = fixture.DatasetVersion,
                BaseArtifactId = fixture.BaseArtifactId,
                LicenseConfirmed = true
            }));

        AssertEx.Equal(TrainingRunService.NoEligibleSamplesMessage, rejection.Message);
        AssertEx.Null(await new TrainingRunStore(context, TimeProvider.System).ClaimNextAsync(), "A refused creation must queue nothing.");
        var frozenDirectory = Path.Combine(_root, "training", "datasets", fixture.DatasetId.ToString(), "frozen");
        AssertEx.True(!Directory.Exists(frozenDirectory) || Directory.GetFiles(frozenDirectory).Length == 0,
            "A refused creation must not leave a frozen copy on disk.");
    }

    [Test]
    [Arguments("")]
    [Arguments("null")]
    [Arguments("""{"parts":[null]}""")]
    [Arguments("""{"parts":[{"kind":"user","sequence":0,"content":"hi"},null]}""")]
    [Arguments("""{"parts":null}""")]
    [Arguments("""{"parts":[{"sequence":0,"content":"hi"}]}""")]
    [Arguments("""{"parts":{"kind":"user"}}""")]
    [Arguments("""{"parts":[1]}""")]
    [Arguments("{}")]
    [Arguments("""{"schemaVersion":1,"systemInstructions":"s"}""")]
    [Arguments("[]")]
    // A lone surrogate escape in a root member name, read before the part list is found.
    [Arguments("""{"\uD800":1,"parts":[{"kind":"user","sequence":0,"content":"hi"}]}""")]
    public async Task RunCreate_ASampleWhoseContentCannotBeRead_IsRefusedWithoutThrowingOrFreezing(string content)
    {
        await using var provider = await BuildProviderAsync(Guid.NewGuid().ToString("N"));
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var fixture = await SeedAsync(context, sampleCount: 8, lastContent: Encoding.UTF8.GetBytes(content));
        var service = BuildService(context);

        var rejection = await AssertEx.ThrowsAsync<TrainingRunRejectedException>(() =>
            service.CreateAsync(new CreateTrainingRunCommand
            {
                DatasetId = fixture.DatasetId,
                ExpectedDatasetVersion = fixture.DatasetVersion,
                BaseArtifactId = fixture.BaseArtifactId,
                LicenseConfirmed = true
            }));

        AssertEx.Equal(TrainingRunService.UnreadableContentMessage(1), rejection.Message);
        AssertEx.Null(await new TrainingRunStore(context, TimeProvider.System).ClaimNextAsync(), "A refused creation must queue nothing.");
        var frozenDirectory = Path.Combine(_root, "training", "datasets", fixture.DatasetId.ToString(), "frozen");
        AssertEx.True(!Directory.Exists(frozenDirectory) || Directory.GetFiles(frozenDirectory).Length == 0,
            "A refused creation must not leave a frozen copy on disk.");
    }

    [Test]
    public async Task RunCreate_WhenASplitMemberHasNoRowInTheExportedCorpus_IsRefused()
    {
        await using var provider = await BuildProviderAsync(Guid.NewGuid().ToString("N"));
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var fixture = await SeedAsync(context, sampleCount: 8);
        // The export read the dataset a moment before one sample's row existed: every line but the first.
        var full = await new DatasetExportService(new TrainingDatasetStore(context, TimeProvider.System)).ExportAsync(fixture.DatasetId, DatasetExportFormat.Jsonl);
        var export = Substitute.For<IDatasetExportService>();
        _ = export.ExportAsync(fixture.DatasetId, DatasetExportFormat.Jsonl, Arg.Any<CancellationToken>())
                  .Returns(full[(full.IndexOf('\n', StringComparison.Ordinal) + 1)..]);
        var service = BuildService(context, export);

        var rejection = await AssertEx.ThrowsAsync<TrainingRunRejectedException>(() =>
            service.CreateAsync(new CreateTrainingRunCommand
            {
                DatasetId = fixture.DatasetId,
                ExpectedDatasetVersion = fixture.DatasetVersion,
                BaseArtifactId = fixture.BaseArtifactId,
                LicenseConfirmed = true
            }));

        AssertEx.Equal(TrainingRunService.SplitWithoutCorpusRowMessage, rejection.Message);
        AssertEx.Null(await new TrainingRunStore(context, TimeProvider.System).ClaimNextAsync(), "A refused creation must queue nothing.");
    }

    [Test]
    public async Task RunCreate_RecordsThePinnedToolSchemasInOrderOnAV3Freeze()
    {
        const string definition = """
                                  {"schemaVersion":1,"holdoutFraction":0.25,"tools":[
                                    {"name":"weather","description":"Forecast","parameterSchema":"{\"type\":\"object\",\"properties\":{\"city\":{\"type\":\"string\"}}}","requiresApproval":false,"category":"ReadLocal"},
                                    {"name":"clock","description":null,"parameterSchema":null,"requiresApproval":false,"category":"ReadLocal"}]}
                                  """;
        await using var provider = await BuildProviderAsync(Guid.NewGuid().ToString("N"));
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var fixture = await SeedAsync(context, definitionJson: definition);
        var service = BuildService(context);

        var run = await service.CreateAsync(new CreateTrainingRunCommand
        {
            DatasetId = fixture.DatasetId,
            ExpectedDatasetVersion = fixture.DatasetVersion,
            BaseArtifactId = fixture.BaseArtifactId,
            LicenseConfirmed = true
        });

        var freeze = ReadFreeze(run);
        AssertEx.Equal(expected: 3, freeze.SchemaVersion);
        AssertEx.True(freeze.Tools.Select(tool => tool.Name).SequenceEqual(["weather", "clock"]), "The snapshot order is kept.");
        AssertEx.Equal("""{"type":"object","properties":{"city":{"type":"string"}}}""", freeze.Tools[0].ParameterSchema!);
        AssertEx.Null(freeze.Tools[1].ParameterSchema);
        AssertEx.Equal(expected: 0.25, freeze.HoldoutFraction);
    }

    [Test]
    public async Task RunCreate_AfterTheLiveDefinitionDiverges_FreezesThePinnedToolsAndHoldoutFraction()
    {
        const string pinned = """
                              {"schemaVersion":1,"holdoutFraction":0.25,"tools":[
                                {"name":"weather","description":"Forecast","parameterSchema":"{\"type\":\"object\"}","requiresApproval":false,"category":"ReadLocal"}]}
                              """;
        await using var provider = await BuildProviderAsync(Guid.NewGuid().ToString("N"));
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var fixture = await SeedAsync(context, definitionJson: pinned);
        var datasets = new TrainingDatasetStore(context, TimeProvider.System);
        var dataset = AssertEx.NotNull(await datasets.GetDatasetAsync(fixture.DatasetId));
        var live = AssertEx.NotNull(await datasets.GetDefinitionAsync(dataset.DefinitionId));
        _ = await datasets.UpdateDefinitionAsync(live.Id, live.Version, new TrainingDefinitionInput
        {
            Name = live.Name,
            Kind = live.Kind,
            DefinitionJson = Encoding.UTF8.GetBytes("""
                                                    {"schemaVersion":1,"holdoutFraction":0.5,"tools":[
                                                      {"name":"edited_tool","description":"Edited","parameterSchema":null,"requiresApproval":false,"category":"ReadLocal"}]}
                                                    """)
        });
        var service = BuildService(context);

        var run = await service.CreateAsync(new CreateTrainingRunCommand
        {
            DatasetId = fixture.DatasetId,
            ExpectedDatasetVersion = fixture.DatasetVersion,
            BaseArtifactId = fixture.BaseArtifactId,
            LicenseConfirmed = true
        });

        var freeze = ReadFreeze(run);
        AssertEx.Equal("weather", freeze.Tools.Single().Name, "The freeze uses the pinned tools, not the live edit.");
        AssertEx.Equal(expected: 0.25, freeze.HoldoutFraction, "The freeze uses the pinned hold-out share, not the live edit.");
        AssertEx.Equal(expected: 1, freeze.HoldoutSampleIds.Count, "A quarter of four samples is held back, not half.");
    }

    [Test]
    public async Task RunCreate_OnAnUnpinnedDataset_IsRefusedBeforeAnythingIsWritten()
    {
        await using var provider = await BuildProviderAsync(Guid.NewGuid().ToString("N"));
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var fixture = await SeedAsync(context);
        var cleared = await context.Database.ExecuteSqlInterpolatedAsync($"UPDATE training_datasets SET definition_json = NULL WHERE id = {fixture.DatasetId}");
        AssertEx.Equal(expected: 1, cleared, "Precondition: the dataset's pin was removed.");
        var service = BuildService(context);

        var rejection = await AssertEx.ThrowsAsync<TrainingRunRejectedException>(() =>
            service.CreateAsync(new CreateTrainingRunCommand
            {
                DatasetId = fixture.DatasetId,
                ExpectedDatasetVersion = fixture.DatasetVersion,
                BaseArtifactId = fixture.BaseArtifactId,
                LicenseConfirmed = true
            }));

        AssertEx.Equal(DatasetDefinitionService.UnpinnedDatasetReason, rejection.Message);
        AssertEx.False(Directory.Exists(Path.Combine(_root, "training", "datasets", fixture.DatasetId.ToString(), "frozen")),
            "Nothing is written for a dataset whose definition is unknown.");
    }

    [Test]
    public async Task RunCreate_WhenThePinnedDefinitionCarriesANonObjectToolSchema_IsRefusedAtFreezeNamingTheTool()
    {
        // Stored directly, as a definition pinned before the definition-time check existed would be.
        const string pinned = """
                              {"schemaVersion":1,"holdoutFraction":0.25,"tools":[
                                {"name":"weather","description":"Forecast","parameterSchema":"{\"type\":\"object\"}","requiresApproval":false,"category":"ReadLocal"},
                                {"name":"broken_tool","description":"Array root","parameterSchema":"[\"city\"]","requiresApproval":false,"category":"ReadLocal"}]}
                              """;
        await using var provider = await BuildProviderAsync(Guid.NewGuid().ToString("N"));
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var fixture = await SeedAsync(context, definitionJson: pinned);
        var service = BuildService(context);

        var rejection = await AssertEx.ThrowsAsync<TrainingRunRejectedException>(() =>
            service.CreateAsync(new CreateTrainingRunCommand
            {
                DatasetId = fixture.DatasetId,
                ExpectedDatasetVersion = fixture.DatasetVersion,
                BaseArtifactId = fixture.BaseArtifactId,
                LicenseConfirmed = true
            }));

        AssertEx.True(rejection.Message.Contains("'broken_tool'", StringComparison.Ordinal), rejection.Message);
        var runStore = new TrainingRunStore(context, TimeProvider.System);
        AssertEx.Equal(expected: 0, (await runStore.ListAsync(new TrainingRunQuery
            {
                Page = 1,
                PageSize = 50
            })).TotalCount,
            "A refused freeze leaves no run behind.");
        AssertEx.False(Directory.Exists(Path.Combine(_root, "training", "datasets", fixture.DatasetId.ToString(), "frozen")),
            "Nothing is frozen for a definition the evaluation client could not send.");
    }

    /// <summary>
    ///     An unknown run and a finished one are a 404 and a 409 apart, and the
    ///     first cancel of a queued run still terminalizes it.
    /// </summary>
    [Test]
    public async Task Cancel_TellsAnUnknownRunFromAFinishedOne()
    {
        await using var provider = await BuildProviderAsync(Guid.NewGuid().ToString("N"));
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var fixture = await SeedAsync(context);
        var service = BuildService(context);
        var run = await service.CreateAsync(new CreateTrainingRunCommand
        {
            DatasetId = fixture.DatasetId,
            ExpectedDatasetVersion = fixture.DatasetVersion,
            BaseArtifactId = fixture.BaseArtifactId,
            LicenseConfirmed = true
        });

        var published = new List<TrainingRunEvent>();
        _events.EventPublished += (_, args) => published.Add(args.Event);
        await service.CancelAsync(run.Id);

        AssertEx.Equal(TrainingRunStatus.Cancelled, (await service.GetAsync(run.Id)).Status);
        var conflict = await AssertEx.ThrowsAsync<TrainingConflictException>(() => service.CancelAsync(run.Id));
        AssertEx.Equal("RunTerminal", conflict.Code);
        // No executor runs for a queued run, so this is the only end a tab holding the run's group will see.
        var terminal = published.Single();
        AssertEx.Equal(run.Id, terminal.RunId);
        AssertEx.Equal(TrainingRunEventKind.State, terminal.Kind);
        AssertEx.Equal(nameof(TrainingRunStatus.Cancelled), terminal.Payload.State);
        _ = await AssertEx.ThrowsAsync<TrainingNotFoundException>(() => service.CancelAsync(Guid.NewGuid()));
        _ = await AssertEx.ThrowsAsync<TrainingNotFoundException>(() => service.GetAsync(Guid.NewGuid()));
    }

    [Test]
    public async Task DatasetFreeze_EditAfterEnqueue_DoesNotAffectRun()
    {
        await using var provider = await BuildProviderAsync(Guid.NewGuid().ToString("N"));
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var fixture = await SeedAsync(context);
        var service = BuildService(context);
        var workspace = BuildWorkspace();

        var run = await service.CreateAsync(new CreateTrainingRunCommand
        {
            DatasetId = fixture.DatasetId,
            ExpectedDatasetVersion = fixture.DatasetVersion,
            BaseArtifactId = fixture.BaseArtifactId,
            LicenseConfirmed = true
        });
        var freeze = ReadFreeze(run);
        var frozenBytesBefore = await File.ReadAllBytesAsync(workspace.FrozenDatasetPath(fixture.DatasetId, freeze.FreezeId));
        var frozenPlaintext = await workspace.ReadFrozenDatasetAsync(fixture.DatasetId, freeze.FreezeId, CancellationToken.None);
        var frozenLines = FrozenTrainingCorpus.Read(frozenPlaintext.Span, freeze);
        AssertEx.Equal(TrainingRunFreezeV1.CurrentSchemaVersion, freeze.SchemaVersion);
        AssertEx.Equal(expected: 4, frozenLines.Count);
        AssertEx.True(frozenLines.Select(item => item.Id).ToHashSet().SetEquals(freeze.TrainSampleIds.Concat(freeze.HoldoutSampleIds)),
            "The immutable corpus must preserve the stable database sample ids used by evaluation membership.");

        // Reject a sample: an accepted review bumps the dataset revision and recomputes its content fingerprint.
        var datasets = new TrainingDatasetStore(context, TimeProvider.System);
        var sample = (await datasets.ListAllSamplesAsync(fixture.DatasetId))[0];
        _ = await datasets.ReviewSampleAsync(new TrainingSampleReviewCommand
        {
            SampleId = sample.Id,
            Verb = TrainingSampleReviewVerb.Reject,
            Label = null
        });
        var moved = AssertEx.NotNull(await datasets.GetDatasetAsync(fixture.DatasetId), "The dataset still exists.");

        AssertEx.NotEqual(fixture.DatasetContentFingerprint, moved.ContentFingerprint!);
        var reread = AssertEx.NotNull(await new TrainingRunStore(context, TimeProvider.System).GetAsync(run.Id), "The run still exists.");
        AssertEx.Equal(fixture.DatasetContentFingerprint, reread.DatasetContentFingerprint,
            "The run's frozen fingerprint is a copy taken at creation, not a live read.");
        AssertEx.Equal(fixture.DatasetRevision, reread.DatasetRevision);
        var frozenBytesAfter = await File.ReadAllBytesAsync(workspace.FrozenDatasetPath(fixture.DatasetId, freeze.FreezeId));
        AssertEx.True(frozenBytesBefore.SequenceEqual(frozenBytesAfter), "The frozen copy on disk is immutable once written.");
    }

    [Test]
    public void FrozenCorpus_LegacyV1WithoutEmbeddedIds_MapsHoldoutIdsByRecordedSequence()
    {
        var holdoutId = Guid.NewGuid();
        var freeze = new TrainingRunFreezeV1
        {
            SchemaVersion = 1,
            HoldoutSampleIds = [holdoutId],
            HoldoutSequences = [7]
        };
        var legacy = Encoding.UTF8.GetBytes("""{"sequence":7,"kind":"tool-call","label":"Good","reviewState":"Approved","parts":[{"kind":"user","sequence":0,"content":"legacy"}]}""" + "\n");

        var records = FrozenTrainingCorpus.Read(legacy, freeze);

        AssertEx.Equal(holdoutId, records.Single().Id);
        AssertEx.Equal("legacy", JsonSerializer.Deserialize<TrainingSampleContentV1>(records.Single().ContentJson.Span, TrainingJson.Options)!.Parts.Single().Content!);
    }

    [Test]
    public async Task RunCreate_RecordsTheLicenseFactsIncludingTheirAbsence()
    {
        await using var provider = await BuildProviderAsync(Guid.NewGuid().ToString("N"));
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        var fixture = await SeedAsync(context);
        var service = BuildService(context);

        var run = await service.CreateAsync(new CreateTrainingRunCommand
        {
            DatasetId = fixture.DatasetId,
            ExpectedDatasetVersion = fixture.DatasetVersion,
            BaseArtifactId = fixture.BaseArtifactId,
            LicenseConfirmed = true
        });

        AssertEx.True(run.LicenseConfirmationJson.HasValue, "A run records its confirmation.");
        var confirmation = ReadConfirmation(run);
        // The seeded checkpoint has a NULL license column. That is a recorded fact in its own right, not a pass.
        AssertEx.False(confirmation.MetadataPresent, "No license metadata found is what this checkpoint's confirmation records.");
        AssertEx.Null(confirmation.License, "There is no license to name.");
        AssertEx.NotNullOrEmpty(confirmation.ConfirmationTextSha256, "The exact text shown to the operator is hashed onto the run.");
        // Other tabs' operations feeds join no group for a run they never saw; this broadcast is how they learn of it.
        await _jobCreated.Received(1).PublishCreatedAsync(CreatedJobKind.TrainingRun, run.Id, Arg.Any<CancellationToken>());
    }

    [Test]
    public void Split_IsStratifiedByKindAndDeterministic()
    {
        var samples = Enumerable.Range(0, 20)
                                .Select(index => Sample(index, index < 16 ? "tool-call" : "no-tool"))
                                .ToArray();

        var first = TrainingRunService.Split(samples, holdoutFraction: 0.25);
        var second = TrainingRunService.Split(samples.Reverse().ToArray(), holdoutFraction: 0.25);

        AssertEx.Equal(first.Holdout.Count, second.Holdout.Count, "The freeze must be reproducible from the same input.");
        AssertEx.True(first.Holdout.SequenceEqual(second.Holdout), "The same samples, in any listed order, must produce the same membership.");
        AssertEx.True(first.Train.SequenceEqual(second.Train), "The training side is just as reproducible.");
        AssertEx.Equal(samples.Length, first.Train.Count + first.Holdout.Count, "Every eligible sample lands on exactly one side.");
        // Stratified: the rare kind is represented on the holdout side rather than swallowed whole by training.
        var holdoutKinds = first.HoldoutSequences.Select(sequence => samples.First(sample => sample.Sequence == sequence).Kind).Distinct().ToArray();
        AssertEx.Equal(expected: 2, holdoutKinds.Length, "A random split can put an entire rare kind on one side; a stratified one cannot.");
    }

    [Test]
    public void Split_WithAFractionTooSmallToTakeAGroup_RoundsUpToOne()
    {
        var samples = Enumerable.Range(0, 3).Select(index => Sample(index, "tool-call")).ToArray();

        var split = TrainingRunService.Split(samples, holdoutFraction: 0.05);

        AssertEx.Equal(expected: 1, split.Holdout.Count, "A stratum with two or more prompts is always evaluated.");
        AssertEx.Equal(expected: 2, split.Train.Count);
    }

    [Test]
    public void Split_NeverHoldsBackAWholeStratum()
    {
        var samples = Enumerable.Range(0, 3).Select(index => Sample(index, "tool-call")).ToArray();

        var split = TrainingRunService.Split(samples, holdoutFraction: 1.0);

        AssertEx.Equal(expected: 2, split.Holdout.Count, "Every group but one may be held back.");
        AssertEx.Equal(expected: 1, split.Train.Count, "The stratum keeps training data.");
    }

    [Test]
    public void Split_KeepsEveryNormalizedPromptOnOneSide_AcrossKinds()
    {
        // Group "q0" spans two kinds and its later copy differs only in case and whitespace; it is the tool-call
        // stratum's first group, so the every-Nth pick holds it back, and the no-tool copy has to follow it.
        string[] prompts = ["q0", "q1", "q2", "q3", "q4", "q5", "  Q0 ", "q1"];
        string[] kinds = ["tool-call", "tool-call", "tool-call", "tool-call", "no-tool", "no-tool", "no-tool", "tool-call"];
        var samples = prompts.Select((prompt, index) => Sample(index, kinds[index], prompt)).ToArray();

        var split = TrainingRunService.Split(samples, holdoutFraction: 0.25);

        AssertEx.True(split.Holdout.Contains(samples[0].Id) && split.Holdout.Contains(samples[6].Id),
            "A prompt held back in one kind is held back in every kind.");
        var promptOf = samples.ToDictionary(sample => sample.Id, sample => SampleValidationPipeline.NormalizeUserMessage(prompts[sample.Sequence]));
        var straddling = split.Train.Select(id => promptOf[id]).Intersect(split.Holdout.Select(id => promptOf[id]), StringComparer.Ordinal).ToArray();
        AssertEx.Empty(straddling);
        AssertEx.Equal(samples.Length, split.Train.Count + split.Holdout.Count, "Every eligible sample lands on exactly one side.");
    }

    [Test]
    public void Split_BlankAndUnreadablePrompts_AreEachTheirOwnGroup()
    {
        // Grouped together these four would be one group that can only train, and nothing would be held back.
        var samples = new[]
        {
            Sample(0, "tool-call", "   "),
            Sample(1, "tool-call", ""),
            Sample(2, "tool-call", contentJson: []),
            Sample(3, "tool-call", contentJson: Encoding.UTF8.GetBytes("""{"schemaVersion":1,"parts":[]}"""))
        };

        var split = TrainingRunService.Split(samples, holdoutFraction: 0.25);

        AssertEx.Equal(expected: 1, split.Holdout.Count);
        AssertEx.Equal(expected: 3, split.Train.Count);
        AssertEx.Equal(expected: 4, split.Coverage.Single().Groups);
    }

    [Test]
    public void Split_RecordsCoverageAndWarnsForKindsItCannotEvaluate()
    {
        // "no-tool" only repeats a prompt the tool-call stratum keeps for training; "chat" has a single prompt of its own.
        var samples = new[]
        {
            Sample(0, "tool-call", "q0"),
            Sample(1, "tool-call", "q1"),
            Sample(2, "no-tool", "q1"),
            Sample(3, "chat", "q3")
        };

        var split = TrainingRunService.Split(samples, holdoutFraction: 0.25);

        AssertEx.True(split.Coverage.SequenceEqual([
                new TrainingSplitKindCoverageV1
                {
                    Kind = "chat",
                    Samples = 1,
                    Groups = 1,
                    Train = 1,
                    Holdout = 0
                },
                new TrainingSplitKindCoverageV1
                {
                    Kind = "no-tool",
                    Samples = 1,
                    Groups = 1,
                    Train = 1,
                    Holdout = 0
                },
                new TrainingSplitKindCoverageV1
                {
                    Kind = "tool-call",
                    Samples = 2,
                    Groups = 2,
                    Train = 1,
                    Holdout = 1
                }
            ]),
            "Coverage is per kind, in ordinal kind order.");
        AssertEx.Equal(expected: 2, split.Warnings.Count);
        AssertEx.True(split.Warnings.Any(warning => warning.Contains("'chat' stratum has one distinct prompt", StringComparison.Ordinal)),
            "A single-prompt stratum is named.");
        AssertEx.True(split.Warnings.Any(warning => warning.Contains("'no-tool' kind has nothing held back", StringComparison.Ordinal)),
            "A kind whose prompts all belong to another stratum is named.");
    }

    /// <summary>Deserializing in its own method keeps the span off an await path.</summary>
    private static TrainingRunFreezeV1 ReadFreeze(TrainingRunRecord run) =>
        AssertEx.NotNull(JsonSerializer.Deserialize<TrainingRunFreezeV1>(run.FreezeJson.Span, TrainingJson.Options), "The run carries its freeze.");

    private static TrainingLicenseConfirmationV1 ReadConfirmation(TrainingRunRecord run) =>
        AssertEx.NotNull(JsonSerializer.Deserialize<TrainingLicenseConfirmationV1>(run.LicenseConfirmationJson!.Value.Span, TrainingJson.Options),
            "The confirmation must decode.");

    /// <summary>
    ///     A sample whose user turn is <paramref name="prompt" />, by default one no other sequence shares;
    ///     <paramref name="contentJson" /> replaces the whole content.
    /// </summary>
    private static TrainingSampleRecord Sample(int sequence, string kind, string? prompt = null, byte[]? contentJson = null) =>
        new()
        {
            Id = Guid.NewGuid(),
            DatasetId = Guid.Empty,
            Sequence = sequence,
            Kind = kind,
            Label = TrainingSampleLabel.Good,
            ReviewState = TrainingSampleReviewState.Approved,
            ContentJson = contentJson ?? JsonSerializer.SerializeToUtf8Bytes(new TrainingSampleContentV1
                {
                    Parts = [new TrainingSamplePartV1("user", Sequence: 0, prompt ?? $"q{sequence}")]
                },
                TrainingJson.Options),
            ValidationJson = null,
            Provenance = TrainingSampleProvenance.Generated,
            SourceHash = $"hash-{sequence}",
            CreatedAtUtc = 0,
            UpdatedAtUtc = 0
        };

    private ITrainingRunService BuildService(NodeChatDbContext context, IDatasetExportService? exportService = null)
    {
        var runStore = new TrainingRunStore(context, TimeProvider.System);
        var datasetStore = new TrainingDatasetStore(context, TimeProvider.System);
        var artifactStore = new TrainingBaseArtifactStore(context, TimeProvider.System);

        var defaults = Substitute.For<ITrainingOptionDefaultsCalculator>();
        _ = defaults.ResolveAsync(Arg.Any<Guid>(), Arg.Any<TrainingRunOptionsV1?>(), Arg.Any<CancellationToken>())
                    .Returns(new TrainingRunDefaults
                    {
                        Options = new TrainingRunOptionsV1(),
                        Estimate = new TrainingFootprintEstimate
                        {
                            GpuBytes = 1,
                            RamBytes = 1,
                            ParameterCount = 1,
                            TrainableParameterCount = 1,
                            Experimental = false
                        },
                        AvailableVramBytes = 1,
                        VramKnown = true,
                        Fits = true,
                        RejectionReason = null
                    });

        return new TrainingRunService(runStore,
            datasetStore,
            exportService ?? new DatasetExportService(datasetStore),
            defaults,
            new LicenseGateService(artifactStore, TimeProvider.System),
            BuildWorkspace(),
            new TrainingRunCancellationRegistry(),
            Substitute.For<ITrainingRunQueueSignal>(),
            Substitute.For<IInstalledBaseModelLinker>(),
            _jobCreated,
            _events,
            NullLogger<TrainingRunService>.Instance);
    }

    private TrainingRunWorkspace BuildWorkspace() =>
        new(new FakeNodeDataDirectory(_root), _keyHolder);

    /// <summary>
    ///     A quarter is held back, so the default four distinct prompts hold back exactly one. The first
    ///     <paramref name="badCount" /> samples are labelled Bad; <paramref name="sharedPrompt" /> gives every sample one prompt;
    ///     <paramref name="lastContent" /> replaces the last sample's content bytes.
    /// </summary>
    private static async Task<RunFixture> SeedAsync(NodeChatDbContext context,
        int sampleCount = 4,
        int badCount = 0,
        string? definitionJson = null,
        string? sharedPrompt = null,
        byte[]? lastContent = null)
    {
        var datasets = new TrainingDatasetStore(context, TimeProvider.System);
        var definition = await datasets.CreateDefinitionAsync(new TrainingDefinitionInput
        {
            Name = "tool calling",
            Kind = TrainingDatasetKind.ToolCalling,
            DefinitionJson = Encoding.UTF8.GetBytes(definitionJson ?? """{"schemaVersion":1,"holdoutFraction":0.25}""")
        });
        var dataset = await datasets.CreateDatasetAndEnqueueAsync(new TrainingDatasetEnqueueCommand
        {
            DefinitionId = definition.Id,
            ExpectedDefinitionVersion = definition.Version,
            Name = "dataset"
        });
        _ = await datasets.ClaimNextAsync();
        for (var index = 0; index < sampleCount; index++)
        {
            _ = await datasets.AppendSampleAsync(new TrainingSampleInput
            {
                DatasetId = dataset.Id,
                Kind = "tool-call",
                Label = index < badCount ? TrainingSampleLabel.Bad : TrainingSampleLabel.Good,
                ContentJson = index == sampleCount - 1 && lastContent is not null
                    ? lastContent
                    : Encoding.UTF8.GetBytes($$"""{"schemaVersion":1,"parts":[{"kind":"user","sequence":0,"content":"{{sharedPrompt ?? $"q{index}"}}"}]}"""),
                ValidationJson = null,
                Provenance = TrainingSampleProvenance.Generated,
                SourceHash = new string((char)('a' + index), count: 64)
            });
        }

        var ready = await datasets.CompleteGenerationAsync(dataset.Id, DatasetGenerationWorkStatus.Succeeded, errorMessage: null);

        var artifacts = new TrainingBaseArtifactStore(context, TimeProvider.System);
        var downloading = await artifacts.StartDownloadAsync("org/base-model", new string('b', count: 40));
        // licenseJson stays null: a repository with no license tag still has to be confirmed, just differently.
        var baseArtifact = await artifacts.MarkReadyAsync(downloading.Id, downloading.Version, Encoding.UTF8.GetBytes("[]"), totalBytes: 42, licenseJson: null);

        return new RunFixture
        {
            DatasetId = ready.Id,
            DatasetVersion = ready.Version,
            DatasetContentFingerprint = AssertEx.NotNull(ready.ContentFingerprint, "A ready dataset carries a content fingerprint."),
            DatasetRevision = ready.Revision,
            BaseArtifactId = baseArtifact.Id
        };
    }

    private async Task<ServiceProvider> BuildProviderAsync(string name)
    {
        _ = Directory.CreateDirectory(_root);
        var services = new ServiceCollection();
        // DI owns and disposes its key holder, so it gets its own rather than the workspace's — a shared one would be
        // disposed by the first scope that closes and break every test after it.
        _ = services.AddScoped<INodeSqliteKeyHolder, NullNodeSqliteKeyHolder>();
        _ = services.AddDbContext<NodeChatDbContext>(options => options.UseSqlite($"Data Source={Path.Combine(_root, $"{name}.sqlite")}"));

        var provider = services.BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        _ = await context.Database.EnsureDeletedAsync();
        _ = await context.Database.EnsureCreatedAsync();
        return provider;
    }

    private sealed record RunFixture
    {
        public required Guid DatasetId { get; init; }

        public required long DatasetVersion { get; init; }

        public required string DatasetContentFingerprint { get; init; }

        public required int DatasetRevision { get; init; }

        public required Guid BaseArtifactId { get; init; }
    }
}
