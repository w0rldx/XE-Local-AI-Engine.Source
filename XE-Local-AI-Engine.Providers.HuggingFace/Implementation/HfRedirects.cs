namespace XE_Local_AI_Engine.Providers.HuggingFace.Implementation;

using System.Net;
using System.Net.Http.Headers;

/// <summary>
///     Follows a Hub request's redirects by hand over a client that does not follow them itself, so each hop is judged
///     by its own target.
/// </summary>
/// <remarks>
///     A hop carries the stored token only while its target is the Hub (<see cref="HfTokenOrigin" />), keeps the
///     request's <c>Range</c>, and is refused unless it is https. An automatic redirect drops <c>Authorization</c>, which a
///     gated repo's small files cannot afford: the Hub answers them with a relative redirect to its own
///     <c>/api/resolve-cache/</c> path that needs the token.
/// </remarks>
internal static class HfRedirects
{
    /// <summary>The most redirects one request follows before it is refused.</summary>
    public const int MaxRedirects = 5;

    private const string RepoCommitHeader = "X-Repo-Commit";

    /// <summary>
    ///     Sends <paramref name="request" /> and every redirect it is answered with, returning the first response that is
    ///     not a redirect.
    /// </summary>
    /// <remarks>
    ///     The commit the Hub names on its own hop (<c>X-Repo-Commit</c>), which a CDN answer does not repeat, is carried onto the
    ///     returned answer; a chain whose hops name two different commits is refused.
    /// </remarks>
    /// <param name="noRedirectClient">A client that does not follow redirects itself.</param>
    /// <param name="request">The first hop; the caller keeps owning it.</param>
    /// <param name="token">The stored token, or null; set only on a hop whose own target may carry it.</param>
    /// <param name="refuse">Builds the caller's failure for a non-https target or too many redirects.</param>
    /// <param name="ct">The caller's cancellation.</param>
    public static async Task<HttpResponseMessage> SendAsync(HttpClient noRedirectClient,
        HttpRequestMessage request,
        string? token,
        Func<string, Exception> refuse,
        CancellationToken ct)
    {
        // The hop this method created, if any; the first one stays the caller's.
        HttpRequestMessage? owned = null;
        try
        {
            var hop = request;
            string? commit = null;
            for (var redirects = 0; redirects <= MaxRedirects; redirects++)
            {
                Authorize(hop, token);
                var response = await noRedirectClient.SendAsync(hop, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                var stated = StatedCommit(response);
                if (commit is not null && stated is not null && !string.Equals(stated, commit, StringComparison.OrdinalIgnoreCase))
                {
                    response.Dispose();
                    throw refuse("Hugging Face named two different versions of the file for one request.");
                }

                commit ??= stated;
                if (!IsRedirect(response.StatusCode) || response.Headers.Location is not { } location)
                {
                    if (stated is null && commit is not null)
                    {
                        response.Headers.TryAddWithoutValidation(RepoCommitHeader, commit);
                    }

                    return response;
                }

                var target = location.IsAbsoluteUri ? location : new Uri(hop.RequestUri!, location);
                response.Dispose();
                if (target.Scheme != Uri.UriSchemeHttps)
                {
                    throw refuse("Hugging Face redirected the request to an address that is not https.");
                }

                var previous = owned;
                owned = new HttpRequestMessage(hop.Method, target);
                owned.Headers.Range = hop.Headers.Range;
                previous?.Dispose();
                hop = owned;
            }

            throw refuse("Hugging Face redirected the request too many times.");
        }
        finally
        {
            // A GET hop owns no content, so releasing it under a response still being read is safe.
            owned?.Dispose();
        }
    }

    /// <summary>Sets the bearer token on <paramref name="request" /> when there is one and its own target may carry it.</summary>
    public static void Authorize(HttpRequestMessage request, string? token)
    {
        request.Headers.Authorization = !string.IsNullOrWhiteSpace(token) && HfTokenOrigin.MayCarryToken(request.RequestUri)
            ? new AuthenticationHeaderValue("Bearer", token)
            : null;
    }

    private static string? StatedCommit(HttpResponseMessage response) =>
        response.Headers.TryGetValues(RepoCommitHeader, out var values) && values.FirstOrDefault() is { Length: > 0 } commit ? commit : null;

    private static bool IsRedirect(HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;
}
