using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The machine tells the outbox when it stops tracking a request, whichever way that happens, so
/// the call of a request nobody waits for any more can end without being sent again. It never does
/// for a request it still tracks.
/// </summary>
public class RecoveryCancellationTest
{
    private readonly Harness _feed = new();

    private void OpenedAndStarted()
    {
        _feed.Open(1, MessageInterest.AllMessages);
        _feed.Start();
    }

    [Fact]
    public void ARequestStillTrackedIsNotCancelled()
    {
        OpenedAndStarted();
        _feed.Alive(Harness.Pre);
        _feed.Accept(_feed.LastSnapshot(Harness.Pre));
        Assert.False(_feed.RecoverEvent(Harness.Live).Task.IsCompleted);

        Assert.Empty(_feed.Cancelled);
    }

    [Fact]
    public void ARecoveryGivenUpWithTheConnectionIsCancelled()
    {
        OpenedAndStarted();
        _feed.Alive(Harness.Pre);
        long requestId = _feed.LastSnapshot(Harness.Pre).RequestId;

        _feed.Machine.ConnectionDown();

        Assert.Equal(new[] { requestId }, _feed.Cancelled);
    }

    [Fact]
    public void ARecoveryGivenUpWithALostChannelIsCancelled()
    {
        OpenedAndStarted();
        _feed.Alive(Harness.Pre);
        long requestId = _feed.LastSnapshot(Harness.Pre).RequestId;

        _feed.Machine.ChannelLost(1);

        Assert.Equal(new[] { requestId }, _feed.Cancelled);
    }

    [Fact]
    public void ARecoveryTheProducerSaysItRestartedDuringIsCancelled()
    {
        _feed.Open(1, MessageInterest.AllMessages);
        _feed.Open(2, MessageInterest.AllMessages);
        _feed.Start();
        _feed.BothUp(1, 2);
        _feed.Unsubscribed(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);
        _feed.Accept(recovery);
        _feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);
        _feed.Cancelled.Clear();

        // the producer took the request, then restarted: it says unsubscribed again
        _feed.Clock.Advance(TimeSpan.FromSeconds(10));
        _feed.Unsubscribed(Harness.Pre);

        Assert.Equal(new[] { recovery.RequestId }, _feed.Cancelled);
    }

    [Fact]
    public void ARecoveryWhoseSnapshotCompleteCameIsCancelled()
    {
        OpenedAndStarted();
        _feed.Alive(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);

        // the snapshot complete came before the API's answer: its call may still be waiting to retry
        _feed.Machine.SnapshotComplete(1, Harness.Pre, recovery.RequestId);

        Assert.Equal(new[] { recovery.RequestId }, _feed.Cancelled);
    }

    [Fact]
    public void ARecoveryTheApiRefusedIsCancelled()
    {
        OpenedAndStarted();
        _feed.Alive(Harness.Pre);
        var recovery = _feed.LastSnapshot(Harness.Pre);

        _feed.Refuse(recovery);

        Assert.Equal(new[] { recovery.RequestId }, _feed.Cancelled);
    }

    [Fact]
    public void AnEventRecoveryGivenUpWithALostChannelIsCancelled()
    {
        OpenedAndStarted();
        Assert.False(_feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        long requestId = _feed.Calls[^1].RequestId;

        _feed.Machine.ChannelLost(1);

        Assert.Equal(new[] { requestId }, _feed.Cancelled);
    }

    [Fact]
    public void AnEventRecoveryGivenUpWithTheConnectionIsCancelled()
    {
        OpenedAndStarted();
        Assert.False(_feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        long requestId = _feed.Calls[^1].RequestId;

        _feed.Machine.ConnectionDown();

        Assert.Equal(new[] { requestId }, _feed.Cancelled);
    }

    [Fact]
    public void AnEventRecoveryThatTimedOutIsCancelled()
    {
        OpenedAndStarted();
        Assert.False(_feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        var call = _feed.Calls[^1];
        long requestId = call.RequestId;
        _feed.Accept(call);
        Assert.Empty(_feed.Cancelled);

        _feed.Advance(TimeSpan.FromMinutes(6) + TimeSpan.FromSeconds(1));

        Assert.Contains(requestId, _feed.Cancelled);
    }

    [Fact]
    public void AnEventRecoveryThatCompletedIsCancelled()
    {
        OpenedAndStarted();
        Assert.False(_feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        var call = _feed.Calls[^1];

        _feed.Complete(call, 1);

        Assert.Equal(new[] { call.RequestId }, _feed.Cancelled);
    }

    [Fact]
    public void AnEventRecoveryTheApiRefusedIsCancelled()
    {
        OpenedAndStarted();
        Assert.False(_feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        var call = _feed.Calls[^1];

        _feed.Refuse(call);

        Assert.Equal(new[] { call.RequestId }, _feed.Cancelled);
    }

    [Fact]
    public void AnEventRecoveryInFlightWhenTheFeedClosesIsCancelled()
    {
        OpenedAndStarted();
        Assert.False(_feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        long requestId = _feed.Calls[^1].RequestId;

        _feed.Machine.Close();

        Assert.Equal(new[] { requestId }, _feed.Cancelled);
    }

    [Fact]
    public void AProducerRecoveryInFlightWhenTheFeedClosesIsCancelled()
    {
        OpenedAndStarted();
        _feed.Alive(Harness.Pre);
        long requestId = _feed.LastSnapshot(Harness.Pre).RequestId;
        Assert.Empty(_feed.Cancelled);

        _feed.Machine.Close();

        Assert.Equal(new[] { requestId }, _feed.Cancelled);
    }
}
