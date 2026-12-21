namespace XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;

using System.Text.Json;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.ModelConfig;
using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using IssueCode = VllmCustomModelReport.IssueCode;
using ManifestFile = VllmCustomModelDefinition.ManifestFile;

/// <summary>
///     The pre-check of an operator-added vLLM model: pins the commit, builds the hashed manifest from metadata and the
///     small root files, and refuses anything the engine cannot serve on this GPU, before any weight byte is fetched.
/// </summary>
/// <remarks>
///     Inspect and download share the manifest because both come from <see cref="IBaseCheckpointStore.ResolveAsync(string, string?, bool, CancellationToken)" />.
///     Every non-weight file is read in memory under a per-file cap and hashed; weights are only listed. The inspector never
///     writes under the models root and does not know the store.
/// </remarks>
public sealed class VllmCustomModelInspector
{
    public const int MaxSiblings = 10_000;

    /// <summary><c>config.json</c>, <c>tokenizer_config.json</c>, <c>hf_quant_config.json</c> and <c>chat_template.json</c>, kept for parsing.</summary>
    public const long ParsedConfigCapBytes = 4 * MiB;

    public const long TemplateCapBytes = 1 * MiB;

    public const long WeightIndexCapBytes = 8 * MiB;

    /// <summary>Every other non-weight file: hashed while it streams, then dropped.</summary>
    public const long OtherFileCapBytes = 64 * MiB;

    public const long NonWeightTotalCapBytes = 256 * MiB;

    /// <summary>The longest one inspection may take across all its Hub reads, however many files each arrive inside their own bounds.</summary>
    public static readonly TimeSpan MaxInspectionTime = TimeSpan.FromMinutes(10);

    private const long MiB = 1024 * 1024;
    private const string WeightIndexName = "model.safetensors.index.json";
    private const string TemplateName = "chat_template.jinja";

    private static readonly string[] ParsedConfigNames = ["config.json", "tokenizer_config.json", "hf_quant_config.json", "chat_template.json"];
    private static readonly string[] RemoteCodePrefixes = ["configuration_", "modeling_", "tokenization_", "processing_"];

    // The same root pickle extensions the checkpoint resolve refuses; checked here first so its training wording is never the message.
    private static readonly string[] PickleExtensions = [".bin", ".pt", ".pth", ".pkl", ".ckpt"];

    private static readonly string[] OpenLicenses = ["apache-2.0", "mit", "bsd-2-clause", "bsd-3-clause", "cc-by-4.0", "cc0-1.0"];

    private static readonly JsonDocumentOptions IndexOptions = new()
    {
        MaxDepth = VllmModelConfigReader.MaxDepth
    };

    private readonly IBaseCheckpointStore _checkpoints;
    private readonly ISafetensorsRepoDiscovery _discovery;
    private readonly IVllmRuntimePrerequisiteProbe _probe;
    private readonly IVllmRuntimeService _runtime;
    private readonly TimeProvider _time;
    private readonly IHfTokenStore _tokens;

    public VllmCustomModelInspector(ISafetensorsRepoDiscovery discovery, IBaseCheckpointStore checkpoints, IHfTokenStore tokens, IVllmRuntimePrerequisiteProbe probe,
        TimeProvider time, IVllmRuntimeService runtime)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(checkpoints);
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(runtime);
        _runtime = runtime;
        _discovery = discovery;
        _checkpoints = checkpoints;
        _tokens = tokens;
        _probe = probe;
        _time = time;
    }

    /// <summary>
    ///     Inspects <paramref name="repoId" /> at <paramref name="revision" /> (a 40-hex commit), or at the commit its default
    ///     branch points at now when <paramref name="revision" /> is <see langword="null" />.
    /// </summary>
    public async Task<VllmCustomModelReport> InspectAsync(string repoId, string? revision, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repoId);
        var state = new Inspection
        {
            RepoId = repoId.Trim()
        };
        using var deadline = new CancellationTokenSource(MaxInspectionTime, _time);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            return await InspectCoreAsync(state, revision, bound.Token);
        }
        catch (InspectionStopException stop)
        {
            return Refused(state, stop.Code, stop.Message);
        }
        // A cancellation the caller did not ask for is a client timeout or the inspection deadline.
        catch (Exception exception) when (exception is HttpRequestException || (exception is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return Refused(state, IssueCode.Unreachable, "Hugging Face could not be reached. Try again.");
        }
    }

    private async Task<VllmCustomModelReport> InspectCoreAsync(Inspection state, string? revision, CancellationToken ct)
    {
        var runtime = _runtime.GetStatus();
        if (!VllmCustomModelDefinition.IsValidRepo(state.RepoId))
        {
            throw Stop(IssueCode.InvalidRepo, "The repo id must be a Hugging Face org/name without '--'.");
        }

        if (revision is not null && !IsCommit(revision))
        {
            throw Stop(IssueCode.InvalidRevision, "The revision must be a 40-character lowercase commit hash.");
        }

        var sha = revision ?? await _discovery.ResolveDefaultBranchAsync(state.RepoId, ct);
        if (sha is null || !IsCommit(sha))
        {
            throw Stop(IssueCode.NotFound, "The repo could not be read from Hugging Face, or it reported no commit to pin.");
        }

        state.Revision = sha;
        var detail = await ReadRepoAsync(state, sha, ct);
        CheckFileList(detail.Files);
        if (detail.IsGated && !await _tokens.HasTokenAsync(ct))
        {
            throw Stop(IssueCode.GatedNoToken, "This repo is gated: add a Hugging Face token in Node Settings and accept the license on the repo page.");
        }

        BaseCheckpointManifest manifest;
        try
        {
            manifest = await _checkpoints.ResolveAsync(state.RepoId, sha, includeServingFiles: true, ct);
        }
        catch (BaseCheckpointNotTrainableException)
        {
            throw Stop(IssueCode.NoWeights, "The repo has no usable safetensors weights at its root.");
        }

        var kept = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var files = await ReadNonWeightFilesAsync(state, manifest, kept, ct);
        var facts = Refusing(IssueCode.UnsupportedConfig, () => VllmModelConfigReader.Read(kept, VllmSupportSnapshot.For(runtime)));
        if (!VllmModelConfigReader.HasTokenizer(manifest.Files.Select(static file => file.FileName).ToList()))
        {
            throw Stop(IssueCode.NoTokenizer, "The repo ships no tokenizer (tokenizer.json, tokenizer.model, or vocab.json with merges.txt).");
        }

        var quantization = Refusing(IssueCode.UnsupportedQuantization, () => VllmQuantizationSupport.Classify(facts));
        var gpu = await ProbeGpuAsync(quantization.MinComputeCapability, ct);
        var weights = SelectWeights(manifest, kept);
        var kv = VllmFootprintEstimator.KvShape.From(facts, quantization.KvBytes);
        var fit = VllmFootprintEstimator.AutoFit(weights.Sum(static file => file.SizeBytes), kv, facts.NativeMaxContext, gpu.MemoryTotalMiB);
        if (!fit.IsAccepted)
        {
            throw Stop(IssueCode.TooLarge, fit.Refusal!);
        }

        files.AddRange(weights);
        var pick = VllmModelFamilies.Resolve(facts);
        var definition = new VllmCustomModelDefinition
        {
            Id = VllmCustomModelDefinition.DeriveId(state.RepoId),
            Repo = state.RepoId,
            Revision = sha,
            License = state.License,
            Manifest = files,
            ManifestDigest = VllmCustomModelDefinition.ComputeManifestDigest(files),
            Architecture = facts.Architecture,
            ModelType = facts.ModelType,
            Quantization = quantization.Row.ToString(),
            MinComputeCapability = quantization.MinComputeCapability.ToString(),
            NativeMaxContext = facts.NativeMaxContext,
            KvBytesPerToken = kv.FullBytesPerToken,
            SlidingKvBytesPerToken = kv.SlidingBytesPerToken,
            SlidingWindow = kv.SlidingWindow,
            MaxModelLen = fit.MaxModelLen,
            MaxNumSeqs = fit.MaxNumSeqs,
            GpuMemoryGiB = fit.GpuMemoryGiB,
            HostRamGiB = VllmFootprintEstimator.HostRamGiB,
            ToolParser = VllmCatalog.ToolParserName(pick.ToolParser),
            ReasoningParser = VllmCatalog.ReasoningParserName(pick.ReasoningParser),
            Capabilities = FlagNames(pick.Capabilities),
            Switches = FlagNames(quantization.Switches)
        };
        if ((definition.ValidateStructure() ?? definition.ValidateRow()) is { } problem)
        {
            throw Stop(IssueCode.InvalidDefinition, problem);
        }

        var current = _runtime.GetStatus();
        if ((current.BlockedReason ?? current.Target?.Blocked(gpu) ?? VllmSupportSnapshot.For(current).Refusal(definition.ToEntry())) is { } refusal)
        {
            throw Stop(IssueCode.UnsupportedConfig, refusal);
        }

        if (VllmLaunchIdentity.ExecutionIdentity(runtime, gpu) != VllmLaunchIdentity.ExecutionIdentity(current, gpu))
        {
            throw Stop(IssueCode.UnsupportedConfig, "The selected vLLM profile changed. Inspect the repo again.");
        }

        var trusted = GgufPublisherTrust.IsTrustedPublisher(state.RepoId);
        return new VllmCustomModelReport
        {
            RepoId = state.RepoId,
            Revision = sha,
            License = state.License,
            IsGated = state.IsGated,
            IsTrustedPublisher = trusted,
            Warnings = Warnings(state, trusted),
            ConfirmationDigest = VllmLaunchIdentity.ConfirmationDigest(definition.ManifestDigest, runtime, gpu),
            Definition = definition,
            GpuTotalMiB = gpu.MemoryTotalMiB
        };
    }

    // The repo at the pin, which must answer with its own canonical id, at that commit, and explicitly public.
    private async Task<SafetensorsRepoDetail> ReadRepoAsync(Inspection state, string sha, CancellationToken ct)
    {
        var detail = await _discovery.GetRepoAtAsync(state.RepoId, sha, ct)
                     ?? throw Stop(IssueCode.NotFound, "The repo could not be read from Hugging Face at the pinned commit.");
        if (detail.CanonicalId is not { } canonical || !string.Equals(canonical, state.RepoId, StringComparison.OrdinalIgnoreCase)
                                                    || !VllmCustomModelDefinition.IsValidRepo(canonical))
        {
            throw Stop(IssueCode.NotCanonical, "Hugging Face did not confirm this repo's id.");
        }

        if (!string.Equals(detail.Revision, sha, StringComparison.Ordinal))
        {
            throw Stop(IssueCode.NotFound, "Hugging Face did not answer at the pinned commit.");
        }

        state.RepoId = canonical;
        state.License = detail.License;
        state.IsGated = detail.IsGated;
        if (VllmCatalog.Entries.Any(entry => string.Equals(entry.Repo, canonical, StringComparison.OrdinalIgnoreCase)))
        {
            throw Stop(IssueCode.InCatalog, "This model is in the catalog; use its row.");
        }

        return detail.IsPrivate == false
            ? detail
            : throw Stop(IssueCode.Private, "Only public repos can be added.");
    }

    private static void CheckFileList(IReadOnlyList<SafetensorsRepoFile> files)
    {
        if (files.Count > MaxSiblings)
        {
            throw Stop(IssueCode.TooManyFiles, $"The repo lists more than {MaxSiblings} files.");
        }

        var roots = files.Select(static file => file.FileName).Where(static name => !name.Contains('/', StringComparison.Ordinal)).ToList();
        if (roots.Exists(static name => name.EndsWith(".py", StringComparison.OrdinalIgnoreCase)
                                        && Array.Exists(RemoteCodePrefixes, prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))))
        {
            throw Stop(IssueCode.RemoteCode, "The repo ships its own model code, which the engine never runs.");
        }

        if (roots.Exists(static name => Array.Exists(PickleExtensions, extension => name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))))
        {
            throw Stop(IssueCode.PickleWeights, "The repo ships pickle files (.bin, .pt, .pth, .pkl or .ckpt) at its root, which the engine never loads.");
        }

        // The whole list, not the root: the checkpoint resolve drops subfolders, so weights there would pass unseen beside usable root ones.
        if (files.Any(static file => file.FileName.Contains('/', StringComparison.Ordinal) && IsWeightFile(file.FileName)))
        {
            throw Stop(IssueCode.BadWeights, "The repo ships weight files in a subfolder, which the engine never loads.");
        }
    }

    private static bool IsWeightFile(string name) =>
        name.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) || Array.Exists(PickleExtensions, extension => name.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    // Every non-weight manifest file, read one at a time under its cap and hashed; the parsed ones land in kept.
    private async Task<List<ManifestFile>> ReadNonWeightFilesAsync(Inspection state, BaseCheckpointManifest manifest, Dictionary<string, byte[]> kept, CancellationToken ct)
    {
        var nonWeights = manifest.Files.Where(static file => file.Role != BaseCheckpointFileRole.Weights).ToList();
        if (nonWeights.Sum(static file => Math.Max(file.SizeBytes, 0)) > NonWeightTotalCapBytes)
        {
            throw Stop(IssueCode.FileTooLarge, $"The repo's non-weight files add up to more than {NonWeightTotalCapBytes / MiB} MiB.");
        }

        var files = new List<ManifestFile>(manifest.Files.Count);
        foreach (var file in nonWeights)
        {
            var cap = CapOf(file.FileName, out var keep);
            if (file.SizeBytes <= 0 || file.SizeBytes > cap)
            {
                throw Stop(IssueCode.FileTooLarge, $"The file {VllmModelConfigReader.Quote(file.FileName)} is larger than {cap / MiB} MiB or has no declared size.");
            }

            // The config reader checks its own files; every other .json, at any size its cap admits, gets the download's auto_map rule (at any depth) here.
            var json = file.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !ParsedConfigNames.Contains(file.FileName, StringComparer.Ordinal);
            var content = await ReadFileAsync(state, file, cap, keep || json, ct);
            if (file.Sha256 is { } published && !string.Equals(published, content.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw Stop(IssueCode.FileMismatch, $"The file {VllmModelConfigReader.Quote(file.FileName)} does not match the SHA-256 the Hub publishes.");
            }

            if (json)
            {
                RefuseAutoMap(file.FileName, content.Bytes);
            }

            if (keep)
            {
                kept[file.FileName] = content.Bytes.ToArray();
            }

            files.Add(ToManifestFile(file, content.Sha256));
        }

        return files;
    }

    // The download's rule (VllmModelArtifacts.RefuseRemoteCodeAsync) at inspect, so the refusal lands in the report rather than in a failed download.
    private static void RefuseAutoMap(string fileName, ReadOnlyMemory<byte> bytes)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes, IndexOptions);
        }
        catch (JsonException)
        {
            throw Stop(IssueCode.UnsupportedConfig, $"The file {VllmModelConfigReader.Quote(fileName)} is not valid JSON.");
        }

        using (document)
        {
            if (VllmModelConfigReader.ContainsAutoMap(document.RootElement))
            {
                throw Stop(IssueCode.RemoteCode, $"The file {VllmModelConfigReader.Quote(fileName)} declares auto_map: it names remote code, which the engine never runs.");
            }
        }
    }

    private async Task<SafetensorsFileContent> ReadFileAsync(Inspection state, BaseCheckpointFile file, long cap, bool keep, CancellationToken ct)
    {
        try
        {
            return await _discovery.ReadFileAsync(new SafetensorsFileRequest
                {
                    RepoId = state.RepoId,
                    Revision = state.Revision!,
                    FileName = file.FileName,
                    DeclaredSizeBytes = file.SizeBytes,
                    CapBytes = cap,
                    Gated = state.IsGated,
                    KeepBytes = keep
                },
                ct);
        }
        catch (SafetensorsReadException exception)
        {
            var name = VllmModelConfigReader.Quote(file.FileName);
            throw exception.Failure switch
            {
                SafetensorsReadFailure.TooLarge => Stop(IssueCode.FileTooLarge, $"The file {name} is larger than {cap / MiB} MiB or has no declared size."),
                SafetensorsReadFailure.Overrun or SafetensorsReadFailure.ShortBody => Stop(IssueCode.FileMismatch, $"The file {name} is not the size the repo declares."),
                SafetensorsReadFailure.Unauthorized => Stop(IssueCode.NoAccess, "Your Hugging Face token has no access to this repo yet. Accept the license on the repo page."),
                SafetensorsReadFailure.UntrustedOrigin => Stop(IssueCode.GatedUntrustedOrigin, "This repo is gated, and the token is only sent to https://huggingface.co."),
                _ => Stop(IssueCode.Unreachable, $"The file {name} could not be read from Hugging Face.")
            };
        }
    }

    private async Task<VllmGpu> ProbeGpuAsync(Version minimum, CancellationToken ct)
    {
        var report = await _probe.ProbeAsync(ct);
        if (!report.Supported || report.Gpu is not { MemoryTotalMiB: > 0 } gpu || !Version.TryParse(gpu.ComputeCapability, out var capability))
        {
            throw Stop(IssueCode.GpuUnavailable, "The engine could not read this node's GPU, so it cannot check the model against it.");
        }

        return capability >= minimum
            ? gpu
            : throw Stop(IssueCode.GpuTooOld, $"This model's format needs compute capability {minimum} or newer; this GPU reports {capability}.");
    }

    // With an index, exactly its distinct weight_map values; without one, every root safetensors file. Each must be sized and hashed.
    private static List<ManifestFile> SelectWeights(BaseCheckpointManifest manifest, Dictionary<string, byte[]> kept)
    {
        var roots = manifest.Files.Where(static file => file.Role == BaseCheckpointFileRole.Weights).ToDictionary(static file => file.FileName, StringComparer.Ordinal);
        var names = kept.TryGetValue(WeightIndexName, out var index) ? IndexedWeightNames(index) : roots.Keys.ToList();
        var weights = new List<ManifestFile>(names.Count);
        foreach (var name in names.Distinct(StringComparer.Ordinal))
        {
            if (!VllmCustomModelDefinition.IsSafeFileName(name))
            {
                throw Stop(IssueCode.BadWeights, $"The weight file {VllmModelConfigReader.Quote(name)} has a file name the engine does not accept.");
            }

            if (!roots.TryGetValue(name, out var file) || file.SizeBytes <= 0 || file.Sha256 is not { Length: 64 } sha || !sha.All(Uri.IsHexDigit))
            {
                throw Stop(IssueCode.BadWeights, "The weight index names a file that is not a sized, hashed safetensors file at the repo root.");
            }

            weights.Add(ToManifestFile(file, Convert.ToHexStringLower(Convert.FromHexString(sha))));
        }

        return weights.Count > 0 ? weights : throw Stop(IssueCode.NoWeights, "The repo has no usable safetensors weights at its root.");
    }

    private static List<string> IndexedWeightNames(byte[] index)
    {
        try
        {
            using var document = JsonDocument.Parse(index, IndexOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("weight_map", out var map) || map.ValueKind != JsonValueKind.Object)
            {
                throw Stop(IssueCode.BadWeights, "The weight index has no weight_map.");
            }

            return map.EnumerateObject()
                      .Select(static entry => entry.Value.ValueKind == JsonValueKind.String
                          ? entry.Value.GetString()!
                          : throw Stop(IssueCode.BadWeights, "The weight index maps a tensor to something other than a file name."))
                      .ToList();
        }
        catch (JsonException)
        {
            throw Stop(IssueCode.BadWeights, "The weight index is not valid JSON.");
        }
    }

    private static long CapOf(string fileName, out bool keep)
    {
        keep = true;
        if (ParsedConfigNames.Contains(fileName, StringComparer.Ordinal))
        {
            return ParsedConfigCapBytes;
        }

        if (string.Equals(fileName, TemplateName, StringComparison.Ordinal))
        {
            return TemplateCapBytes;
        }

        if (string.Equals(fileName, WeightIndexName, StringComparison.Ordinal))
        {
            return WeightIndexCapBytes;
        }

        keep = false;
        return OtherFileCapBytes;
    }

    private static List<VllmCustomModelReport.Issue> Warnings(Inspection state, bool trusted)
    {
        var warnings = new List<VllmCustomModelReport.Issue>();
        if (!trusted)
        {
            warnings.Add(Issue(IssueCode.UntrustedPublisher, "The engine does not know this publisher. Review the repo before downloading; adding it needs an extra confirmation."));
        }

        if (state.License is null || !OpenLicenses.Contains(state.License, StringComparer.OrdinalIgnoreCase))
        {
            warnings.Add(Issue(IssueCode.LicenseReview, $"Review the license before downloading: https://huggingface.co/{state.RepoId}"));
        }

        warnings.Add(Issue(IssueCode.UntrustedContent,
            "This repo's chat template and tokenizer run inside the engine and shape what the model reads and which tools it calls. Add it only if you trust the publisher."));
        return warnings;
    }

    private static VllmCustomModelReport Refused(Inspection state, IssueCode code, string message) =>
        new()
        {
            RepoId = state.RepoId,
            Revision = state.Revision,
            License = state.License,
            IsGated = state.IsGated,
            IsTrustedPublisher = GgufPublisherTrust.IsTrustedPublisher(state.RepoId),
            Refusals = [Issue(code, message)]
        };

    private static T Refusing<T>(IssueCode code, Func<T> read)
    {
        try
        {
            return read();
        }
        catch (VllmModelRefusedException exception)
        {
            throw Stop(code, exception.Message);
        }
    }

    private static ManifestFile ToManifestFile(BaseCheckpointFile file, string sha256) =>
        new()
        {
            Name = file.FileName,
            SizeBytes = file.SizeBytes,
            Sha256 = sha256,
            Role = file.Role.ToString()
        };

    private static List<string> FlagNames<TEnum>(TEnum value)
        where TEnum : struct, Enum =>
        Enum.GetValues<TEnum>().Where(flag => !EqualityComparer<TEnum>.Default.Equals(flag, default) && value.HasFlag(flag)).Select(static flag => flag.ToString()).ToList();

    private static bool IsCommit(string value) =>
        value.Length == 40 && value.All(static c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static VllmCustomModelReport.Issue Issue(IssueCode code, string message) =>
        new()
        {
            Code = code,
            Message = message
        };

    private static InspectionStopException Stop(IssueCode code, string message) =>
        new(code, message);

    /// <summary>What the inspect knew when it stopped, so a refused report still names the pin and the repo.</summary>
    private sealed class Inspection
    {
        public required string RepoId { get; set; }

        public string? Revision { get; set; }

        public string? License { get; set; }

        public bool IsGated { get; set; }
    }

    /// <summary>Ends the inspect with one refusal; caught in <see cref="InspectAsync" /> and turned into the report, never thrown out of it.</summary>
    public sealed class InspectionStopException : Exception
    {
        internal InspectionStopException(IssueCode code, string message)
            : base(message)
        {
            Code = code;
        }

        public IssueCode Code { get; }
    }
}
