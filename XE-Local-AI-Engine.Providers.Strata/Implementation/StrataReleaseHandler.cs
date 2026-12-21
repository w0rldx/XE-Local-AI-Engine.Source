namespace XE_Local_AI_Engine.Providers.Strata.Implementation;

using System.Net;

/// <summary>Allow one GitHub release redirect. Never log the signed redirect query or forward credentials.</summary>
internal sealed class StrataReleaseHandler : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Method != HttpMethod.Get || request.RequestUri is not { IsAbsoluteUri: true, Scheme: "https", Host: "github.com", IsDefaultPort: true, UserInfo.Length: 0 } url
                                             || !url.AbsolutePath.StartsWith("/Niko1221/Strata/releases/download/", StringComparison.Ordinal))
        {
            throw new HttpRequestException("Unrecognized Strata release location.");
        }

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is not (HttpStatusCode.Redirect or HttpStatusCode.TemporaryRedirect or HttpStatusCode.SeeOther))
        {
            return response;
        }

        var target = response.Headers.Location;
        response.Dispose();
        if (target is not { IsAbsoluteUri: true, Scheme: "https", Host: "release-assets.githubusercontent.com", IsDefaultPort: true, UserInfo.Length: 0 })
        {
            throw new HttpRequestException("Unrecognized Strata asset location.");
        }

        using var redirect = new HttpRequestMessage(HttpMethod.Get, target);
        return await base.SendAsync(redirect, cancellationToken).ConfigureAwait(false);
    }
}
