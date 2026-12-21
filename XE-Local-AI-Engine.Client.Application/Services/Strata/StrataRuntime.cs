namespace XE_Local_AI_Engine.Client.Services.Strata;

using XE_Local_AI_Engine.Client.Services.Strata.Serving;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Strata.Contracts;

internal sealed class StrataRuntime : IInferenceRuntime, IRuntimeSetup, IRuntimeManagement, IRuntimeVersions
{
    private readonly IStrataRuntimeService _runtime;
    private readonly StrataCoordinator _server;

    public StrataRuntime(IStrataRuntimeService runtime, StrataCoordinator server)
    {
        _runtime = runtime;
        _server = server;
    }

    public string RuntimeId => RuntimeIds.Strata;

    public RuntimeDescriptor Descriptor { get; } = new()
    {
        RuntimeId = RuntimeIds.Strata,
        DisplayName = "Strata",
        Formats = [RuntimeArtifactFormat.Gguf],
        Residency = RuntimeResidencyClass.ExclusiveDevice,
        RequiresTurnLease = true,
        Verification = RuntimeVerificationPolicy.RequiredBeforeOffer
    };

    public Task<RuntimeSetupStatus> GetStatusAsync(CancellationToken ct) =>
        _runtime.GetStatusAsync(_server.Status, ct);

    public Task<RuntimeActionResult> InstallAsync(CancellationToken ct) =>
        _runtime.InstallAsync(ct);

    public Task<RuntimeActionResult> RemoveAsync(CancellationToken ct) =>
        _runtime.RemoveAsync(ct);

    public Task<RuntimeActionResult> CancelAsync(CancellationToken ct) =>
        _runtime.CancelAsync(ct);

    public Task<RuntimeActionResult> StopAsync(bool force, CancellationToken ct) =>
        _server.StopAsync(force, ct);

    public Task<RuntimeVersionList> ListVersionsAsync(CancellationToken ct) =>
        _runtime.ListVersionsAsync(ct);

    public Task<RuntimeActionResult> SelectAsync(string versionId, long expectedGeneration, bool allowDownload, CancellationToken ct) =>
        _runtime.SelectAsync(versionId, expectedGeneration, allowDownload, ct);

    public Task<RuntimeActionResult> ImportAsync(string document, CancellationToken ct) =>
        _runtime.ImportAsync(document, ct);
}
