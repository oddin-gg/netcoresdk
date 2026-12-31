using System.Globalization;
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
    /// <summary>How a request fails.</summary>
    public sealed record Failure(string Name, int Status, bool Range)
    {
        public override string ToString() => Name;
    }

    private static readonly Failure RangeAnswer = new("404 range", 404, true);
    private static readonly Failure Server = new("503", 503, false);

    public static IEnumerable<object[]> NotRange()
    {
        yield return [new Failure("400", 400, false)];
        yield return [new Failure("400 with the range flag", 400, true)];
        yield return [new Failure("401", 401, false)];
        yield return [new Failure("403", 403, false)];
        yield return [new Failure("404 no range body", 404, false)];
        yield return [new Failure("408", 408, false)];
        yield return [new Failure("429", 429, false)];
        yield return [new Failure("500", 500, false)];
        yield return [new Failure("502", 502, false)];
        yield return [new Failure("504", 504, false)];
        yield return [new Failure("no status", 0, false)];
        yield return [new Failure("timeout", -1, false)];
        yield return [new Failure("200 whose body broke off", 200, false)];
        yield return [new Failure("a 404 range flag on a 5xx", 503, true)];
    }

    private static void Fail(Harness h, IOutbox.Call call, Failure how)
    {
        switch (how.Status)
        {
            case 0:
                h.Machine.Answered(
                    call.ProducerId,
                    call.RequestId,
                    new RequestOutcome.Failed(null, "no answer"),
                    h.FeedClock.MonoMillis());
                break;
            case -1:
                h.Machine.Answered(
                    call.ProducerId,
                    call.RequestId,
                    new RequestOutcome.Failed(null, "timeout"),
                    h.FeedClock.MonoMillis());
                break;
            default:
                h.Refuse(call, how.Status, how.Range);
                break;
        }

        if (how.Status is 401 or 403)
        {
            // after a refused credential no request goes out until a call succeeded
            h.LastSuccessAt = h.FeedClock.MonoMillis() + 1;
        }
    }

    /// <summary>The clamped recovery of a disabled time (see <see cref="RecoveryWindowStartTest"/>), with the gap numbered anew.</summary>
    private static IOutbox.Call.Snapshot Clamped(Harness h, bool renumbered)
    {
        h.Open(1, MessageInterest.AllMessages);
        h.Start();
        h.BothUp(1);
        h.Advance(TimeSpan.FromSeconds(10));
        h.LiveMessage(1, Harness.Pre, TimeSpan.Zero);
        h.Producers.SetProducerState(Harness.Pre, false);
        h.Advance(TimeSpan.FromMinutes(70));
        h.Producers.SetProducerState(Harness.Pre, true);
        h.Alive(Harness.Pre);
        var first = h.LastSnapshot(Harness.Pre);
        if (renumbered)
        {
            h.Advance(TimeSpan.FromSeconds(10));
            h.Alive(Harness.Pre);
            h.Alive(Harness.Live);
            h.Producers.SetProducerState(Harness.Pre, false);
            h.Producers.SetProducerState(Harness.Pre, true);
        }

        return first;
    }

    /// <summary>The start of each request of PRE and the time it was asked, for the sequence of failures.</summary>
    private static List<string> Run(bool renumbered, List<Failure> failures)
    {
        var h = new Harness(Harness.Settings(), false, 60);
        var asked = new List<string>();
        var last = Clamped(h, renumbered);
        asked.Add(Describe(h, last));
        foreach (var how in failures)
        {
            Fail(h, last, how);
            IOutbox.Call.Snapshot next = last;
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

            // a request that never came must not be listed as the next one, on both sides alike
            Assert.NotEqual(last.RequestId, next.RequestId);
            last = next;
            asked.Add(Describe(h, last));
        }

        return asked;
    }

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

    private static string Describe(Harness h, IOutbox.Call.Snapshot call)
    {
        long seconds = (h.Now() - Harness.StartAt.ToUnixTimeMilliseconds()) / 1000;
        string from = call.After == null
            ? "nothing"
            : call.After.Value.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        return string.Create(CultureInfo.InvariantCulture, $"at {seconds}s from {from}");
    }

    /// <summary>400, then a range 404, then a 400 on the one asked for again: the same starts as with 503 for the 400s.</summary>
    [Theory]
    [MemberData(nameof(NotRange))]
    public void AFailureThatIsNoRangeAnswerIsToTheStartWhatA503IsBeforeAndAfterARangeAnswer(Failure how)
    {
        foreach (bool renumbered in new[] { false, true })
        {
            Assert.Equal(
                Run(renumbered, new List<Failure> { Server, RangeAnswer, Server, Server }),
                Run(renumbered, new List<Failure> { how, RangeAnswer, how, how }));
            Assert.Equal(
                Run(renumbered, new List<Failure> { RangeAnswer, Server, Server }),
                Run(renumbered, new List<Failure> { RangeAnswer, how, how }));
            Assert.Equal(
                Run(renumbered, new List<Failure> { Server, Server, Server, Server }),
                Run(renumbered, new List<Failure> { how, how, how, how }));
        }
    }

    /// <summary>Absolute: once the API said a start is outside its range, no later request, whatever fails, asks from it.</summary>
    [Theory]
    [MemberData(nameof(NotRange))]
    public void NoRequestAfterARangeAnswerAsksFromTheRejectedStartWhateverFailsNext(Failure how)
    {
        foreach (bool renumbered in new[] { false, true })
        {
            var h = new Harness(Harness.Settings(), false, 60);
            var first = Clamped(h, renumbered);
            long rejected = first.After!.Value.ToUnixTimeMilliseconds();
            Fail(h, first, how);
            h.Advance(TimeSpan.FromSeconds(5));
            var second = h.LastSnapshot(Harness.Pre);
            Assert.NotEqual(first.RequestId, second.RequestId);
            Fail(h, second, RangeAnswer);
            long rejected2 = second.After!.Value.ToUnixTimeMilliseconds();
            var last = second;
            for (int round = 0; round < 3; round++)
            {
                IOutbox.Call.Snapshot next = last;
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

                // asked for again
                Assert.NotEqual(last.RequestId, next.RequestId);
                long after = next.After!.Value.ToUnixTimeMilliseconds();
                // past the start the API rejected
                Assert.True(after > rejected2);
                Assert.True(after > Math.Min(rejected, rejected2));
                Fail(h, next, how);
                last = next;
            }
        }
    }

    /// <summary>A 400 first: the start of the one asked for again is where the first asked, and a range answer moves it.</summary>
    [Fact]
    public void AFourHundredThenARangeAnswerThenAFourHundred()
    {
        var h = new Harness(Harness.Settings(), false, 60);
        var first = Clamped(h, true);
        long a1 = first.After!.Value.ToUnixTimeMilliseconds();
        h.Refuse(first, 400);
        var second = NextAfter(h, first);
        Assert.NotEqual(first.RequestId, second.RequestId);
        // a 400 keeps the start
        Assert.Equal(a1, second.After!.Value.ToUnixTimeMilliseconds());

        h.Refuse(second, 404, true);
        var third = NextAfter(h, second);
        Assert.NotEqual(second.RequestId, third.RequestId);
        // a range answer moves the start
        Assert.True(third.After!.Value.ToUnixTimeMilliseconds() > a1);

        h.Refuse(third, 400);
        var fourth = NextAfter(h, third);
        Assert.NotEqual(third.RequestId, fourth.RequestId);
        // a 400 does not bring the rejected start back
        Assert.True(fourth.After!.Value.ToUnixTimeMilliseconds() > a1);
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
