namespace XE_Local_AI_Engine.Providers.HuggingFace.Implementation;

using XE_Local_AI_Engine.Providers.Abstractions.Gguf;

internal sealed partial class HfDownloadClient
{
    /// <summary>
    ///     Drops a partial whose record names any commit other than the immutable one the caller asked for, so neither the
    ///     resume nor the already-complete commit can hand back another version's bytes under the caller's pin.
    /// </summary>
    /// <remarks>
    ///     A record from a mutable ref, or one naming no commit, cannot prove which version wrote the bytes, so it is dropped
    ///     too. A caller asking for a branch keeps the per-attempt checks, which compare the record with what the origin
    ///     resolves now.
    /// </remarks>
    private static async Task DiscardPartialFromAnotherCommitAsync(string partPath, string revision, CancellationToken ct)
    {
        if (!IsFullCommitId(revision) || !File.Exists(partPath + RangeSidecarSuffix))
        {
            return;
        }

        var record = await RangeResumeState.ReadRecordOrNullAsync(partPath + RangeSidecarSuffix, ct).ConfigureAwait(false);
        if (!string.Equals(record?.Revision, revision, StringComparison.OrdinalIgnoreCase))
        {
            DiscardPartial(partPath);
        }
    }

    /// <summary>
    ///     The commit an answer served, held to the caller's immutable <paramref name="pin" /> (null for a branch).
    /// </summary>
    /// <remarks>
    ///     An answer that names no commit (a CDN answer <see cref="HfRedirects" /> found no Hub-stated commit for) is vouched for by
    ///     the pin it was asked at, so its partial is recorded at the pin and resumed by the next pull at that pin instead of dropped.
    ///     An answer naming any other commit is refused before a byte is written.
    /// </remarks>
    private static string ServedCommit(string? pin, string? stated)
    {
        if (pin is null || string.IsNullOrEmpty(stated))
        {
            return pin ?? stated ?? string.Empty;
        }

        return string.Equals(stated, pin, StringComparison.OrdinalIgnoreCase)
            ? pin
            : throw new HuggingFaceDownloadException(HuggingFaceDownloadFailure.Network,
                "Hugging Face served another version of the model than the one requested. Please try again.");
    }

    /// <summary>Whether a value is a full 40-hex git commit id: the only ref that names one version of a file for good.</summary>
    internal static bool IsFullCommitId(string? value)
    {
        return value is { Length: 40 } && value.All(Uri.IsHexDigit);
    }
}
