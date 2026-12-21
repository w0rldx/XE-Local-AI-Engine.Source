namespace XE_Local_AI_Engine.Providers.Strata.Implementation;

using System.Security.Cryptography;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>A reviewed Control and two engines. Profiles cannot supply executable paths, commands or hosts.</summary>
internal sealed class StrataProfile
{
    internal const string RecipeAbi = "xe-strata-1";
    internal static StrataProfile BuiltIn { get; } = LoadBuiltIn();

    public required int Schema { get; init; }
    public required string Version { get; init; }
    public required string Platform { get; init; }
    public required string Abi { get; init; }
    public required Asset Control { get; init; }
    public required Asset Engine { get; init; }
    public required Asset Q4Lite { get; init; }

    internal string Id { get; private set; } = string.Empty;
    internal Asset[] Assets => [Control, Engine, Q4Lite];
    internal long DownloadBytes => Assets.Sum(static asset => asset.Bytes);
    internal long ExpandedBytes => Assets.Sum(static asset => asset.ExpandedBytes);
    internal long RequiredFreeBytes => ExpandedBytes + Assets.Max(static asset => asset.Bytes) + (512L << 20);

    internal RuntimeComponentVersion[] Components =>
    [
        .. Assets.Select(static asset =>
            new RuntimeComponentVersion
            {
                Name = asset.Name,
                Version = asset.Version
            })
    ];

    internal static StrataProfile Parse(byte[] bytes)
    {
        var profile = RuntimeProfileTrust.Parse<StrataProfile>(bytes);
        if (profile is not { Schema: 1, Platform: "linux-x64-cuda13-sm120", Abi: RecipeAbi }
            || !ValidVersion(profile.Version) || profile.Version != profile.Control.Release)
        {
            throw new InvalidDataException("This Strata profile needs a different XE version or platform.");
        }

        profile.Id = Convert.ToHexStringLower(SHA256.HashData(bytes));
        profile.Control.Bind("control", profile.Version);
        profile.Engine.Bind("engine", profile.Version);
        profile.Q4Lite.Bind("q4-lite", profile.Version);
        return profile;
    }

    private static bool ValidVersion(string version) =>
        version.Length <= 24
        && System.Version.TryParse(version, out var parsed) && parsed.Build >= 0 && parsed.Revision < 0
        && parsed.ToString() == version;

    private static StrataProfile LoadBuiltIn()
    {
#pragma warning disable MA0045 // One-time read of an embedded resource during static initialization.
        using var stream = typeof(StrataProfile).Assembly.GetManifestResourceStream("strata.json")!;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return Parse(bytes);
#pragma warning restore MA0045
    }

    internal sealed class Asset
    {
        public required string Release { get; init; }
        public required string Version { get; init; }
        public required long Bytes { get; init; }
        public required string Sha256 { get; init; }
        public required long ExpandedBytes { get; init; }
        public required int Files { get; init; }
        public required string TreeSha256 { get; init; }

        internal string Name { get; private set; } = string.Empty;
        internal Uri Url => new($"https://github.com/Niko1221/Strata/releases/download/v{Release}/strata-{Name}-{Version}-linux-x86_64{(Name == "control" ? "" : "-cuda-cuda13")}.tar.gz");

        internal void Bind(string name, string maximumRelease)
        {
            if (!ValidVersion(Version) || !ValidVersion(Release) || System.Version.Parse(Release) > System.Version.Parse(maximumRelease)
                || Files is <= 0 or > 10000 || Bytes is <= 0 or > (2L << 30) || ExpandedBytes is <= 0 or > (4L << 30)
                || !SignedRuntimeCatalog.IsDigest(Sha256) || !SignedRuntimeCatalog.IsDigest(TreeSha256))
            {
                throw new InvalidDataException("The selected Strata component has invalid pins.");
            }

            Name = name;
        }
    }
}
