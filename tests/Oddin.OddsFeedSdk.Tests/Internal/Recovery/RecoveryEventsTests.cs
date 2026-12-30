using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public class RecoveryEventsTests
{
    [Fact]
    public void NoneReportsNothing()
    {
        var none = IRecoveryEvents.None;
        var change = new ProducerStatusChange(1, true, false, StatusCause.Starting, 0);

        none.ProducerStatus(change);
        none.ProducerCause(change);
        none.EventRecoveryCompleted(1, new URN("od:match:1"), 1);
        none.SafetyNetReset(1, 1, 0);
        none.SafetyNetRequestFailed(1, 1, "reason");
        none.Lagging(1, true);

        Assert.Equal(0, none.UndeliveredCompletions());
    }
}
