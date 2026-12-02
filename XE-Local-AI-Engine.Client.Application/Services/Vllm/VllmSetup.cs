namespace XE_Local_AI_Engine.Client.Services.Vllm;

using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The managed vLLM runtime's setup facet: the runtime card's status from <see cref="VllmFacade" /> and the one server's state.</summary>
public sealed class VllmSetup : IRuntimeSetup
{
    private readonly VllmServerCoordinator _server;
    private readonly VllmFacade _vllm;

    public VllmSetup(VllmFacade vllm, VllmServerCoordinator server)
    {
        ArgumentNullException.ThrowIfNull(vllm);
        ArgumentNullException.ThrowIfNull(server);
        _vllm = vllm;
        _server = server;
    }

    public string RuntimeId => RuntimeIds.Vllm;

    public async Task<RuntimeSetupStatus> GetStatusAsync(CancellationToken ct)
    {
        var status = await _vllm.GetStatusAsync(ct);
        var runtime = status.Runtime;
        var installed = runtime.Installed;
        var gpu = status.Prerequisites.Gpu;
        var server = _server.State;
        return new RuntimeSetupStatus
        {
            State = status.State switch
            {
                VllmRuntimeState.Unsupported => RuntimeSetupState.Unsupported,
                VllmRuntimeState.NotInstalled => RuntimeSetupState.NotInstalled,
                VllmRuntimeState.Installing => RuntimeSetupState.Installing,
                VllmRuntimeState.Removing => RuntimeSetupState.Removing,
                VllmRuntimeState.Ready => RuntimeSetupState.Ready,
                VllmRuntimeState.UpdateRequired => RuntimeSetupState.UpdateRequired,
                VllmRuntimeState.RepairRequired => RuntimeSetupState.RepairRequired,
                VllmRuntimeState.Failed => RuntimeSetupState.Failed,
                _ => throw new InvalidOperationException($"Unknown vLLM runtime state {status.State}.")
            },
            Reason = status.Reason,
            DiskFootprint = status.DiskFootprint,
            Supported = status.Prerequisites.Supported,
            CanInstall = status.Prerequisites.CanInstall,
            Prerequisites =
            [
                .. status.Prerequisites.Items.Select(static item => new RuntimePrerequisite
                {
                    Key = item.Key,
                    Satisfied = item.Satisfied,
                    Detail = item.Detail
                })
            ],
            Gpu = gpu is null
                ? null
                : new RuntimeGpu
                {
                    ComputeCapability = gpu.ComputeCapability,
                    MemoryTotalMiB = gpu.MemoryTotalMiB,
                    DriverVersion = gpu.DriverVersion
                },
            Install = new RuntimeInstallProgress
            {
                Phase = runtime.Phase.ToString(),
                IsRunning = runtime.IsRunning,
                LogLines = runtime.LogLines,
                SanitizedError = runtime.SanitizedError,
                StartedAtUtc = runtime.StartedAtUtc,
                CompletedAtUtc = runtime.CompletedAtUtc
            },
            InstalledVersion = installed?.VllmVersion,
            InstalledComponents = installed is null
                ? []
                :
                [
                    Component("vllm", installed.VllmVersion),
                    Component("torch", installed.TorchVersion),
                    Component("cuda", installed.TorchCudaVersion),
                    Component("python", installed.PythonVersion)
                ],
            Mismatches = runtime.Mismatches,
            ProbeIndeterminate = status.Prerequisites.GpuQueryFailed,
            Server = new RuntimeServerStatus
            {
                Phase = server.Phase.ToString(),
                RoutingModelId = server.ModelId is null ? null : RuntimeModelId.Format(RuntimeIds.Vllm, server.ModelId),
                Leases = server.Leases,
                StartedAtUtc = server.StartedAtUtc,
                LastFailure = server.LastFailure,
                LastFailureTail = server.LastFailureTail
            }
        };
    }

    private static RuntimeComponentVersion Component(string name, string version) =>
        new()
        {
            Name = name,
            Version = version
        };
}
