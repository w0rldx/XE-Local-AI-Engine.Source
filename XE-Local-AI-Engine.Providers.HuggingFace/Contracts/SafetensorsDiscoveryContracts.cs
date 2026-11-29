namespace XE_Local_AI_Engine.Providers.HuggingFace.Contracts;

/// <summary>Sort order of a safetensors repo search; the same choices as the GGUF and image lanes.</summary>
public enum SafetensorsSearchSort
{
    /// <summary>Recency-weighted popularity (the Hub "Trending" ranking). The default.</summary>
    Trending = 0,

    Downloads = 1,

    Likes = 2,

    LastModified = 3
}

/// <summary>A free-text search over the Hub's text-generation safetensors repos.</summary>
public sealed class SafetensorsSearchQuery
{
    /// <summary>Free-text search term; when <see langword="null" /> the trending repos are returned.</summary>
    public string? SearchText { get; init; }

    /// <summary>At most this many results; clamped to 1–30.</summary>
    public int Limit { get; init; } = 30;

    public SafetensorsSearchSort Sort { get; init; } = SafetensorsSearchSort.Trending;
}

/// <summary>One search hit: popularity, gating and license as the listing reports them.</summary>
public sealed class SafetensorsRepoSummary
{
    public required string RepoId { get; init; }

    public required bool IsGated { get; init; }

    public required long Downloads { get; init; }

    public required int Likes { get; init; }

    public required DateTimeOffset LastModified { get; init; }

    public required string? License { get; init; }

    /// <summary>The soft publisher signal of the GGUF lane; never an exclusion.</summary>
    public required bool IsTrustedPublisher { get; init; }
}

/// <summary>One repo read at one commit: its identity, visibility, gating, license and every file with its declared size.</summary>
public sealed class SafetensorsRepoDetail
{
    /// <summary>The <c>id</c> the Hub answered with, or <see langword="null" /> when the response carried none.</summary>
    public required string? CanonicalId { get; init; }

    /// <summary>The <c>private</c> flag, or <see langword="null" /> when the response carried none.</summary>
    public required bool? IsPrivate { get; init; }

    public required bool IsGated { get; init; }

    /// <summary><c>cardData.license</c>, else the <c>license:</c> tag, or <see langword="null" />.</summary>
    public required string? License { get; init; }

    /// <summary>The commit the Hub answered at.</summary>
    public required string Revision { get; init; }

    public required IReadOnlyList<SafetensorsRepoFile> Files { get; init; }
}

/// <summary>One repo file as the Hub lists it.</summary>
public sealed class SafetensorsRepoFile
{
    /// <summary>The repo-relative path; untrusted input.</summary>
    public required string FileName { get; init; }

    public required long SizeBytes { get; init; }

    /// <summary>The LFS SHA-256 the Hub publishes, or <see langword="null" /> for a file stored in git.</summary>
    public required string? Sha256 { get; init; }
}

/// <summary>One bounded read of a root file at a pinned commit.</summary>
public sealed class SafetensorsFileRequest
{
    public required string RepoId { get; init; }

    /// <summary>The 40-hex commit the read is pinned to.</summary>
    public required string Revision { get; init; }

    /// <summary>A root-level file name.</summary>
    public required string FileName { get; init; }

    /// <summary>The size the repo listing declares; the body must be exactly this long.</summary>
    public required long DeclaredSizeBytes { get; init; }

    /// <summary>The largest file this read accepts; a larger declared size is refused before any request.</summary>
    public required long CapBytes { get; init; }

    /// <summary>The repo is gated: the stored token is sent, and only to <c>https://huggingface.co</c>.</summary>
    public required bool Gated { get; init; }

    /// <summary>Return the bytes; otherwise the body is only hashed while it streams and then dropped.</summary>
    public required bool KeepBytes { get; init; }
}

/// <summary>What a bounded read produced.</summary>
public sealed class SafetensorsFileContent
{
    /// <summary>The lowercase hex SHA-256 of the body.</summary>
    public required string Sha256 { get; init; }

    /// <summary>The body when <see cref="SafetensorsFileRequest.KeepBytes" /> was set, else empty.</summary>
    public required ReadOnlyMemory<byte> Bytes { get; init; }
}
