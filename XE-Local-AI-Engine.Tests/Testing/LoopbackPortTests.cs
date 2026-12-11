namespace XE_Local_AI_Engine.Tests.Testing;

using System.Globalization;
using System.Net;
using System.Net.Sockets;

/// <summary>
///     Covers the retry contract of <see cref="LoopbackPort.BindWithRetryAsync{T}" />: a candidate the
///     product reports as in use is abandoned for a fresh one, and exhausting the attempts is a failure
///     rather than a silent fallback.
/// </summary>
[Category(TestCategories.Integration)]
public sealed class LoopbackPortTests
{
    [Test]
    public async Task BindWithRetryAsync_WhenTheFirstCandidatesAreInUse_OffersFreshOnesAndReturnsTheWinner()
    {
        // Another process can claim a candidate between Reserve's release and the test's own bind; that setup is restarted.
        const int maxSetups = 3;
        for (var setup = 0; setup < maxSetups; setup++)
        {
            var offered = new List<int>();
            var occupants = new List<TcpListener>();
            var lostBindRace = false;

            string bound;
            try
            {
                bound = await LoopbackPort.BindWithRetryAsync(port =>
                {
                    offered.Add(port);
                    if (offered.Count >= 3)
                    {
                        return Task.FromResult<string?>($"bound:{port}");
                    }

                    // A refused port is really in use, held by the test: unheld, the OS may hand the released number straight back.
                    lostBindRace = !TryOccupy(port, occupants);
                    return Task.FromResult<string?>(lostBindRace ? string.Empty : null);
                });
            }
            finally
            {
                foreach (var occupant in occupants)
                {
                    occupant.Dispose();
                }
            }

            if (lostBindRace)
            {
                continue;
            }

            AssertEx.Equal($"bound:{offered[2]}", bound);
            AssertEx.Equal(expected: 3, offered.Count);
            AssertEx.Equal(expected: 3, offered.Distinct().Count(),
                "Every retry must reserve a fresh candidate rather than re-offering the port that was just refused.");
            return;
        }

        throw new InvalidOperationException(
            $"Precondition failed: another process took a refused candidate before the test could hold it in all {maxSetups} setups.");
    }

    [Test]
    public async Task BindWithRetryAsync_WhenEveryCandidateIsInUse_ThrowsNamingThePortsTried()
    {
        var offered = new List<int>();

        var failure = await AssertEx.ThrowsAsync<InvalidOperationException>(() => LoopbackPort.BindWithRetryAsync<string>(port =>
        {
            offered.Add(port);
            return Task.FromResult<string?>(null);
        }, maxAttempts: 3));

        AssertEx.Equal(expected: 3, offered.Count);
        foreach (var port in offered)
        {
            AssertEx.Contains(failure.Message, port.ToString(CultureInfo.InvariantCulture));
        }
    }

    // False only when another process already holds the port; any other socket error is a real failure and propagates.
    private static bool TryOccupy(int port, List<TcpListener> occupants)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            listener.Start();
        }
        catch (SocketException error) when (error.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            listener.Dispose();
            return false;
        }
        catch
        {
            listener.Dispose();
            throw;
        }

        occupants.Add(listener);
        return true;
    }
}
