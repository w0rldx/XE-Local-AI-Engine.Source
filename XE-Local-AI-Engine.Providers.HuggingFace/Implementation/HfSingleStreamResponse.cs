namespace XE_Local_AI_Engine.Providers.HuggingFace.Implementation;

using System.Net;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;

/// <summary>
///     Decides where the single-stream path writes a response's body: appended to the partial, or over it from byte 0.
/// </summary>
/// <remarks>
///     The body lands at the offset the partial ends at, not at the offset the response claims, so a <c>206</c> that
///     describes any other run would splice bytes into a file that never existed upstream, committed as genuine whenever no
///     sha256 is known. The parallel path holds its chunks to the same exact range before writing.
/// </remarks>
internal static class HfSingleStreamResponse
{
    /// <summary>
    ///     Whether the body of <paramref name="response" /> (a <c>200</c> or <c>206</c>) continues the
    ///     <paramref name="existingPartBytes" /> already on disk; <see langword="false" /> means it replaces them.
    /// </summary>
    /// <remarks>
    ///     A <c>200</c> is the whole file (the origin ignored <c>Range</c>). A <c>206</c> must cover exactly the rest of the
    ///     file: start at the partial's end, run to the last byte of the total the partial's record holds, and carry no
    ///     <c>Content-Length</c> other than that span. Anything else drops the partial and fails transiently, so the retry
    ///     asks for the whole file without <c>Range</c>, as the 416 and moved-commit refusals do; keeping the prefix would
    ///     send the same <c>Range</c> to an origin that just answered it wrongly.
    /// </remarks>
    /// <exception cref="HuggingFaceDownloadException">The <c>206</c> describes other bytes than the rest of the file.</exception>
    public static bool Continues(HttpResponseMessage response, string partPath, long existingPartBytes, long recordedTotalBytes)
    {
        if (response.StatusCode != HttpStatusCode.PartialContent)
        {
            return false;
        }

        var range = response.Content.Headers.ContentRange;
        var contentLength = response.Content.Headers.ContentLength;
        if (range is { From: { } from, To: { } to, Length: { } total }
            && from == existingPartBytes && to == total - 1
            && (recordedTotalBytes <= 0 || total == recordedTotalBytes)
            && (contentLength is null || contentLength == to - from + 1))
        {
            return from > 0;
        }

        HfDownloadClient.DiscardPartial(partPath);
        throw new HuggingFaceDownloadException(HuggingFaceDownloadFailure.Network,
            "The model download server returned the wrong byte range. Retrying from the start.");
    }

    /// <summary>The whole file's length as <paramref name="response" /> announces it, or the declared size; <see langword="null" /> when neither is known.</summary>
    public static long? AnnouncedTotal(HttpResponseMessage response, bool appending, long existingPartBytes, long declaredSizeBytes)
    {
        // For a 206 the Content-Range total is authoritative; otherwise fall back to Content-Length / the known size.
        var rangeTotal = response.Content.Headers.ContentRange?.Length;
        if (rangeTotal is > 0)
        {
            return rangeTotal;
        }

        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength is > 0)
        {
            return appending ? existingPartBytes + contentLength : contentLength;
        }

        return declaredSizeBytes > 0 ? declaredSizeBytes : null;
    }
}
