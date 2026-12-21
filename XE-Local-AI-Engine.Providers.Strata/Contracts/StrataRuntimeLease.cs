namespace XE_Local_AI_Engine.Providers.Strata.Contracts;

using XE_Local_AI_Engine.Providers.Strata.Implementation;

public sealed class StrataRuntimeLease : IAsyncDisposable
{
    private readonly FileStream _lease;

    internal StrataRuntimeLease(FileStream lease, string directory, string profileId, StrataDevice device)
    {
        _lease = lease;
        Directory = directory;
        ProfileId = profileId;
        Device = device;
    }

    public string ProfileId { get; }
    public string Identity => Describe(ProfileId, Directory, DeviceIdentity);

    internal static string Describe(string profile, string directory, string device) =>
        $"{profile}/{Path.GetFileName(directory)}/{device}";

    public string DeviceIdentity => Device.Identity;
    public long AvailableVramBytes => (long)Device.FreeMiB << 20;
    internal StrataDevice Device { get; }
    internal string Directory { get; }

    public ValueTask DisposeAsync() =>
        _lease.DisposeAsync();
}
