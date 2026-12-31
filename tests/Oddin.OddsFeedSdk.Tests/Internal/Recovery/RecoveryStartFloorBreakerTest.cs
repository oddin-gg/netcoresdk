using System.Text;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// Tries to break: the start floor of a producer's recovery moves only on the API's range answer (404 with the range
/// body). Every other failure leaves the next request's start as it would be had the failure been a 503.
/// </summary>
public class RecoveryStartFloorBreakerTest
{
    /// <summary>Moves the clock a second at a time, with alives every ten, until the producer's next request is out.</summary>
    private static IOutbox.Call.Snapshot NextAfter(Harness h, IOutbox.Call.Snapshot last)
    {
        var next = last;
        for (int i = 0; i < 1500 && next.RequestId == last.RequestId; i++)
        {
            h.Advance(TimeSpan.FromSeconds(1));
            if (i % 10 == 9)
            {
                h.Alive(Harness.Pre);
                h.Alive(Harness.Live);
            }

            next = h.LastSnapshot(Harness.Pre);
        }

        return next;
    }

    /// <summary>The first recovery of a producer asks from no start: a range answer to it moves no start.</summary>
    [Fact]
    public void ARangeAnswerToARequestThatAsksFromNoStartMovesNothing()
    {
        var h = new Harness(Harness.Settings(), false, 60);
        h.Open(1, MessageInterest.AllMessages);
        h.Start();
        h.Alive(Harness.Pre);
        var first = h.LastSnapshot(Harness.Pre);
        h.Refuse(first, 404, true);
        var second = NextAfter(h, first);
        Assert.NotEqual(first.RequestId, second.RequestId);
        // as the first asked
        Assert.Equal(first.After, second.After);
    }

    [Fact]
    public void TheRangeAnswerIsReadFromTheBodyCaseInsensitivelyAndOnlyFromIt()
    {
        Assert.True(RecoveryRequests.HoldsRangeAnswer(
            Encoding.UTF8.GetBytes("{\"message\":\"Supported is only 3 day range\"}")));
        Assert.True(RecoveryRequests.HoldsRangeAnswer(Encoding.UTF8.GetBytes("SUPPORTED IS ONLY 3 DAY RANGE")));
        Assert.False(RecoveryRequests.HoldsRangeAnswer(Encoding.UTF8.GetBytes("Bad Request")));
        Assert.False(RecoveryRequests.HoldsRangeAnswer(Array.Empty<byte>()));
        Assert.False(RecoveryRequests.HoldsRangeAnswer(new byte[] { 0xff, 0xfe, 0x33 }));
    }
}
