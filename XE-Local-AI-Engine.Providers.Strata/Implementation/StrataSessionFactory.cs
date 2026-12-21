namespace XE_Local_AI_Engine.Providers.Strata.Implementation;

using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.ProcessSupervision;
using XE_Local_AI_Engine.Providers.Strata.Contracts;

internal sealed class StrataSessionFactory : IStrataSessionFactory
{
    public StrataSessionFactory(IStrataRuntimeService service, StrataHostProbe probe, [FromKeyedServices(RuntimeIds.Strata)] ProcessSpawnReceiptStore receipts,
        TimeProvider clock, ILogger<StrataSessionFactory> logger, INodeDataDirectory node)
    {
        Service = service;
        Probe = probe;
        Receipts = receipts;
        Clock = clock;
        Log = logger;
        var identity = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(node.Root))));
        var parent = OperatingSystem.IsLinux()
            ? LinuxFileStatus.ResolveShortRoot(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"), LinuxFileStatus.EffectiveUserId)
            : Path.GetTempPath();
        SocketRoot = Path.Combine(parent, "xe-strata-" + identity[..24]);
    }

    internal IStrataRuntimeService Service { get; }
    internal StrataHostProbe Probe { get; }
    internal ProcessSpawnReceiptStore Receipts { get; }
    internal TimeProvider Clock { get; }
    internal ILogger Log { get; }

    internal string SocketRoot { get; }

    public bool RequiresRecovery => !Receipts.IsEnabled || Receipts.HasReceipts;

    public void RecoverAfterReaping()
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists(SocketRoot))
        {
            return;
        }

        try
        {
            if (!RequiresRecovery && LinuxFileStatus.IsOwnerOnlyDirectory(SocketRoot, LinuxFileStatus.EffectiveUserId))
            {
                foreach (var directory in Directory.EnumerateDirectories(SocketRoot))
                {
                    RemoveGeneration(directory);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.LogWarning("A previous Strata socket directory could not be inspected.");
        }
    }

    internal void RemoveGeneration(string directory)
    {
        if (!OperatingSystem.IsLinux() || !Guid.TryParseExact(Path.GetFileName(directory), "N", out _)
                                       || !LinuxFileStatus.IsOwnerOnlyDirectory(directory, LinuxFileStatus.EffectiveUserId))
        {
            return;
        }

        try
        {
            // The child can write here. Never traverse its directories or delete files it added.
            File.Delete(Path.Combine(directory, "engine.sock"));
            File.Delete(Path.Combine(directory, "bridge.py"));
            File.Delete(Path.Combine(directory, "launch.json"));
            Directory.Delete(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.LogWarning("A Strata socket directory needs manual attention.");
        }
    }

    public IStrataSession Create(StrataRuntimeLease runtime, StrataRecipe recipe, string source, string output) =>
        new StrataSession(this, runtime, recipe, source, output);
}
