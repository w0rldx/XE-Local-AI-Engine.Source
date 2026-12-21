namespace XE_Local_AI_Engine.Tests.Providers.LlamaServer;

using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Tests.Testing;

internal static class InstalledRuntimeAssertions
{
    internal static void WithoutReceipts(InstalledRuntimeState expected, InstalledRuntimeState? state, long generation)
    {
        var actual = AssertEx.NotNull(state);
        AssertEx.Empty(actual.Builds);
        AssertEx.Equal(expected with
        {
            Generation = generation,
            Builds = actual.Builds
        }, actual);
    }
}
