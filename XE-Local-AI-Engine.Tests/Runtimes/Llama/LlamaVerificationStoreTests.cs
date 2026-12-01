namespace XE_Local_AI_Engine.Tests.Runtimes.Llama;

using System.Runtime.Versioning;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Client.Testing.Fakes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

/// <summary><see cref="LlamaVerificationStore" />: a write never replaces entries it could not read, and a removal forgets one model only.</summary>
[Category(TestCategories.Unit)]
public sealed class LlamaVerificationStoreTests
{
    [Test]
    [ExcludeOn(OS.Windows)]
    [UnsupportedOSPlatform("windows")]
    public async Task AFileThatCannotBeReadNow_ReadsAsNoBadge_ButFailsAWrite_AndKeepsEveryEntry()
    {
        if (Environment.IsPrivilegedProcess)
        {
            Skip.Test("BLOCKED: a privileged process reads the file whatever mode this test denies the read with.");
        }

        using var temp = new TempDirectory("llama-verification-store");
        using var store = new LlamaVerificationStore(new FakeNodeDataDirectory(temp.Path));
        await store.RecordPassAsync(Pass("org/A-GGUF:Q4_K_M"), CancellationToken.None);
        var path = Path.Combine(temp.Path, LlamaVerificationStore.FileName);

        File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            AssertEx.Null(await store.GetAsync("org/A-GGUF:Q4_K_M", CancellationToken.None), "a badge read of an unreadable file shows no badge.");
            await AssertEx.ThrowsAsync<UnauthorizedAccessException>(() =>
                store.RecordFailureAsync("org/B-GGUF:Q4_K_M", ModelRole.Chat, "failed", keepPass: false, Owned, CancellationToken.None));
        }
        finally
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        AssertEx.NotNull((await store.GetAsync("org/A-GGUF:Q4_K_M", CancellationToken.None))?.Key, "the refused write left the other model's pass in place.");
    }

    [Test]
    public async Task Remove_ForgetsOneModelsPassAndFailure_AndKeepsTheOthers()
    {
        using var temp = new TempDirectory("llama-verification-store");
        using var store = new LlamaVerificationStore(new FakeNodeDataDirectory(temp.Path));
        await store.RecordPassAsync(Pass("org/A-GGUF:Q4_K_M"), CancellationToken.None);
        await store.RecordFailureAsync("org/A-GGUF:Q4_K_M", ModelRole.Chat, "failed", keepPass: true, Owned, CancellationToken.None);
        await store.RecordPassAsync(Pass("org/B-GGUF:Q4_K_M"), CancellationToken.None);

        await store.RemoveAsync("org/A-GGUF:Q4_K_M", CancellationToken.None);
        await store.RemoveAsync("org/Never-GGUF:Q4_K_M", CancellationToken.None);

        AssertEx.Null(await store.GetAsync("org/A-GGUF:Q4_K_M", CancellationToken.None));
        AssertEx.NotNull((await store.GetAsync("org/B-GGUF:Q4_K_M", CancellationToken.None))?.Key);
    }

    private static Task<bool> Owned(CancellationToken ct) => Task.FromResult(true);

    private static LlamaVerificationStore.Entry Pass(string artifactKey) =>
        new()
        {
            ArtifactKey = artifactKey,
            Role = ModelRole.Chat,
            Key = "key",
            VerifiedAtUtc = DateTimeOffset.UnixEpoch
        };
}
