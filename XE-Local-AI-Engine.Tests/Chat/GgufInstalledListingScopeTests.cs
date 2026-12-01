namespace XE_Local_AI_Engine.Tests.Chat;

using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The request-local read sharing the model list opens: one read per source inside a scope, a fresh read outside it.</summary>
[Category(TestCategories.Unit)]
public sealed class GgufInstalledListingScopeTests
{
    [Test]
    public async Task InsideAScope_EveryLookupSharesOneListing()
    {
        var store = Store();
        using (GgufInstalledListingScope.Begin())
        {
            _ = await GgufInstalledListingScope.ListAsync(store, CancellationToken.None);
            _ = await GgufInstalledListingScope.ListAsync(store, CancellationToken.None);
        }

        _ = await store.Received(1).ListInstalledModelsAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AFlowThatCapturedTheScope_ReadsAfreshOnceTheScopeIsDisposed()
    {
        var store = Store();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task detached;
        using (GgufInstalledListingScope.Begin())
        {
            _ = await GgufInstalledListingScope.ListAsync(store, CancellationToken.None);
            // A task started inside the request captures its execution context, scope included, and outlives the request.
            detached = Task.Run(async () =>
            {
                await release.Task;
                _ = await GgufInstalledListingScope.ListAsync(store, CancellationToken.None);
            });
        }

        release.SetResult();
        await detached;

        _ = await store.Received(2).ListInstalledModelsAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task TwoReadsOfOneSourceWithOneResultType_AreNotShared()
    {
        var source = new TwoReads();
        using (GgufInstalledListingScope.Begin())
        {
            AssertEx.Equal(1, await GgufInstalledListingScope.ShareAsync(source, source.FirstAsync, CancellationToken.None));
            AssertEx.Equal(2, await GgufInstalledListingScope.ShareAsync(source, source.SecondAsync, CancellationToken.None));
            AssertEx.Equal(1, await GgufInstalledListingScope.ShareAsync(source, source.FirstAsync, CancellationToken.None));
        }

        AssertEx.Equal(1, source.FirstReads, "the first read is shared with its own repeat.");
        AssertEx.Equal(1, source.SecondReads, "the second read is its own, not the first read's task.");
    }

    private static IGgufModelStore Store()
    {
        var store = Substitute.For<IGgufModelStore>();
        store.ListInstalledModelsAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyList<LocalModelDescriptor>>([]));
        return store;
    }

    /// <summary>A source with two reads of one result type, as the registry's repairing list and its manifest read are.</summary>
    private sealed class TwoReads
    {
        public int FirstReads { get; private set; }

        public int SecondReads { get; private set; }

        public Task<int> FirstAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            FirstReads++;
            return Task.FromResult(1);
        }

        public Task<int> SecondAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            SecondReads++;
            return Task.FromResult(2);
        }
    }
}
