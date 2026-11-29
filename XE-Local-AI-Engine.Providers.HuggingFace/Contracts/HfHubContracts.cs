namespace XE_Local_AI_Engine.Providers.HuggingFace.Contracts;

/// <summary>
///     One Hub listing request. <see cref="Filter" /> is a <b>tag</b> facet (<c>gguf</c>) and
///     <see cref="PipelineTag" /> a <b>task</b> facet (<c>text-to-image</c>); either, both or neither may be set.
///     <see cref="Sort" /> is the raw Hub token (<c>trendingScore|downloads|likes|lastModified</c>).
/// </summary>
internal sealed record HubListQuery
{
    public string? Filter { get; init; }

    public string? PipelineTag { get; init; }

    public required string Sort { get; init; }

    public int Limit { get; init; } = 30;

    public string? SearchText { get; init; }
}

/// <summary>A repo as it appears in the Hub GGUF listing (filenames only, no per-file size).</summary>
internal sealed class HubModelSummary
{
    public required string RepoId { get; init; }

    public required bool IsGated { get; init; }

    public required long Downloads { get; init; }

    public required int Likes { get; init; }

    public required DateTimeOffset LastModified { get; init; }

    public required string? License { get; init; }

    public required IReadOnlyList<string> FileNames { get; init; }
}

/// <summary>One repo's inspected detail with per-file blob metadata.</summary>
internal sealed class HubModelDetail
{
    /// <summary>The response's <c>id</c>, else the id that was asked for.</summary>
    public required string RepoId { get; init; }

    /// <summary>The response's own <c>id</c>, or <see langword="null" /> when it carries none.</summary>
    public string? CanonicalId { get; init; }

    /// <summary>The response's <c>private</c> flag, or <see langword="null" /> when it carries none.</summary>
    public bool? IsPrivate { get; init; }

    public required bool IsGated { get; init; }

    public required string? License { get; init; }

    /// <summary>The value of the first <c>license:</c> tag, or <see langword="null" />; a fallback when <c>cardData</c> names no license.</summary>
    public string? LicenseTag { get; init; }

    public required string Revision { get; init; }

    public required IReadOnlyList<HubRepoFile> Files { get; init; }

    public long Downloads { get; init; }

    public int Likes { get; init; }

    public DateTimeOffset LastModified { get; init; }
}

/// <summary>One sibling file's resolved size + optional LFS sha256.</summary>
internal sealed record HubRepoFile
{
    public required string FileName { get; init; }

    public required long SizeBytes { get; init; }

    public required string? Sha256 { get; init; }
}
