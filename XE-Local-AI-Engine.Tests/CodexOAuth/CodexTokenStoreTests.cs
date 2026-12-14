namespace XE_Local_AI_Engine.Tests.CodexOAuth;

using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Providers.CodexOAuth.Auth;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Mocks;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     Verifies the <see cref="CodexTokenStore" /> persists the OAuth session encrypted at rest, applies
///     user-only file permissions, clears on logout, and fails closed when the stored payload is tampered.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class CodexTokenStoreTests : IDisposable
{
    private const string TokensFileName = "codex-oauth-tokens.enc";

    private readonly string _contentRootPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_contentRootPath))
        {
            Directory.Delete(_contentRootPath, recursive: true);
        }
    }

    [Test]
    public async Task SaveAsync_WhenSessionIsValid_PersistsAndLoadsSession()
    {
        using var store = CreateStore();
        var tokens = CreateTokens();

        await store.SaveAsync(tokens);
        var loaded = await store.LoadAsync();

        var loadedTokens = AssertEx.NotNull(loaded);
        AssertEx.Equal("access-token-value", loadedTokens.AccessToken);
        AssertEx.Equal("refresh-token-value", loadedTokens.RefreshToken);
        AssertEx.Equal("acct_123", loadedTokens.AccountId);
        AssertEx.Equal(tokens.ExpiresUtc, loadedTokens.ExpiresUtc);
    }

    [Test]
    public async Task SaveAsync_WhenUsingDataProtection_DoesNotWriteTokenMaterialInPlaintext()
    {
        using var store = CreateStore(DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_contentRootPath, "keys"))));

        await store.SaveAsync(CreateTokens());

        var payload = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(GetTokensPath()));
        AssertEx.False(payload.Contains("access-token-value", StringComparison.Ordinal));
        AssertEx.False(payload.Contains("refresh-token-value", StringComparison.Ordinal));
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    [UnsupportedOSPlatform("windows")]
    public async Task SaveAsync_WhenRunningOnUnix_SetsTokenFileModeToUserReadWrite()
    {
        using var store = CreateStore();

        await store.SaveAsync(CreateTokens());

        AssertEx.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(GetTokensPath()));
    }

    [Test]
    public async Task ClearAsync_WhenSessionExists_RemovesTokenFile()
    {
        using var store = CreateStore();
        await store.SaveAsync(CreateTokens());

        await store.ClearAsync();

        AssertEx.Null(await store.LoadAsync());
        AssertEx.False(File.Exists(GetTokensPath()));
    }

    [Test]
    public async Task TrySaveRefreshAsync_RequiresBothTheOriginalLoginAndTheLatestTokens()
    {
        using var store = CreateStore(new EphemeralDataProtectionProvider());
        var first = CreateTokens();
        var next = first with
        {
            RefreshToken = "rotated"
        };
        await store.SaveAsync(first);
        var version = store.SessionVersion;

        AssertEx.True(await store.TrySaveRefreshAsync(version, first, next));
        AssertEx.False(await store.TrySaveRefreshAsync(version, first, first));
        AssertEx.Equal(next, await store.LoadAsync());

        await store.ClearAsync();
        AssertEx.False(await store.TrySaveRefreshAsync(version, next, first));
        AssertEx.Null(await store.LoadAsync());

        await store.SaveAsync(next);
        AssertEx.False(await store.TrySaveRefreshAsync(version, next, first));
        AssertEx.Equal(next, await store.LoadAsync());
    }

    [Test]
    public async Task LoadAsync_WhenTokenFileIsTampered_ReturnsNullFailingClosed()
    {
        Directory.CreateDirectory(_contentRootPath);
        await File.WriteAllBytesAsync(GetTokensPath(), [9, 8, 7, 6]);
        var protector = Substitute.For<IDataProtector>();
        protector.CreateProtector(Arg.Any<string>()).Returns(protector);
        protector.Unprotect(Arg.Any<byte[]>()).Returns(_ => throw new CryptographicException("tampered"));
        using var store = CreateStore(protector);

        var loaded = await store.LoadAsync();

        // Kept, not deleted: restoring the key ring that wrote it must still be able to recover the grant.
        AssertEx.Null(loaded);
        AssertEx.False(File.Exists(GetTokensPath()));
        var kept = Directory.GetFiles(_contentRootPath, Path.GetFileName(GetTokensPath()) + ".unreadable-*");
        AssertEx.Equal(expected: 1, kept.Length);
        AssertEx.Equal("09080706", Convert.ToHexString(await File.ReadAllBytesAsync(kept[0])));
    }

    private CodexTokenStore CreateStore(IDataProtectionProvider? dataProtectionProvider = null)
    {
        Directory.CreateDirectory(_contentRootPath);

        return new CodexTokenStore(dataProtectionProvider ?? new MockDataProtector(),
            new FakeNodeDataDirectory(_contentRootPath),
            NullLogger<CodexTokenStore>.Instance);
    }

    private string GetTokensPath()
    {
        return Path.Combine(_contentRootPath, TokensFileName);
    }

    private static CodexTokens CreateTokens()
    {
        return new CodexTokens("access-token-value", "refresh-token-value", DateTimeOffset.UtcNow.AddHours(1), "acct_123");
    }
}
