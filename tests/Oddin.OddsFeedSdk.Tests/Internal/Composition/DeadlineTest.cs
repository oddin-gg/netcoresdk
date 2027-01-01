using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Composition;
using Oddin.OddsFeedSdk.Tests.Internal.Amqp;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Composition;

/// <summary>
/// One deadline, given to the dispatchers in milliseconds and to the recovery actor in nanoseconds:
/// a mix-up of the two units fails these.
/// </summary>
public class DeadlineTest
{
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TheDeadlineGivesTheSameInstantInMillisAndNanos()
    {
        var time = new ManualTimeProvider(Start);
        FeedClock clock = FeedClock.Of(time);
        time.Advance(TimeSpan.FromSeconds(3));
        long nanos = clock.MonoNanos();
        long millis = clock.MonoMillis();

        Deadline deadline = Deadline.After(clock, TimeSpan.FromSeconds(5));

        Assert.Equal(millis + 5_000, deadline.Millis);
        Assert.Equal(nanos + 5_000_000_000, deadline.Nanos);
    }

    [Fact]
    public void ADeadlineWrittenInOneUnitReadsBackInBoth()
    {
        Assert.Equal(7_000_000, Deadline.FromMillis(7).Nanos);
        Assert.Equal(7, Deadline.FromMillis(7).Millis);
        Assert.Equal(7, Deadline.FromNanos(7_000_000).Millis);
        Assert.Equal(7_000_000, Deadline.FromNanos(7_000_000).Nanos);
    }
}
