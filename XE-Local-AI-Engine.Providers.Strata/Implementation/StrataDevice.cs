namespace XE_Local_AI_Engine.Providers.Strata.Implementation;

using System.Globalization;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

internal sealed class StrataDevice
{
    internal required RuntimeGpu Gpu { get; init; }
    internal required string Uuid { get; init; }
    internal required bool Wsl { get; init; }
    internal required int FreeMiB { get; init; }
    internal required int Utilization { get; init; }
    internal string Identity => string.Create(CultureInfo.InvariantCulture, $"{Uuid}/{Gpu.DriverVersion}/{Gpu.ComputeCapability}/{Gpu.MemoryTotalMiB}/{Wsl}");
}
