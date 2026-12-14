namespace XE_Local_AI_Engine.Providers.HuggingFace.Implementation;

using XE_Local_AI_Engine.Providers.Abstractions.Gguf;

/// <summary>
///     The per-file write ceiling of <see cref="HfDownloadClient" />: a file with a declared size never grows past it on
///     disk, whatever the server announces or streams.
/// </summary>
/// <remarks>
///     A declared size of 0 means "unknown": the response's own announced total then sets the ceiling (<see cref="Required" />), and a
///     body that announces none stays unbounded. The failure is not transient: a server that serves more bytes than the pinned
///     manifest declares is not retried.
/// </remarks>
internal static class HfDeclaredSize
{
    // Length is sufficient for a staging estimate. Adopting a file also requires verifying any declared digest.
    public static bool MatchesFile(string path, long? sizeBytes) =>
        sizeBytes is > 0 && new FileInfo(path) is { Exists: true } file && file.Length == sizeBytes;

    /// <summary>Throws when <paramref name="bytes" /> (a write position or an announced total) would pass <paramref name="declaredSizeBytes" />.</summary>
    /// <exception cref="HuggingFaceDownloadException">The ceiling would be passed.</exception>
    public static void EnsureWithin(long? bytes, long declaredSizeBytes)
    {
        if (declaredSizeBytes > 0 && bytes > declaredSizeBytes)
        {
            throw new HuggingFaceDownloadException(HuggingFaceDownloadFailure.HashMismatch,
                "The download server sent more bytes than the model file's declared size, so the download was stopped.");
        }
    }

    /// <summary>
    ///     The length a single-stream body must reach exactly: the declared size when known, otherwise the total the response
    ///     itself announced (a validated <c>206</c> <c>Content-Range</c> total, or a <c>200</c>'s <c>Content-Length</c>); 0 when neither is known.
    /// </summary>
    /// <remarks>Without this a lane that declares no size and no digest commits a chunked body that ended cleanly before the length its own headers promised.</remarks>
    /// <exception cref="HuggingFaceDownloadException">The announced total passes the declared size.</exception>
    public static long Required(long? announcedTotalBytes, long declaredSizeBytes)
    {
        EnsureWithin(announcedTotalBytes, declaredSizeBytes);
        return declaredSizeBytes > 0 ? declaredSizeBytes : announcedTotalBytes ?? 0;
    }

    /// <summary>Throws a transient failure when a body that reached EOF at <paramref name="bytes" /> stopped short of <paramref name="declaredSizeBytes" />.</summary>
    /// <remarks>A clean early EOF (a chunked or close-delimited body) is not a complete file: the retry resumes the prefix with <c>Range</c>.</remarks>
    /// <exception cref="HuggingFaceDownloadException">The body ended short of the declared size.</exception>
    public static void EnsureReached(long bytes, long declaredSizeBytes)
    {
        if (declaredSizeBytes > 0 && bytes < declaredSizeBytes)
        {
            throw new HuggingFaceDownloadException(HuggingFaceDownloadFailure.Network,
                "The model download ended before the whole file arrived. Please try again.");
        }
    }

    /// <summary>The single-stream resume cursor to persist for <paramref name="partBytes" /> on disk: complete only once <paramref name="endConfirmed" />.</summary>
    /// <remarks>
    ///     A cursor at the declared size means "commit without a body read", so before the response's EOF was read a full-length partial is
    ///     recorded one byte short. That no longer matches its length, so a restart refetches it instead of committing a prefix of a
    ///     possibly longer body.
    /// </remarks>
    public static long ResumeCursor(long partBytes, long declaredSizeBytes, bool endConfirmed) =>
        endConfirmed || declaredSizeBytes <= 0 || partBytes < declaredSizeBytes ? partBytes : declaredSizeBytes - 1;

    /// <summary>The total a single-stream record keeps for an unsized file whose response announced none, so it is not read as an older record's 0.</summary>
    public const long NoAnnouncedTotal = -1;

    /// <summary>The total a single-stream record keeps: <paramref name="requiredBytes" /> (<see cref="Required" />), or <see cref="NoAnnouncedTotal" />.</summary>
    public static long RecordedTotal(long requiredBytes) =>
        requiredBytes > 0 ? requiredBytes : NoAnnouncedTotal;

    /// <summary>
    ///     Whether a partial of <paramref name="partBytes" /> whose record names <paramref name="recordedTotalBytes" /> may be resumed toward
    ///     <paramref name="declaredSizeBytes" />.
    /// </summary>
    /// <remarks>
    ///     The record must name the declared size, or for an unsized file the total its first response announced (or
    ///     <see cref="NoAnnouncedTotal" /> when it announced none). An unsized record holding 0 predates the announced total, so nothing
    ///     is left to hold a resumed <c>206</c> to and the partial is refetched.
    /// </remarks>
    public static bool AllowsResume(long partBytes, long recordedTotalBytes, long declaredSizeBytes) =>
        (declaredSizeBytes > 0 ? recordedTotalBytes == declaredSizeBytes : recordedTotalBytes is > 0 or NoAnnouncedTotal)
        && (recordedTotalBytes == NoAnnouncedTotal || partBytes <= recordedTotalBytes);
}
