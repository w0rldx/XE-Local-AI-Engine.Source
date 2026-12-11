namespace XE_Local_AI_Engine.Tests.Hosting;

using XE_Local_AI_Engine.Client;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The host's <c>Microsoft.AspNetCore</c> activity listener is process-global, so composing a host registers it once per
///     process, not once per host: a test process composes hundreds, and every listener runs on every request activity.
/// </summary>
/// <remarks>Request trace correlation through that listener: <see cref="ApiFoundation.BackendTraceCorrelationTests" />.</remarks>
[Category(TestCategories.Integration)]
public sealed class ProgramActivityListenerTests
{
    [Test]
    public async Task ComposingASecondHost_RegistersNoSecondListener()
    {
        await using var first = new TestServerWebAppFactory();
        _ = first.Services;
        await using var second = new TestServerWebAppFactory();
        _ = second.Services;

        AssertEx.Equal(1, Program.AspNetCoreActivityListenerRegistrations,
            "Every composed host in this process must share one Microsoft.AspNetCore listener.");
    }
}
