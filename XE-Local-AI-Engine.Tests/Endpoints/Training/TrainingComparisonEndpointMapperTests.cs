namespace XE_Local_AI_Engine.Tests.Endpoints.Training;

using System.Text;
using XE_Local_AI_Engine.Client.Endpoints.Training.Comparisons.V1.Mappers;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>A stored comparison reaches the wire with counts that mean what its schema version meant when it was written.</summary>
[Category(TestCategories.Unit)]
public sealed class TrainingComparisonEndpointMapperTests
{
    [Test]
    public void ToResponse_ASchemaOneReport_JudgedEverythingItScored_AndErroredNothing()
    {
        // The shape develop stored before errored verdicts existed: no judged or errored members at all.
        var deltas = AssertEx.NotNull(Record("""
                                             {"schemaVersion":1,"baseModelName":"base","tunedModelName":"tuned",
                                              "baseScoredCount":4,"basePassedCount":2,"tunedScoredCount":4,"tunedPassedCount":3,
                                              "baseAccuracy":0.5,"tunedAccuracy":0.75,"accuracyDelta":0.25,
                                              "perKind":[{"kind":"tool-call","baseTotal":4,"basePassed":2,"tunedTotal":4,"tunedPassed":3,
                                                          "baseAccuracy":0.5,"tunedAccuracy":0.75,"accuracyDelta":0.25}],
                                              "accuracyAvailable":true}
                                             """).ToResponse().Deltas);

        AssertEx.Equal(expected: 4, deltas.JudgedCount);
        AssertEx.Equal(expected: 0, deltas.BaseErroredCount);
        AssertEx.Equal(expected: 0, deltas.TunedErroredCount);
        var kind = deltas.PerKind.Single();
        AssertEx.Equal(expected: 4, kind.JudgedTotal);
        AssertEx.Equal(expected: 0, kind.BaseErrored);
        AssertEx.Equal(expected: 0, kind.TunedErrored);
        AssertEx.Equal(expected: 0.25, deltas.AccuracyDelta);
    }

    [Test]
    public void ToResponse_ASchemaTwoReport_KeepsItsStoredJudgedAndErroredCounts()
    {
        var deltas = AssertEx.NotNull(Record("""
                                             {"schemaVersion":2,"baseModelName":"base","tunedModelName":"tuned",
                                              "baseScoredCount":4,"basePassedCount":2,"baseErroredCount":1,
                                              "tunedScoredCount":4,"tunedPassedCount":3,"tunedErroredCount":0,"judgedCount":3,
                                              "baseAccuracy":0.5,"tunedAccuracy":0.75,"accuracyDelta":0.25,
                                              "perKind":[{"kind":"tool-call","baseTotal":4,"basePassed":2,"baseErrored":1,
                                                          "tunedTotal":4,"tunedPassed":3,"tunedErrored":0,"judgedTotal":3,
                                                          "baseAccuracy":0.5,"tunedAccuracy":0.75,"accuracyDelta":0.25}],
                                              "accuracyAvailable":true}
                                             """).ToResponse().Deltas);

        AssertEx.Equal(expected: 3, deltas.JudgedCount);
        AssertEx.Equal(expected: 1, deltas.BaseErroredCount);
        var kind = deltas.PerKind.Single();
        AssertEx.Equal(expected: 3, kind.JudgedTotal);
        AssertEx.Equal(expected: 1, kind.BaseErrored);
    }

    private static TrainingComparisonRecord Record(string deltasJson) =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = "comparison",
            BaseEvaluationRunId = Guid.NewGuid(),
            TunedEvaluationRunId = Guid.NewGuid(),
            BaseBenchmarkRunId = null,
            TunedBenchmarkRunId = null,
            TrainingRunId = null,
            DeltasJson = Encoding.UTF8.GetBytes(deltasJson),
            Version = 1,
            CreatedAtUtc = 1,
            UpdatedAtUtc = 1
        };
}
