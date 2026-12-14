namespace XE_Local_AI_Engine.Providers.CodexOAuth.Auth;

using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.CodexOAuth.Contracts;

/// <summary>
///     Encrypted token store mirroring <c>CloudCredentialStore</c>: DataProtection at rest and user-only file
///     permissions via <see cref="SecureFilePermissions" />. Never logs token values.
/// </summary>
/// <remarks>
///     Uses a dedicated protector purpose and a separate <c>.enc</c> file, so it cannot collide with the
///     API-key-shaped cloud credential store.
/// </remarks>
public sealed class CodexTokenStore : ICodexTokenStore, IDisposable
{
    private const string TokensFileName = "codex-oauth-tokens.enc";
    private const string ProtectorPurpose = "WorkerNode.CodexOAuth.Tokens.v1";
    private static readonly JsonSerializerOptions SerializerOptions = JsonSerializerOptions.Web;
    private readonly SemaphoreSlim _lock = new(initialCount: 1, maxCount: 1);
    private readonly ILogger<CodexTokenStore> _logger;
    private readonly IDataProtector _protector;

    private readonly string _tokensPath;
    private long _sessionVersion;

    public CodexTokenStore(IDataProtectionProvider dataProtectionProvider,
        INodeDataDirectory dataDirectory,
        ILogger<CodexTokenStore> logger)
    {
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);
        ArgumentNullException.ThrowIfNull(dataDirectory);
        ArgumentNullException.ThrowIfNull(logger);

        _protector = dataProtectionProvider.CreateProtector(ProtectorPurpose);
        _tokensPath = Path.Combine(dataDirectory.Root, TokensFileName);
        _logger = logger;
    }

    public long SessionVersion => Volatile.Read(ref _sessionVersion);

    public async Task<CodexTokens?> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await LoadLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<CodexTokens?> LoadLockedAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_tokensPath))
        {
            return null;
        }

        try
        {
            var protectedPayload = await File.ReadAllBytesAsync(_tokensPath, cancellationToken).ConfigureAwait(false);
            var payload = _protector.Unprotect(protectedPayload);
            return DeserializeTokens(payload);
        }
        catch (CryptographicException exception)
        {
            _logger.LogWarning(exception, "Codex token decryption failed. Moving the stored Codex tokens aside.");
            MoveTokensFileAsideBestEffort();
            return null;
        }
        catch (JsonException exception)
        {
            _logger.LogWarning(exception, "Codex tokens could not be deserialized. Moving the stored Codex tokens aside.");
            MoveTokensFileAsideBestEffort();
            return null;
        }
        catch (IOException exception)
        {
            _logger.LogWarning(exception, "Codex tokens could not be read from disk.");
            return null;
        }
    }

    public Task SaveAsync(CodexTokens tokens, CancellationToken cancellationToken = default) =>
        SaveCoreAsync(tokens, expected: null, sessionVersion: 0, cancellationToken);

    public Task<bool> TrySaveRefreshAsync(long sessionVersion, CodexTokens expected, CodexTokens refreshed, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        return SaveCoreAsync(refreshed, expected, sessionVersion, cancellationToken);
    }

    private async Task<bool> SaveCoreAsync(CodexTokens tokens, CodexTokens? expected, long sessionVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ValidateTokens(tokens);

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (expected is not null &&
                (sessionVersion != _sessionVersion || !string.Equals(expected.AccountId, tokens.AccountId, StringComparison.Ordinal) ||
                 await LoadLockedAsync(cancellationToken).ConfigureAwait(false) != expected))
            {
                return false;
            }

            var payload = JsonSerializer.SerializeToUtf8Bytes(tokens, SerializerOptions);
            var protectedPayload = _protector.Protect(payload);
            await SecureFilePermissions.WriteAllBytesAtomicAsync(_tokensPath, protectedPayload, cancellationToken).ConfigureAwait(false);
            if (expected is null)
            {
                Interlocked.Increment(ref _sessionVersion);
            }

            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(_tokensPath))
            {
                File.Delete(_tokensPath);
            }

            Interlocked.Increment(ref _sessionVersion);
        }
        finally
        {
            _lock.Release();
        }
    }

    public void Dispose()
    {
        _lock.Dispose();
    }

    private static CodexTokens DeserializeTokens(byte[] payload)
    {
        var tokens = JsonSerializer.Deserialize<CodexTokens>(payload, SerializerOptions);
        return tokens ?? throw new InvalidOperationException("Stored Codex tokens could not be deserialized.");
    }

    private static void ValidateTokens(CodexTokens tokens)
    {
        if (string.IsNullOrWhiteSpace(tokens.AccessToken))
        {
            throw new ArgumentException("Stored Codex tokens are missing an access token.", nameof(tokens));
        }

        if (string.IsNullOrWhiteSpace(tokens.RefreshToken))
        {
            throw new ArgumentException("Stored Codex tokens are missing a refresh token.", nameof(tokens));
        }

        if (string.IsNullOrWhiteSpace(tokens.AccountId))
        {
            throw new ArgumentException("Stored Codex tokens are missing an account id.", nameof(tokens));
        }
    }

    private void MoveTokensFileAsideBestEffort()
    {
        try
        {
            var movedTo = SecureFilePermissions.MoveAsideUnreadable(_tokensPath);
            _logger.LogWarning("The unreadable Codex tokens file was kept as {QuarantinePath}.", movedTo);
        }
        catch (IOException exception)
        {
            _logger.LogWarning(exception, "Failed to move the unreadable Codex tokens file aside.");
        }
        catch (UnauthorizedAccessException exception)
        {
            _logger.LogWarning(exception, "Failed to move the unreadable Codex tokens file aside.");
        }
    }
}
