namespace XE_Local_AI_Engine.Providers.Strata.Implementation;

using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.ProcessSupervision.Contracts;

internal sealed class StrataHostProbe
{
    internal const string Bubblewrap = "/usr/bin/bwrap";
    internal const string Session = "/usr/bin/setsid";
    internal const string Requirements = "Strata needs Linux x64 with AVX2, bubblewrap with private namespaces and one 32 GB NVIDIA SM 120 GPU with a CUDA 13 driver.";

    internal static readonly string[] Isolation =
    [
        "--new-session", "--unshare-user", "--unshare-pid", "--unshare-net", "--unshare-ipc", "--unshare-uts",
        "--die-with-parent", "--clearenv", "--disable-userns", "--cap-drop", "ALL",
        "--ro-bind", "/usr", "/usr", "--symlink", "usr/lib", "/lib", "--symlink", "usr/lib64", "/lib64",
        "--symlink", "usr/bin", "/bin", "--ro-bind", "/etc/ld.so.cache", "/etc/ld.so.cache",
        "--dev", "/dev", "--proc", "/proc", "--size", "1073741824", "--tmpfs", "/scratch", "--chdir", "/scratch"
    ];

    private readonly ISourceCommandRunner _runner;
    private readonly string _workingDirectory;

    internal StrataHostProbe(ISourceCommandRunner runner, string workingDirectory)
    {
        _runner = runner;
        _workingDirectory = workingDirectory;
    }

    internal static bool IsLinuxX64 => OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    internal async Task<StrataDevice?> CheckAsync(CancellationToken ct)
    {
        if (!IsLinuxX64 || !Avx2.IsSupported)
        {
            return null;
        }

        try
        {
            StrataStore.EnsurePrivate(_workingDirectory);
            var result = await _runner.RunAsync(Session, [Bubblewrap, .. Isolation, "/usr/bin/true"], _workingDirectory,
                static _ => { }, TimeSpan.FromSeconds(5), captureOutput: false, ct).ConfigureAwait(false);
            return result.ExitCode == 0 ? await QueryAsync(ct).ConfigureAwait(false) : null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException or IOException or TimeoutException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal async Task<StrataDevice?> QueryAsync(CancellationToken ct)
    {
        var wsl = File.Exists("/dev/dxg");
        var result = await _runner.RunAsync(wsl ? "/usr/lib/wsl/lib/nvidia-smi" : "/usr/bin/nvidia-smi",
            ["--query-gpu=uuid,compute_cap,memory.total,driver_version,memory.free,utilization.gpu", "--format=csv,noheader,nounits"],
            _workingDirectory, static _ => { }, TimeSpan.FromSeconds(5), captureOutput: true, ct).ConfigureAwait(false);
        return result.ExitCode == 0 ? Parse(result.StandardOutput, wsl) : null;
    }

    internal static StrataDevice? Parse(string output, bool wsl)
    {
        var fields = output.Trim().Split(',', StringSplitOptions.TrimEntries);
        if (fields.Length != 6 || !fields[0].StartsWith("GPU-", StringComparison.Ordinal) || !Guid.TryParseExact(fields[0].AsSpan(4), "D", out _)
            || fields[1] != "12.0" || !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var total) || total < 31744
            || !Version.TryParse(fields[3], out var driver) || driver < (wsl ? new Version(580, 88) : new Version(580, 65))
            || !int.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out var free) || free > total
            || !int.TryParse(fields[5], NumberStyles.None, CultureInfo.InvariantCulture, out var utilization) || utilization > 100)
        {
            return null;
        }

        return new StrataDevice
        {
            Gpu = new RuntimeGpu
            {
                ComputeCapability = fields[1],
                DriverVersion = fields[3],
                MemoryTotalMiB = total
            },
            Uuid = fields[0],
            FreeMiB = free,
            Utilization = utilization,
            Wsl = wsl
        };
    }
}
