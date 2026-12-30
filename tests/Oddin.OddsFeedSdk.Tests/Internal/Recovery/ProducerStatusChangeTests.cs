using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Managers.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public class ProducerStatusChangeTests
{
    [Fact]
    public void KeepsEveryFieldAndReasonsThroughTheCause()
    {
        var change = new ProducerStatusChange(7, true, false, StatusCause.AliveIntervalViolation, 1234);

        Assert.Equal(7, change.ProducerId);
        Assert.True(change.Down);
        Assert.False(change.Delayed);
        Assert.Equal(StatusCause.AliveIntervalViolation, change.Cause);
        Assert.Equal(1234, change.Timestamp);
        Assert.Equal(ProducerStatusReason.DownAliveIntervalViolation, change.Reason());
        Assert.Equal(change.Cause.Reason(), change.Reason());
    }
}
