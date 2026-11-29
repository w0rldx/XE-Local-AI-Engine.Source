namespace XE_Local_AI_Engine.Providers.HuggingFace.Implementation;

/// <summary>
///     The one place that decides whether a request may carry the stored Hugging Face token: only when its own target is
///     <c>https://huggingface.co</c> on the default port.
/// </summary>
/// <remarks>
///     A configured download mirror, any other host, plain http and a non-default port never see the token, and each hop
///     of a redirect is judged by its own target, so a redirect away from the Hub drops it.
/// </remarks>
internal static class HfTokenOrigin
{
    /// <summary>The only host the token is ever sent to.</summary>
    public const string TrustedHost = "huggingface.co";

    /// <summary>Whether a request to <paramref name="target" /> may carry the token.</summary>
    public static bool MayCarryToken(Uri? target) =>
        target is { IsAbsoluteUri: true } && target.Scheme == Uri.UriSchemeHttps && target.IsDefaultPort
        && string.Equals(target.Host, TrustedHost, StringComparison.OrdinalIgnoreCase);
}
