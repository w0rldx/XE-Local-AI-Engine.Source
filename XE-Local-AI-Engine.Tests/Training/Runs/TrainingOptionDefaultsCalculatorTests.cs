namespace XE_Local_AI_Engine.Tests.Training.Runs;

using System.Text.Json;
using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Capacity.Implementation;
using XE_Local_AI_Engine.Client.Services.Training.BaseArtifacts;
using XE_Local_AI_Engine.Client.Services.Training.Runs;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The undeclared-dtype rule (one byte per parameter) where it decides something: the parameter count, the
///     experimental flag, the LoRA rank default and the bytes a run reserves.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class TrainingOptionDefaultsCalculatorTests : IDisposable
{
    private const long OneGigabyte = 1024L * 1024 * 1024;
    private const string Shape = "\"hidden_size\":2048,\"intermediate_size\":8192,\"num_hidden_layers\":16";

    private readonly string _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    /// <summary>The checkpoint the last <see cref="SeedCheckpointAsync" /> wrote.</summary>
    private Guid _artifactId;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Test]
    [Arguments("", 4_000_000_000L, 16)]
    [Arguments(",\"dtype\":\"bfloat16\"", 2_000_000_000L, 32)]
    public async Task Compute_ReadsAnUndeclaredDtypeAsOneByte_ForTheCountAndTheRankDefault(string dtype, long expectedParameters, int expectedRank)
    {
        // 4 GB of shards: undeclared reads as 4B parameters (at or above the 3B small-model line, so rank 16);
        // the same bytes declared bf16 are 2B parameters, which gets the small-model rank 32.
        var calculator = Calculator(await SeedCheckpointAsync("{" + Shape + dtype + "}", weightBytes: 4_000_000_000), out _);

        var defaults = await calculator.ComputeAsync(_artifactId);

        AssertEx.Equal(expectedParameters, defaults.Estimate.ParameterCount);
        AssertEx.Equal(expectedRank, defaults.Options.LoraR);
        AssertEx.False(defaults.Estimate.Experimental, "Neither reading reaches the experimental threshold.");
    }

    [Test]
    [Arguments("", true)]
    [Arguments(",\"torch_dtype\":\"bfloat16\"", false)]
    public async Task Resolve_MarksAnUndeclaredCheckpointExperimentalOnTheOneByteCount(string dtype, bool expectedExperimental)
    {
        // 28 GB of shards: 28B parameters undeclared (past the 27B line), 14B declared bf16.
        var calculator = Calculator(await SeedCheckpointAsync("{" + Shape + dtype + "}", weightBytes: 28_000_000_000), out _, vramBytes: 80 * OneGigabyte);

        var resolved = await calculator.ResolveAsync(_artifactId, new TrainingRunOptionsV1
        {
            MaxSeqLength = 512,
            PerDeviceTrainBatchSize = 1
        });

        AssertEx.Equal(expectedExperimental, resolved.Estimate.Experimental);
    }

    [Test]
    public async Task Reservation_ForAnUndeclaredCheckpoint_ReservesTheOneByteEstimate()
    {
        var undeclared = Calculator(await SeedCheckpointAsync("{" + Shape + "}", weightBytes: 4_000_000_000), out var audit);
        var options = new TrainingRunOptionsV1
        {
            MaxSeqLength = 1024,
            PerDeviceTrainBatchSize = 1
        };
        var estimate = await undeclared.EstimateAsync(_artifactId, options);
        var declared = await Calculator(await SeedCheckpointAsync("{" + Shape + ",\"dtype\":\"bfloat16\"}", weightBytes: 4_000_000_000), out _)
            .EstimateAsync(_artifactId, options);
        using var ledger = new PendingFootprintLedger();

        using var reservation = await new TrainingCapacityGate(ledger, audit).ReserveAsync(estimate);

        AssertEx.True(reservation.Granted, "A 4B estimate fits a 24 GB card.");
        AssertEx.Equal(4_000_000_000L, estimate.ParameterCount);
        AssertEx.Equal(estimate.GpuBytes, ledger.Reserved.GpuBytes, "The ledger holds exactly what the run was estimated at.");
        AssertEx.True(estimate.GpuBytes > declared.GpuBytes, "Not knowing the dtype must reserve more than knowing it is bf16.");
    }

    [Test]
    public async Task Compute_RejectsALinkedConfig_EvenWhenItsContentsAreReadable()
    {
        SymlinkSupport.EnsureSupported();
        var calculator = Calculator(await SeedCheckpointAsync("{" + Shape + "}", weightBytes: 4_000_000_000), out _);
        var config = Path.Combine(_root, "training", "base", _artifactId.ToString(), "config.json");
        var other = Path.Combine(_root, "other.json");
        File.Move(config, other);
        File.CreateSymbolicLink(config, other);

        var refusal = await AssertEx.ThrowsAsync<TrainingRunRejectedException>(() => calculator.ComputeAsync(_artifactId));

        AssertEx.Contains(refusal.Message, "config.json");
    }

    private async Task<ITrainingBaseArtifactStore> SeedCheckpointAsync(string configJson, long weightBytes)
    {
        _artifactId = Guid.NewGuid();
        var directory = Path.Combine(_root, "training", "base", _artifactId.ToString());
        _ = Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "config.json"), configJson);
        BaseArtifactFileView[] files =
        [
            new("Weights", "model.safetensors", Path.Combine(directory, "model.safetensors"), weightBytes, null),
            new("Config", "config.json", Path.Combine(directory, "config.json"), configJson.Length, null)
        ];
        var store = Substitute.For<ITrainingBaseArtifactStore>();
        _ = store.GetAsync(_artifactId, Arg.Any<CancellationToken>())
                 .Returns(new TrainingBaseArtifactRecord
                 {
                     Id = _artifactId,
                     RepoId = "org/base",
                     Revision = new string('a', count: 40),
                     Status = TrainingBaseArtifactStatus.Ready,
                     FilesJson = JsonSerializer.SerializeToUtf8Bytes(files),
                     TotalBytes = weightBytes,
                     LicenseJson = null,
                     ErrorMessage = null,
                     Version = 1,
                     CreatedAtUtc = 0,
                     UpdatedAtUtc = 0
                 });
        return store;
    }

    private TrainingOptionDefaultsCalculator Calculator(ITrainingBaseArtifactStore store, out IRuntimeDeviceAudit audit, long vramBytes = 24 * OneGigabyte)
    {
        audit = Substitute.For<IRuntimeDeviceAudit>();
        _ = audit.GetEffectiveProfileAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
                 .Returns(new HardwareProfile
                 {
                     TotalRamBytes = 64 * OneGigabyte,
                     AvailableRamBytes = 32 * OneGigabyte,
                     VramBytes = vramBytes,
                     AvailableVramBytes = vramBytes,
                     VramKnown = true,
                     GpuVendor = GpuVendor.Nvidia,
                     GpuAccelAvailable = true,
                     CpuCores = 16,
                     FreeDiskBytes = 500 * OneGigabyte
                 });
        return new TrainingOptionDefaultsCalculator(store, new FakeNodeDataDirectory(_root), audit);
    }
}
