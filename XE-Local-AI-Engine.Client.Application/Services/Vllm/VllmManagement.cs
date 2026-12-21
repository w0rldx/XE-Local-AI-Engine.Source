namespace XE_Local_AI_Engine.Client.Services.Vllm;

using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The managed vLLM runtime's management facet: install, remove and cancel through <see cref="VllmFacade" />, and the operator's server stop.</summary>
public sealed class VllmManagement : IRuntimeManagement, IRuntimeVersions
{
    private readonly VllmServerCoordinator _server;
    private readonly VllmFacade _vllm;

    public VllmManagement(VllmFacade vllm, VllmServerCoordinator server)
    {
        ArgumentNullException.ThrowIfNull(vllm);
        ArgumentNullException.ThrowIfNull(server);
        _vllm = vllm;
        _server = server;
    }

    public string RuntimeId => RuntimeIds.Vllm;

    public Task<RuntimeVersionList> ListVersionsAsync(CancellationToken ct) =>
        _vllm.Versions.ListVersionsAsync(ct);

    public Task<RuntimeActionResult> SelectAsync(string versionId, long expectedGeneration, bool allowDownload, CancellationToken ct) =>
        _vllm.Versions.SelectAsync(versionId, expectedGeneration, allowDownload, ct);

    public async Task<RuntimeActionResult> ImportAsync(string document, CancellationToken ct)
    {
        var result = await _vllm.Versions.ImportAsync(document, ct);
        if (result.Outcome == RuntimeActionOutcome.Completed && _vllm.PolicyBlocksActiveVersion)
        {
            // The policy has committed. Stop a revoked warm server even if the submitting client disconnects.
            await _server.StopAsync(force: true, CancellationToken.None);
        }

        return result;
    }

    public async Task<RuntimeActionResult> InstallAsync(CancellationToken ct) =>
        ToRuntimeResult(await _vllm.InstallAsync(ct));

    public async Task<RuntimeActionResult> RemoveAsync(CancellationToken ct) =>
        ToRuntimeResult(await _vllm.RemoveAsync(ct));

    public async Task<RuntimeActionResult> CancelAsync(CancellationToken ct) =>
        ToRuntimeResult(await _vllm.CancelAsync(ct));

    /// <inheritdoc />
    /// <remarks>Without <paramref name="force" /> a stop while a turn holds the server is refused <c>Busy</c>; with it the turn is interrupted.</remarks>
    public async Task<RuntimeActionResult> StopAsync(bool force, CancellationToken ct) =>
        ToRuntimeResult(await _server.StopAsync(force, ct));

    /// <summary>The runtime contract's form of a vLLM outcome; the two enums match value for value.</summary>
    internal static RuntimeActionResult ToRuntimeResult(VllmActionResult result) =>
        new()
        {
            Outcome = (RuntimeActionOutcome)result.Outcome,
            Message = result.Message
        };
}
