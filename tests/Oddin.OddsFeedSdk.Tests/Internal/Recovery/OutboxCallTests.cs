using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public class OutboxCallTests
{
    [Fact]
    public void SnapshotKeepsItsFields()
    {
        var after = DateTimeOffset.FromUnixTimeMilliseconds(1_000);
        IOutbox.Call call = new IOutbox.Call.Snapshot(1, "pre", 42, after);

        Assert.Equal(1, call.ProducerId);
        Assert.Equal("pre", call.Producer);
        Assert.Equal(42, call.RequestId);
        var snapshot = Assert.IsType<IOutbox.Call.Snapshot>(call);
        Assert.Equal(after, snapshot.After);
        Assert.Equal(new IOutbox.Call.Snapshot(1, "pre", 42, after), call);
        Assert.Null(new IOutbox.Call.Snapshot(1, "pre", 42, null).After);
    }

    [Fact]
    public void EventKeepsItsFields()
    {
        var eventId = new URN("od:match:7");
        IOutbox.Call call = new IOutbox.Call.Event(2, "live", 43, eventId, true);

        Assert.Equal(2, call.ProducerId);
        Assert.Equal("live", call.Producer);
        Assert.Equal(43, call.RequestId);
        var eventCall = Assert.IsType<IOutbox.Call.Event>(call);
        Assert.Equal(eventId, eventCall.EventId);
        Assert.True(eventCall.Stateful);
    }
}
