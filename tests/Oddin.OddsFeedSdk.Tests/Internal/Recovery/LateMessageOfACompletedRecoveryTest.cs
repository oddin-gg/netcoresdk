using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// A message of a completed recovery handled more than the maximum inactivity after the completion, and what the
/// next recovery after a lost channel asks from. The session that handles the message takes no snapshot complete,
/// so the completion did not tell it that every message of the recovery was published.
/// </summary>
public class LateMessageOfACompletedRecoveryTest
{
    private sealed record Setup(
        ActorHarness Harness,
        ISessionFacts One,
        ISessionFacts Two,
        long Start,
        long LateAt,
        long RequestId);

    /// <summary>
    /// Two sessions, both producers up, then a recovery of producer 1 from <c>Start</c> completed by session 1's
    /// snapshot complete; 25 s later session 2 is past what the completion owed it.
    /// </summary>
    private static async Task<Setup> SetUpAsync()
    {
        var clock = new HarnessClock(false);
        var harness = new ActorHarness(
            Harness.Settings() with { Tick = TimeSpan.FromMilliseconds(10) },
            clock: clock,
            sampleCapacity: 1);
        ISessionFacts one = harness.Open(1, MessageInterest.AllMessages);
        ISessionFacts two = harness.Open(2, MessageInterest.AllMessages, takesSnapshotComplete: false);
        harness.StartUp();
        await harness.BothUpAsync(one);

        // 25 s on, past the 20 s the first recoveries' messages are owed: both sessions take on-time messages
        long at = await AdvanceWithTrafficAsync(harness, clock, one, two, TimeSpan.FromSeconds(25));

        // an unsubscribed alive asks a recovery from the last subscribed alive, which session 1 completes
        harness.Actor.Alive(Harness.Pre, at, Stamp.Of(at), false);
        RecordedRequest recovery = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the recovery");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(at), recovery.After);
        one.SnapshotComplete(Harness.Pre, recovery.RequestId);
        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        await harness.Actor.Barrier().OrHang("the recovery completed");

        // 25 s after the completion, past what the completion owed the session that saw no snapshot complete
        long late = await AdvanceWithTrafficAsync(harness, clock, one, two, TimeSpan.FromSeconds(25));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(late), ResumePoint(harness));
        return new Setup(harness, one, two, at, late, recovery.RequestId);
    }

    /// <summary>Moves the clock in steps of at most ten seconds, both sessions taking an on-time message each.</summary>
    private static async Task<long> AdvanceWithTrafficAsync(
        ActorHarness harness, HarnessClock clock, ISessionFacts one, ISessionFacts two, TimeSpan span)
    {
        long remaining = (long)span.TotalMilliseconds;
        while (remaining > 0)
        {
            long step = Math.Min(remaining, 10_000);
            clock.Advance(TimeSpan.FromMilliseconds(step));
            remaining -= step;
            long now = harness.Now();
            harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
            harness.Actor.Alive(Harness.Live, now, Stamp.Of(now), true);
            one.Processed(Harness.Pre, now, Stamp.Of(now), 0);
            await harness.Actor.Barrier().OrHang("the message handled");
            two.Processed(Harness.Pre, now, Stamp.Of(now), 0);
            await harness.Actor.Barrier().OrHang("the message handled");
        }

        return harness.Now();
    }

    /// <summary>The message carries the recovery's request id and was generated before the completion's point.</summary>
    private static void PostLateMessage(Setup setup)
    {
        long generated = setup.Start - 1_000;
        setup.Two.Processed(Harness.Pre, generated, generated, Stamp.Of(setup.LateAt), setup.RequestId);
    }

    private static DateTimeOffset? ResumePoint(ActorHarness harness)
        => harness.Producers.GetProducer(Harness.Pre)!.GetTimestampForRecovery();

    [Fact]
    public async Task TheLateMessageHandledBeforeTheLossStartsTheNextRecoveryAtTheCompletedRecoverysStart()
    {
        Setup setup = await SetUpAsync();
        await using ActorHarness harness = setup.Harness;
        PostLateMessage(setup);
        await setup.Harness.Actor.Barrier().OrHang("the late message handled");
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(setup.Start), ResumePoint(setup.Harness));

        setup.Two.ChannelLost();
        await setup.Harness.Actor.Barrier().OrHang("the loss handled");
        setup.Two.ChannelReopened();
        RecordedRequest next = await setup.Harness.Requests.NextForAsync(Harness.Pre).OrHang("the next recovery");
        // The next recovery asks from the completed recovery's start: it asks again for what that recovery sent
        // since its start, and does not ask for again only what lies before its start.
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(setup.Start), next.After);
    }

    [Fact]
    public async Task ALateMessageWaitingInTheQueueWhenTheLossComesLeavesTheNextRecoveryAtTheLossGapsStart()
    {
        Setup setup = await SetUpAsync();
        await using ActorHarness harness = setup.Harness;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        bool lost = false;
        Action hook = harness.Actor.BeforeSamplePoll;
        harness.Actor.BeforeSamplePoll = () =>
        {
            hook();
            if (!lost)
            {
                lost = true;
                entered.TrySetResult();
                release.Wait(cancellation);
                // the late message waits in the queue, and the actor is past its look at the essential facts: it takes
                // the message, sees the loss and handles that first
                setup.Two.ChannelLost();
            }
        };
        harness.Actor.Wake();
        await entered.Task.OrHang("the actor held before it takes a sample");
        try
        {
            PostLateMessage(setup);
        }
        finally
        {
            release.Set();
        }

        await harness.Actor.Barrier().OrHang("the loss and the late message handled");
        harness.Actor.BeforeSamplePoll = hook;

        // the message moved the resume point back to the completed recovery's start
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(setup.Start), ResumePoint(setup.Harness));
        setup.Two.ChannelReopened();
        RecordedRequest next = await setup.Harness.Requests.NextForAsync(Harness.Pre).OrHang("the next recovery");
        // The loss was handled first, so its gap starts at the checkpoint then: the next recovery reads that gap and
        // does not ask for again what the completed recovery sent before the checkpoint, though the message moved
        // the resume point back to the completed recovery's start.
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(setup.LateAt), next.After);
    }

    [Fact]
    public async Task ALateMessageDroppedByAFullSampleQueueLeavesTheNextRecoveryAtTheLossGapsStart()
    {
        Setup setup = await SetUpAsync();
        await using ActorHarness harness = setup.Harness;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        int armed = 0;
        Action hook = setup.Harness.Actor.BeforeSamplePoll;
        setup.Harness.Actor.BeforeSamplePoll = () =>
        {
            hook();
            if (Volatile.Read(ref armed) == 1)
            {
                entered.TrySetResult();
                release.Wait(cancellation);
            }
        };
        long dropped = setup.Harness.Actor.Counters().FactsDropped();
        Volatile.Write(ref armed, 1);
        setup.Harness.Actor.Wake();
        await entered.Task.OrHang("the actor held before the sample");
        try
        {
            // a sample fills the queue of one while the actor is held before its take
            setup.One.Processed(Harness.Pre, setup.LateAt, Stamp.Of(setup.LateAt), 0);
            PostLateMessage(setup);
            Assert.Equal(dropped + 1, setup.Harness.Actor.Counters().FactsDropped());
        }
        finally
        {
            Volatile.Write(ref armed, 0);
            release.Set();
        }

        await setup.Harness.Actor.Barrier().OrHang("the filler handled");
        setup.Harness.Actor.BeforeSamplePoll = hook;

        // the dropped message moved nothing: the resume point is still the checkpoint
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(setup.LateAt), ResumePoint(setup.Harness));
        setup.Two.ChannelLost();
        await setup.Harness.Actor.Barrier().OrHang("the loss handled");
        setup.Two.ChannelReopened();
        RecordedRequest next = await setup.Harness.Requests.NextForAsync(Harness.Pre).OrHang("the next recovery");
        // The message never reached the machine, so the next recovery reads the loss's gap at the checkpoint and does
        // not ask for again what the completed recovery sent before the checkpoint.
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(setup.LateAt), next.After);
    }
}
