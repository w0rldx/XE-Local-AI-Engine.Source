namespace XE_Local_AI_Engine.Providers.HuggingFace.Contracts;

/// <summary>
///     Finds and inspects public Hugging Face safetensors text-generation repos without fetching a weight byte: search,
///     an uncached default-branch pin, the repo at a commit, and bounded reads of its small root files.
/// </summary>
/// <remarks>
///     Every read is anonymous unless the repo is gated, and then the stored token goes only to an <c>https</c>
///     <c>huggingface.co</c> origin and never to a redirect target.
/// </remarks>
public interface ISafetensorsRepoDiscovery
{
    Task<IReadOnlyList<SafetensorsRepoSummary>> SearchAsync(SafetensorsSearchQuery query, CancellationToken ct);

    /// <summary>The commit the default branch points at now, read past the metadata cache; <see langword="null" /> when the repo cannot be read.</summary>
    Task<string?> ResolveDefaultBranchAsync(string repoId, CancellationToken ct);

    /// <summary>The repo as the Hub lists it at <paramref name="revision" />, or <see langword="null" /> when it cannot be read.</summary>
    Task<SafetensorsRepoDetail?> GetRepoAtAsync(string repoId, string revision, CancellationToken ct);

    /// <summary>Reads one root file, exactly its declared size, and hashes it.</summary>
    /// <exception cref="SafetensorsReadException">The read was refused or failed; <see cref="SafetensorsReadException.Failure" /> says how.</exception>
    Task<SafetensorsFileContent> ReadFileAsync(SafetensorsFileRequest request, CancellationToken ct);
}

/// <summary>Why a bounded file read did not produce the file.</summary>
public enum SafetensorsReadFailure
{
    /// <summary>The declared size is above the cap, or is not positive; nothing was requested.</summary>
    TooLarge = 0,

    /// <summary>The server announced or sent more than the declared size.</summary>
    Overrun = 1,

    /// <summary>The body ended before the declared size.</summary>
    ShortBody = 2,

    NotFound = 3,

    /// <summary>The Hub answered 401 or 403.</summary>
    Unauthorized = 4,

    /// <summary>A gated read would have sent the token to an origin other than <c>https://huggingface.co</c>; nothing was requested.</summary>
    UntrustedOrigin = 5,

    /// <summary>A network failure, another status, or too many redirects.</summary>
    Unavailable = 6
}

/// <summary>A refused or failed bounded read. The message is user-safe and never carries the token.</summary>
public sealed class SafetensorsReadException : Exception
{
    public SafetensorsReadException()
    {
    }

    public SafetensorsReadException(string message)
        : base(message)
    {
    }

    public SafetensorsReadException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public SafetensorsReadException(SafetensorsReadFailure failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
    }

    public SafetensorsReadFailure Failure { get; } = SafetensorsReadFailure.Unavailable;
}
