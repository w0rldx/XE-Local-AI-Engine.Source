namespace XE_Local_AI_Engine.Tests.CodexOAuth;

using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using XE_Local_AI_Engine.Providers.CodexOAuth.Auth;
using XE_Local_AI_Engine.Providers.CodexOAuth.Contracts;
using XE_Local_AI_Engine.Providers.CodexOAuth.Options;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     Covers the Codex OAuth login / refresh mechanics: PKCE challenge/verifier binding, callback
///     state validation, code→token exchange, refresh, the <see cref="ICodexAuthService.BeginLogin" /> URL exposure,
///     loopback timeout, and the never-logs-token-material guarantee. The token endpoint is mocked; the loopback
///     listener is real and driven by an in-test HTTP client posing as the OAuth redirect.
/// </summary>
[Category(TestCategories.Integration)]
public sealed class CodexAuthServiceTests : IDisposable
{
    private readonly List<IDisposable> _disposables = [];

    /// <summary>A login whose loopback port is bound: the options that name it, and the handle it produced.</summary>
    private sealed record BoundLogin(CodexOptions Options, CodexLoginHandle Handle);

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }
    }

    [Test]
    public async Task BeginLogin_DoesNotLaunchSystemBrowser()
    {
        var source = await File.ReadAllTextAsync(RepositoryPaths.Combine("XE-Local-AI-Engine.Providers.CodexOAuth", "Auth", "CodexAuthService.cs"));

        AssertEx.False(source.Contains("Process.Start", StringComparison.Ordinal),
            "Codex OAuth login must return the authorize URL to the React client without launching the system browser.");
        AssertEx.False(source.Contains("UseShellExecute = true", StringComparison.Ordinal),
            "Codex OAuth login must not shell-execute the authorize URL.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RefreshAsync_WhenSignedOutOrReplaced_DoesNotRestorePreviousLogin(bool replaced)
    {
        using var temp = new TempDirectory();
        using var store = CodexTestHelpers.CreateStore(temp);
        var original = new CodexTokens("old", "refresh", DateTimeOffset.UtcNow, CodexTestHelpers.AccountId);
        await store.SaveAsync(original);
        await store.ClearAsync();
        var replacement = original with
        {
            AccessToken = "other-login"
        };
        if (replaced)
        {
            await store.SaveAsync(replacement);
        }

        using var handler = new CapturingHttpMessageHandler();
        handler.EnqueueJson(HttpStatusCode.OK, CodexTestHelpers.BuildTokenResponse(CodexTestHelpers.BuildAccountJwt(), "rotated"));
        var service = CreateService(handler, store, out _);

        await AssertEx.ThrowsAsync<CodexAuthException>(() => service.RefreshAsync(original));

        AssertEx.Equal(expected: 0, handler.Requests.Count);
        AssertEx.Equal(replaced ? replacement : null, await store.LoadAsync());
    }

    [Test]
    public async Task RefreshAsync_DifferentAccountInResponse_LeavesTheOriginalSessionAlone()
    {
        using var temp = new TempDirectory();
        using var store = CodexTestHelpers.CreateStore(temp);
        var original = new CodexTokens("old", "refresh", DateTimeOffset.UtcNow, CodexTestHelpers.AccountId);
        await store.SaveAsync(original);
        using var handler = new CapturingHttpMessageHandler();
        handler.EnqueueJson(HttpStatusCode.OK, CodexTestHelpers.BuildTokenResponse(CodexTestHelpers.BuildAccountJwt("other"), "rotated"));
        var service = CreateService(handler, store, out _);

        await AssertEx.ThrowsAsync<CodexAuthException>(() => service.RefreshAsync(original));

        AssertEx.Equal(original, await store.LoadAsync());
    }

    [Test]
    public async Task RefreshAsync_PostsRefreshGrant_AndPersistsRotatedSession()
    {
        using var handler = new CapturingHttpMessageHandler();
        var newAccess = CodexTestHelpers.BuildAccountJwt();
        handler.EnqueueJson(HttpStatusCode.OK, CodexTestHelpers.BuildTokenResponse(newAccess, "rotated-refresh"));
        using var temp = new TempDirectory();
        using var tokenStore = CodexTestHelpers.CreateStore(temp);
        var service = CreateService(handler, tokenStore, out _);
        var current = new CodexTokens("old-access", "old-refresh", DateTimeOffset.UtcNow, CodexTestHelpers.AccountId);
        await tokenStore.SaveAsync(current);
        var sessionVersion = tokenStore.SessionVersion;

        var refreshed = await service.RefreshAsync(current);

        AssertEx.Equal(newAccess, refreshed.AccessToken);
        AssertEx.Equal("rotated-refresh", refreshed.RefreshToken);
        AssertEx.Equal(CodexTestHelpers.AccountId, refreshed.AccountId);
        AssertEx.Contains(handler.Requests[0].Body, "refresh_token");
        AssertEx.Contains(handler.Requests[0].Body, "grant_type");
        AssertEx.Equal(sessionVersion, tokenStore.SessionVersion);
        AssertEx.Equal(refreshed, await tokenStore.LoadAsync());
    }

    [Test]
    public async Task BeginLogin_ExposesAuthorizeUrl_WithPkceS256ChallengeAndState()
    {
        using var handler = new CapturingHttpMessageHandler();
        // Short timeout so the background completion ends promptly and the loopback listener is released.
        var (options, handle) = await BeginLoginAsync(handler, Substitute.For<ICodexTokenStore>(), TimeSpan.FromMilliseconds(150));

        var query = ParseQuery(handle.AuthorizeUrl.Query);

        AssertEx.Equal("S256", query["code_challenge_method"]);
        AssertEx.NotNullOrEmpty(query["code_challenge"]);
        AssertEx.NotNullOrEmpty(query["state"]);
        AssertEx.Equal(options.RedirectUri.ToString(), query["redirect_uri"]);
        // A SHA-256 base64url challenge is 43 chars with no padding.
        AssertEx.Equal(expected: 43, query["code_challenge"].Length);
        AssertEx.False(query["code_challenge"].Contains(value: '=', StringComparison.Ordinal), "challenge must be base64url (no padding)");

        // LIVE-CORRECTNESS (verified against the working opencode reference client):
        // the authorize host is the OAuth issuer auth.openai.com, and the simplified-flow params are present.
        AssertEx.Equal("auth.openai.com", handle.AuthorizeUrl.Host);
        AssertEx.Equal(options.Originator, query["originator"]);
        AssertEx.Equal("true", query["id_token_add_organizations"]);
        AssertEx.Equal("true", query["codex_cli_simplified_flow"]);
        AssertEx.Equal(options.Scope, query["scope"]);

        // Drain the background completion (faults on timeout) so the listener is freed before the test exits.
        await AssertEx.ThrowsAsync<OperationCanceledException>(() => handle.Completion);
    }

    [Test]
    public async Task BeginLogin_WhenCallbackDeliversCode_ExchangesWithMatchingVerifier_AndPersistsSession()
    {
        using var handler = new CapturingHttpMessageHandler();
        var access = CodexTestHelpers.BuildAccountJwt();
        handler.EnqueueJson(HttpStatusCode.OK, CodexTestHelpers.BuildTokenResponse(access, "refresh-1"));
        var tokenStore = Substitute.For<ICodexTokenStore>();
        var (options, handle) = await BeginLoginAsync(handler, tokenStore);

        var query = ParseQuery(handle.AuthorizeUrl.Query);
        var state = query["state"];
        var challenge = query["code_challenge"];

        // Pose as the OAuth provider redirecting to the loopback callback with a code + the original state.
        await DeliverCallbackAsync(options, $"code=auth-code-xyz&state={Uri.EscapeDataString(state)}");

        var tokens = await handle.Completion;

        AssertEx.Equal(access, tokens.AccessToken);
        AssertEx.Equal(CodexTestHelpers.AccountId, tokens.AccountId);
        await tokenStore.Received(1).SaveAsync(Arg.Any<CodexTokens>(), Arg.Any<CancellationToken>());

        // The exchange request must carry the verifier whose SHA-256 base64url equals the authorize challenge (PKCE binding).
        var exchangeBody = handler.Requests[0].Body;
        AssertEx.Contains(exchangeBody, "auth-code-xyz");
        var verifier = ExtractJsonString(exchangeBody, "code_verifier");
        var recomputed = CodexTestHelpers.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        AssertEx.Equal(challenge, recomputed);
    }

    [Test]
    public async Task BeginLogin_WhenCallbackStateDoesNotMatch_FailsLogin()
    {
        using var handler = new CapturingHttpMessageHandler();
        var (options, handle) = await BeginLoginAsync(handler, Substitute.For<ICodexTokenStore>());

        await DeliverCallbackAsync(options, "code=auth-code-xyz&state=not-the-expected-state");

        var ex = await AssertEx.ThrowsAsync<CodexAuthException>(() => handle.Completion);
        AssertEx.Contains(ex.Message, "state did not match");
        AssertEx.Empty(handler.Requests, "a mismatched state must never reach the token exchange");
    }

    [Test]
    public async Task BeginLogin_WhenNoCallbackArrivesBeforeTimeout_FailsWithCancellation()
    {
        using var handler = new CapturingHttpMessageHandler();
        // real-timer: the login timeout IS the subject's own input — the service arms it with
        // CancellationTokenSource.CancelAfter, which takes no TimeProvider, and the assertion is that it fires.
        var (_, handle) = await BeginLoginAsync(handler, Substitute.For<ICodexTokenStore>(), TimeSpan.FromMilliseconds(150));

        await AssertEx.ThrowsAsync<OperationCanceledException>(() => handle.Completion);
    }

    [Test]
    public async Task RefreshAsync_WhenTokenEndpointFails_ThrowsWithoutLoggingTokenMaterial()
    {
        using var handler = new CapturingHttpMessageHandler();
        handler.EnqueueJson(HttpStatusCode.BadRequest, json: """{"error":"invalid_grant"}""");
        var logger = new RecordingLogger<CodexAuthService>();
        using var temp = new TempDirectory();
        using var tokenStore = CodexTestHelpers.CreateStore(temp);
        var service = CreateService(handler, tokenStore, out _, logger: logger);
        var current = new CodexTokens("secret-access-abc", "secret-refresh-def", DateTimeOffset.UtcNow, CodexTestHelpers.AccountId);
        await tokenStore.SaveAsync(current);

        await AssertEx.ThrowsAsync<CodexAuthException>(() => service.RefreshAsync(current));

        AssertEx.Equal(expected: 1, handler.Requests.Count);
        AssertEx.Equal(current, await tokenStore.LoadAsync());
        AssertEx.False(logger.AllText.Contains("secret-access-abc", StringComparison.Ordinal), "access token must never be logged");
        AssertEx.False(logger.AllText.Contains("secret-refresh-def", StringComparison.Ordinal), "refresh token must never be logged");
    }

    /// <summary>
    ///     Begins a login on a loopback port that is a <b>candidate</b> until <c>BeginLogin</c> has actually bound it.
    ///     The bind is retried on the service's own in-use signal — <see cref="CodexAuthException" /> out of
    ///     <c>listener.Start()</c> — so a port another process claimed inside the reserve/bind window is answered by
    ///     taking a different one rather than by failing the test or, worse, by two listeners sharing the port and the
    ///     callback landing on the wrong one.
    /// </summary>
    private Task<BoundLogin> BeginLoginAsync(CapturingHttpMessageHandler handler,
        ICodexTokenStore tokenStore,
        TimeSpan? loginTimeout = null) =>
        LoopbackPort.BindWithRetryAsync<BoundLogin>(port =>
        {
            var service = CreateService(handler, tokenStore, out var options, loginTimeout, port: port);
            try
            {
                return Task.FromResult<BoundLogin?>(new BoundLogin(options, service.BeginLogin()));
            }
            catch (CodexAuthException)
            {
                return Task.FromResult<BoundLogin?>(null);
            }
        });

    private CodexAuthService CreateService(CapturingHttpMessageHandler handler,
        ICodexTokenStore tokenStore,
        out CodexOptions options,
        TimeSpan? loginTimeout = null,
        ILogger<CodexAuthService>? logger = null,
        int? port = null)
    {
        options = new CodexOptions
        {
            CallbackPort = port ?? LoopbackPort.Reserve(),
            // Failure deadlines, not sleeps: a green run never reaches them, and a contended runner must not be able
            // to starve a loopback round trip past a bound sized for an idle box.
            LoginTimeout = loginTimeout ?? TestBudgets.Contended,
            TokenRequestTimeout = TestBudgets.Contended
        };

        // The test owns the handler (via `using`); this client must not dispose it.
        var httpClient = new HttpClient(handler, disposeHandler: false);
        _disposables.Add(httpClient);
        return new CodexAuthService(Options.Create(options), httpClient, tokenStore, logger ?? NullLogger<CodexAuthService>.Instance, TimeProvider.System);
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.TrimStart('?').Split(separator: '&', StringSplitOptions.RemoveEmptyEntries))
        {
            var index = pair.IndexOf(value: '=', StringComparison.Ordinal);
            if (index < 0)
            {
                result[Uri.UnescapeDataString(pair)] = string.Empty;
                continue;
            }

            var key = Uri.UnescapeDataString(pair[..index]);
            var value = Uri.UnescapeDataString(pair[(index + 1)..]);
            result[key] = value;
        }

        return result;
    }

    /// <summary>
    ///     Poses as the OAuth provider redirecting to the loopback callback. No retry and no sleep: <c>BeginLogin</c>
    ///     starts the listener synchronously before it returns the authorize URL, so by the time a caller can reach
    ///     this method the port is bound and the OS queues the connection. A refusal here is a real defect, and
    ///     retrying past it would only hide which one.
    /// </summary>
    private static async Task DeliverCallbackAsync(CodexOptions options, string queryString)
    {
        using var client = new HttpClient
        {
            // A failure deadline for a loopback round trip, sized for a contended runner rather than an idle box.
            Timeout = TestBudgets.Contended
        };
        var callbackUri = new Uri($"http://localhost:{options.CallbackPort}{options.CallbackPath}?{queryString}");
        using var response = await client.GetAsync(callbackUri);
    }

    private static string ExtractJsonString(string json, string propertyName)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty(propertyName).GetString()!;
    }
}
