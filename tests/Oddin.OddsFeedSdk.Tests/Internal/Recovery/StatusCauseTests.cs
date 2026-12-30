using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Managers.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public class StatusCauseTests
{
    [Theory]
    [InlineData(0, true, ProducerStatusReason.DownOther, "not recovered since the feed opened")]
    [InlineData(1, false, ProducerStatusReason.UpFirstRecoveryCompleted, "first recovery completed")]
    [InlineData(2, false, ProducerStatusReason.UpReturnedFromInactivity, "recovery completed")]
    [InlineData(3, false, ProducerStatusReason.UpReturnedFromInactivity, "processing caught up")]
    [InlineData(4, true, ProducerStatusReason.DownOther, "an alive said the producer is unsubscribed")]
    [InlineData(5, true, ProducerStatusReason.DownAliveIntervalViolation, "no alive for too long")]
    [InlineData(6, true, ProducerStatusReason.DownProcessingQueueDelayViolation, "messages processed too late")]
    [InlineData(7, true, ProducerStatusReason.DownOther, "the broker connection was lost")]
    [InlineData(8, true, ProducerStatusReason.DownOther, "a session's channel was lost")]
    [InlineData(9, true, ProducerStatusReason.DownOther, "a session opened")]
    [InlineData(10, true, ProducerStatusReason.DownProcessingQueueDelayViolation, "a session too far behind was reset")]
    [InlineData(11, true, ProducerStatusReason.DownOther, "recovery failed too often in a row")]
    [InlineData(12, true, ProducerStatusReason.DownOther, "a recovery was dropped while the producer was disabled")]
    [InlineData(13, true, ProducerStatusReason.DownOther, "the producer was disabled and enabled again")]
    public void EachCauseHasItsDownReasonAndDescription(
        int index, bool down, ProducerStatusReason reason, string description)
    {
        var cause = (StatusCause)index;
        Assert.Equal(down, cause.Down());
        Assert.Equal(reason, cause.Reason());
        Assert.Equal(description, cause.Description());
    }

    [Fact]
    public void EveryCauseIsCovered()
    {
        Assert.Equal(14, Enum.GetValues<StatusCause>().Length);
    }
}
