namespace XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;

/// <summary>
///     What <see cref="VllmCustomModelInspector" /> found for one repo: the pin, and either the refusal that stopped it or
///     the default definition the operator confirms with its warnings.
/// </summary>
/// <remarks>
///     The inspect stops at the first refusal, so a refused report carries what was known by then. An accepted one carries
///     the definition with its manifest, digest, facts, auto-fit settings and parsers; overrides are applied to it at Add.
/// </remarks>
public sealed class VllmCustomModelReport
{
    internal string? ConfirmationDigest { get; init; }

    /// <summary>The canonical repo id once the Hub confirmed it, else the id that was asked for.</summary>
    public required string RepoId { get; init; }

    /// <summary>The pinned 40-hex commit, or <see langword="null" /> when none was resolved.</summary>
    public string? Revision { get; init; }

    public string? License { get; init; }

    public bool IsGated { get; init; }

    /// <summary>The soft publisher badge, computed live and never stored.</summary>
    public bool IsTrustedPublisher { get; init; }

    /// <summary>Why the repo cannot be added; empty when it can.</summary>
    public IReadOnlyList<Issue> Refusals { get; init; } = [];

    public IReadOnlyList<Issue> Warnings { get; init; } = [];

    /// <summary>The model as Add would store it with no overrides, or <see langword="null" /> when refused.</summary>
    public VllmCustomModelDefinition? Definition { get; init; }

    /// <summary>The total MiB of the GPU the estimate was fitted to; 0 when no GPU was read.</summary>
    public long GpuTotalMiB { get; init; }

    /// <summary>The exact bytes the download fetches: the manifest's sum.</summary>
    public long DownloadBytes => Definition?.Manifest.Sum(static file => file.SizeBytes) ?? 0;

    public bool IsAccepted => Refusals.Count == 0 && Definition is not null;

    /// <summary>A refusal or warning: a stable code and a user-safe message.</summary>
    public sealed class Issue
    {
        public required IssueCode Code { get; init; }

        public required string Message { get; init; }
    }

    /// <summary>Why an inspect refused or warned.</summary>
    public enum IssueCode
    {
        InvalidRepo = 0,
        InvalidRevision = 1,
        NotFound = 2,

        /// <summary>The Hub did not answer with this repo's own canonical id.</summary>
        NotCanonical = 3,

        /// <summary>The repo is private, or the Hub did not say it is public.</summary>
        Private = 4,
        TooManyFiles = 5,

        /// <summary>Root <c>configuration_*.py</c>, <c>modeling_*.py</c>, <c>tokenization_*.py</c> or <c>processing_*.py</c>.</summary>
        RemoteCode = 6,
        PickleWeights = 7,
        GatedNoToken = 8,
        GatedUntrustedOrigin = 9,

        /// <summary>The Hub answered 401 or 403 to a file read.</summary>
        NoAccess = 10,

        /// <summary>No usable safetensors weights.</summary>
        NoWeights = 11,

        /// <summary>The weight index names a file that is not a sized, hashed root safetensors file, or the repo ships weights in a subfolder.</summary>
        BadWeights = 12,
        FileTooLarge = 13,

        /// <summary>A file was longer or shorter than declared, or did not match its published SHA-256.</summary>
        FileMismatch = 14,
        Unreachable = 15,

        /// <summary>The configs refuse the model: remote code, an architecture or model type, MLA, or the chat template.</summary>
        UnsupportedConfig = 16,
        NoTokenizer = 17,
        UnsupportedQuantization = 18,
        GpuUnavailable = 19,
        GpuTooOld = 20,

        /// <summary>The model does not fit this GPU even at one sequence and the smallest context.</summary>
        TooLarge = 21,

        /// <summary>The definition the inspect built does not validate; a guard, not an expected outcome.</summary>
        InvalidDefinition = 22,

        /// <summary>The repo is a catalog entry's; its catalog row serves it.</summary>
        InCatalog = 23,

        /// <summary>Warning: the publisher is not on the soft trust list; Add needs an extra confirmation.</summary>
        UntrustedPublisher = 100,

        /// <summary>Warning: the license is missing, <c>other</c> or not a common open license.</summary>
        LicenseReview = 101,

        /// <summary>Warning on every report: the template and tokenizer run inside the engine.</summary>
        UntrustedContent = 102
    }
}
