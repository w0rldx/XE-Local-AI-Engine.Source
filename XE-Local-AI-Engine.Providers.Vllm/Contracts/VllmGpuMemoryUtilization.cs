namespace XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>The one formula for <c>--gpu-memory-utilization</c>, shared by the argument builder and the coordinator's footprint.</summary>
public static class VllmGpuMemoryUtilization
{
    /// <summary>The largest share of the bound GPU a start may ask for.</summary>
    public const double Maximum = 0.95;

    /// <summary><c>ceil(requested GiB / total GiB × 100) / 100</c>; <see langword="null" /> above <see cref="Maximum" /> or for a non-positive input.</summary>
    public static double? ComputeOrNull(double requestedGiB, long totalMiB)
    {
        if (!(requestedGiB > 0) || totalMiB <= 0)
        {
            return null;
        }

        // Rounded first, so float noise in an exact ratio (16 GiB of 32) never rounds a whole point up.
        var percent = Math.Ceiling(Math.Round(requestedGiB * 1024 / totalMiB * 100, digits: 9));
        var utilization = percent / 100;
        return utilization <= Maximum ? utilization : null;
    }
}
