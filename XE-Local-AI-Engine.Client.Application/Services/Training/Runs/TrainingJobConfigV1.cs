namespace XE_Local_AI_Engine.Client.Services.Training.Runs;

/// <summary>The <c>job.json</c> handed to <c>train.py</c> — the whole input contract, in one file.</summary>
public sealed class TrainingJobConfigV1
{
    /// <summary>
    ///     The training job contract <c>train.py</c> validates (<c>trainlib.CONTRACT_VERSION</c>). 2 added <see cref="Tools" />.
    ///     The export job has its own version: <c>TrainingExportService.ExportJobContractVersion</c>.
    /// </summary>
    public const int CurrentContractVersion = 2;

    public int ContractVersion { get; init; }

    public Guid RunId { get; init; }

    public string BasePath { get; init; } = string.Empty;

    public string DatasetPath { get; init; } = string.Empty;

    public string WorkDir { get; init; } = string.Empty;

    public string OutputDir { get; init; } = string.Empty;

    /// <summary>Canonical sequences the trainer must skip — the frozen holdout.</summary>
    public IReadOnlyList<int> HoldoutSequences { get; init; } = [];

    /// <summary>The frozen tool schemas, in snapshot order, rendered into every training sample's chat template.</summary>
    public IReadOnlyList<TrainingJobToolV1> Tools { get; init; } = [];

    public TrainingRunOptionsV1 Options { get; init; } = new();
}
