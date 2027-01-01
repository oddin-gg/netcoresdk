using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Managers.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Managers.Recovery;

public class ProducerStatusCauseTest
{
    private static readonly string[] CauseNames =
    [
        "Starting",
        "FirstRecoveryCompleted",
        "RecoveryCompleted",
        "ProcessingQueueDelayStabilized",
        "Unsubscribed",
        "AliveIntervalViolation",
        "ProcessingQueueDelayViolation",
        "ConnectionLost",
        "ChannelLost",
        "SessionOpened",
        "SafetyNetReset",
        "RecoveryFailed",
        "RecoveryDiscarded",
        "EnabledAgain",
    ];

    [Fact]
    public void EveryCauseMapsToAPublicCauseOfItsOwnAndEveryPublicCauseIsOne()
    {
        var mapped = new HashSet<ProducerStatusCause>();
        foreach (StatusCause cause in Enum.GetValues<StatusCause>())
        {
            Assert.True(mapped.Add(cause.ToPublic()), cause + " maps to a public cause no other cause does");
        }

        Assert.True(mapped.SetEquals(Enum.GetValues<ProducerStatusCause>()));
    }

    [Fact]
    public void ThePublicCausesHaveTheValuesInOrder()
    {
        Assert.Equal(
            CauseNames,
            Enum.GetValues<ProducerStatusCause>().Select(cause => cause.ToString()));
        for (int i = 0; i < 14; i++)
        {
            Assert.Equal(i, (int)(ProducerStatusCause)i);
        }

        Assert.Equal(
            Enumerable.Range(0, Enum.GetValues<ProducerStatusCause>().Length),
            Enum.GetValues<ProducerStatusCause>().Select(cause => (int)cause));
    }

    [Fact]
    public void EachInternalCauseMapsToThePublicCauseOfItsNameOrReason()
    {
        Assert.Equal(ProducerStatusCause.ProcessingQueueDelayStabilized, StatusCause.DelayStabilized.ToPublic());
        Assert.Equal(ProducerStatusCause.ProcessingQueueDelayViolation, StatusCause.ProcessingDelay.ToPublic());
        foreach (StatusCause cause in Enum.GetValues<StatusCause>())
        {
            if (cause is StatusCause.DelayStabilized or StatusCause.ProcessingDelay)
            {
                continue;
            }

            Assert.Equal(cause.ToString(), cause.ToPublic().ToString());
        }
    }

    [Fact]
    public void AnUnknownCauseThrows()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ((StatusCause)14).ToPublic());
        Assert.Throws<ArgumentOutOfRangeException>(() => ((StatusCause)(-1)).ToPublic());
    }
}
