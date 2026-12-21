namespace XE_Local_AI_Engine.Providers.Vllm.Implementation;

using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Python;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>A qualified, target-specific wheel closure. Imported TOML is never passed to uv.</summary>
internal sealed partial class VllmProfile
{
    internal const int AdapterVersion = 1;
    internal const string Invalid = "The vLLM profile is incomplete or incompatible with this adapter.";

    private static readonly string[] RequiredPackages =
    [
        "vllm", "torch", "torchvision", "torchaudio", "transformers", "xgrammar", "triton", "nvidia-cuda-runtime",
        "flashinfer-python", "flashinfer-cubin", "flashinfer-jit-cache", "flashinfer-jit-cache-sm80", "flashinfer-jit-cache-sm89",
        "flashinfer-jit-cache-sm90a", "flashinfer-jit-cache-sm100a", "flashinfer-jit-cache-sm103a", "flashinfer-jit-cache-sm120f"
    ];

    public required int Adapter { get; init; }
    public required int Revision { get; init; }
    public required string Rid { get; init; }
    public required string Python { get; init; }
    public required string PythonSha256 { get; init; }
    public required string Uv { get; init; }
    public required string UvSha256 { get; init; }
    public required string OriginalProjectSha256 { get; init; }
    public required string OriginalLockSha256 { get; init; }
    public required string Cuda { get; init; }
    public required string MinDriver { get; init; }
    public required string Compute { get; init; }
    public required long InstalledBytes { get; init; }
    public required byte[] Snapshot { get; init; }
    public required Wheel[] Wheels { get; init; }

    [JsonIgnore]
    public string Id { get; private set; } = string.Empty;

    internal long DownloadBytes => Wheels.Sum(static wheel => wheel.Bytes);
    internal long FreeBytes => DownloadBytes + (2 * InstalledBytes) + (2L << 30);

    internal string Package(string name) =>
        Wheels.Single(w => w.Name == name).Version;

    internal static VllmProfile Parse(byte[] bytes)
    {
        var profile = RuntimeProfileTrust.Parse<VllmProfile>(bytes);
        profile.Validate();
        profile.Id = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return profile;
    }

    internal VllmRuntimeTarget Target =>
        new()
        {
            Compute = Compute,
            MinDriver = MinDriver
        };

    internal string? Blocked(VllmGpu? gpu) =>
        Target.Blocked(gpu);

    internal static bool IsDigest(string? value) =>
        SignedRuntimeCatalog.IsDigest(value);

    private void Validate()
    {
        if (Adapter != AdapterVersion || Revision <= 0 || Rid != "linux-x64" || Uv != ManagedPythonPins.UvVersion
            || !Python.StartsWith(ManagedPythonPins.PythonMinor + ".", StringComparison.Ordinal) || !Version.TryParse(Python, out var python)
            || python.Revision >= 0 || python.ToString() != Python
            || !IsDigest(PythonSha256) || !IsDigest(UvSha256) || !IsDigest(OriginalProjectSha256) || !IsDigest(OriginalLockSha256)
            || Cuda is not ("13.0" or "13.2") || !Version.TryParse(MinDriver, out var driver) || driver.ToString() != MinDriver
            || driver.Major < VllmRuntimePrerequisiteProbe.MinimumDriverMajor
            || !Version.TryParse(Compute, out var compute) || compute.ToString() != Compute || compute < VllmRuntimePrerequisiteProbe.MinimumComputeCapability
            || InstalledBytes is <= 0 or > 100L << 30 || Snapshot.Length is 0 or > 1024 * 1024 || Wheels.Length is 0 or > 512)
        {
            throw new InvalidDataException(Invalid);
        }

        if (Wheels.Any(static wheel => wheel is null || !wheel.Valid()))
        {
            throw new InvalidDataException(Invalid);
        }

        var names = Wheels.Select(static wheel => wheel.Name).ToHashSet(StringComparer.Ordinal);
        if (names.Count != Wheels.Length || !RequiredPackages.All(names.Contains) || DownloadBytes > 64L << 30)
        {
            throw new InvalidDataException(Invalid);
        }

        var torch = "+cu" + Cuda.Replace(".", string.Empty, StringComparison.Ordinal);
        var flash = Package("flashinfer-python");
        if (Package("flashinfer-cubin") != flash || Wheels.Any(w => !Compatible(w, torch, flash)))
        {
            throw new InvalidDataException(Invalid);
        }

        var snapshot = RuntimeProfileTrust.Parse<Support>(Snapshot);
        if (snapshot.VllmVersion != Package("vllm") || snapshot.TransformersVersion != Package("transformers")
                                                    || snapshot.Architectures.Count is 0 or > 4096
                                                    || snapshot.Architectures.Any(static a => a.Key.Length is 0 or > 160 || a.Value is not ("text-generation" or "multimodal" or "other"))
                                                    || !ValidNames(snapshot.ModelTypes) || !ValidNames(snapshot.ToolParsers) || !ValidNames(snapshot.ReasoningParsers))
        {
            throw new InvalidDataException(Invalid);
        }
    }

    private static bool ValidNames(string[] names) =>
        names.Length is > 0 and <= 4096 && names.All(static n => n is { Length: > 0 and <= 160 })
                                        && names.Distinct(StringComparer.Ordinal).Count() == names.Length;

    private static bool Compatible(Wheel wheel, string torch, string flash)
    {
        if (wheel.Name is "torch" or "torchvision" or "torchaudio")
        {
            return wheel.Version.EndsWith(torch, StringComparison.Ordinal) && wheel.Source == torch[1..];
        }

        if (wheel.Name.StartsWith("flashinfer-jit-cache", StringComparison.Ordinal))
        {
            return wheel.Source == "flashinfer" && wheel.Version == flash + "+cu130";
        }

        return wheel.Name == "flashinfer-cubin" ? wheel.Source == "flashinfer" : IsDigest(wheel.Source);
    }

    internal sealed class Support
    {
        public required string VllmVersion { get; init; }

        public required string TransformersVersion { get; init; }

        public required Dictionary<string, string> Architectures { get; init; }

        public required string[] ModelTypes { get; init; }

        public required string[] ToolParsers { get; init; }

        public required string[] ReasoningParsers { get; init; }
    }

    [GeneratedRegex(@"\A[a-z0-9]+(?:-[a-z0-9]+)*\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PackageName();

    [GeneratedRegex(@"\A[0-9][a-zA-Z0-9.+_]*\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PackageVersion();

    [GeneratedRegex(@"\A(?:py(?:2\.py)?3-none|cp3(?:[6-9]|1[0-4])-abi3|cp314-(?:cp314|none))-(?:any|manylinux[0-9_]+_x86_64(?:\.manylinux[0-9_]+_x86_64)*)\.whl\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex WheelTarget();

    internal sealed class Wheel
    {
        public required string Name { get; init; }
        public required string Version { get; init; }
        public required string Filename { get; init; }
        public required string Source { get; init; }
        public required string Sha256 { get; init; }
        public required long Bytes { get; init; }

        internal bool Valid()
        {
            if (Name.Length > 96 || Version.Length > 64 || Filename.Length > 240 || Bytes is <= 0 or > 5L << 30
                || !PackageName().IsMatch(Name) || !PackageVersion().IsMatch(Version) || !IsDigest(Sha256))
            {
                return false;
            }

            var prefix = Name.Replace('-', '_') + "-" + Version + "-";
            return Filename.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && WheelTarget().IsMatch(Filename[prefix.Length..]);
        }

        internal Uri DownloadUri() =>
            Source switch
            {
                "flashinfer" => new Uri($"https://github.com/flashinfer-ai/flashinfer/releases/download/v{Version.Split('+')[0]}/{Filename}"),
                "cu130" or "cu132" => new Uri($"https://download-r2.pytorch.org/whl/{Source}/{Uri.EscapeDataString(Filename)}"),
                _ => new Uri($"https://files.pythonhosted.org/packages/{Source[..2]}/{Source[2..4]}/{Source[4..]}/{Filename}")
            };
    }
}
