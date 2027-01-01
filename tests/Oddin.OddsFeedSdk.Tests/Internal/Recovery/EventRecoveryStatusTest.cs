using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// An event recovery's status by its request id, as the Go SDK keeps it: pending from the request,
/// then completed, failed or timed out, and forgotten five minutes after that; at most so many ended
/// ones are kept.
/// </summary>
public class EventRecoveryStatusTest
{
    private readonly Harness feed = new();

    // ---- the transitions

    [Fact]
    public void AnEventRecoveryIsPendingFromItsRequestAndCompletedOnceEverySessionSawItsSnapshotComplete()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.LiveMessagesOnly);
        feed.Start();
        long askedAt = feed.Now();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call call = feed.Calls[^1];
        EventRecoveryStatus pending = Status(call);
        Assert.Equal(call.RequestId, pending.RequestId);
        Assert.Equal(Harness.Live, pending.ProducerId);
        Assert.Equal(Harness.Match, pending.EventId);
        Assert.Equal(EventRecoveryStatus.State.Pending, pending.StateValue);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(askedAt), pending.StartedAt);
        Assert.Null(pending.EndedAt);
        Assert.Null(pending.Reason);

        feed.Clock.Advance(TimeSpan.FromSeconds(3));
        feed.Accept(call);
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        feed.Machine.SnapshotComplete(2, Harness.Live, call.RequestId);
        EventRecoveryStatus completed = Status(call);
        Assert.Equal(EventRecoveryStatus.State.Completed, completed.StateValue);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(askedAt), completed.StartedAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Now()), completed.EndedAt);
        Assert.Null(completed.Reason);
    }

    /// <summary>Nothing says its snapshot reached the client: it fails, as the API takes it, with its own reason.</summary>
    [Fact]
    public void OneNoSessionTakesSnapshotCompletesForFailsWhenTheApiAcceptsIt()
    {
        feed.Open(new SessionInfo(1, MessageInterest.LowPriorityMessages, false));
        feed.Start();
        var reply = feed.RecoverEvent(Harness.Pre);
        Assert.False(reply.Task.IsCompleted);
        IOutbox.Call call = feed.Calls[^1];
        // the caller reads the status as soon as the future says the API took it
        EventRecoveryStatus.State? read = null;
        _ = reply.Task.ContinueWith(
            _ => read = Status(call).StateValue,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            InlineScheduler.Instance);
        feed.Accept(call);
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
        Assert.Equal(EventRecoveryStatus.State.Failed, read);
        Assert.Equal(EventRecoveryStatus.State.Failed, Status(call).StateValue);
        Assert.Equal(EventRecoveryStatuses.NotAwaited, Status(call).Reason);
        Assert.Empty(feed.Events);
    }

    [Fact]
    public void ACallerToldWithTheLastSnapshotCompleteReadsItCompleted()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        var reply = feed.RecoverEvent(Harness.Live);
        IOutbox.Call call = feed.Calls[^1];
        EventRecoveryStatus.State? read = null;
        _ = reply.Task.ContinueWith(
            _ => read = Status(call).StateValue,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            InlineScheduler.Instance);
        // the snapshot complete before the API's answer: it says the API took it, and completes it
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        Assert.Equal(call.RequestId, Assert.IsType<EventRecoveryReply.Accepted>(Harness.Done(reply)).RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, read);
    }

    [Fact]
    public void AProducerDownForAProcessingDelayLeavesOneInFlightPendingUntilItsSnapshotCompletes()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.BothUp(1);
        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
        IOutbox.Call call = feed.Calls[^1];
        feed.Accept(call);
        // the session processes the producer late: down, with no recovery and nothing lost
        feed.LiveMessage(1, Harness.Pre, TimeSpan.FromSeconds(25));
        feed.Advance(TimeSpan.FromMilliseconds(10));
        Assert.Equal(StatusCause.ProcessingDelay, feed.LastStatus(Harness.Pre)!.Cause);
        Assert.True(feed.Producers.IsProducerDown(Harness.Pre));
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);

        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        feed.Machine.SnapshotComplete(1, Harness.Pre, call.RequestId);
        EventRecoveryStatus completed = Status(call);
        Assert.Equal(EventRecoveryStatus.State.Completed, completed.StateValue);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Now()), completed.EndedAt);
        Assert.Null(completed.Reason);
    }

    [Fact]
    public void OneTheApiRefusedHasFailed()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
        IOutbox.Call call = feed.Calls[^1];
        feed.Refuse(call);
        EventRecoveryStatus failed = Status(call);
        Assert.Equal(EventRecoveryStatus.State.Failed, failed.StateValue);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Now()), failed.EndedAt);
        Assert.Equal("the API did not accept it: 503", failed.Reason);
    }

    [Fact]
    public void OneWhoseSnapshotWentWithTheConnectionHasFailedAnsweredOrNot()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call answered = feed.Calls[^1];
        feed.Accept(answered);
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call waiting = feed.Calls[^1];
        feed.Machine.ConnectionDown();
        foreach (IOutbox.Call call in new[] { answered, waiting })
        {
            Assert.Equal(EventRecoveryStatus.State.Failed, Status(call).StateValue);
            Assert.Equal("its snapshot went with a lost queue", Status(call).Reason);
        }
    }

    [Fact]
    public void ALostChannelFailsOnlyTheOnesItsSessionHadYetToSee()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call seen = feed.Calls[^1];
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call unseen = feed.Calls[^1];
        feed.Accept(seen);
        feed.Accept(unseen);
        feed.Machine.SnapshotComplete(2, Harness.Live, seen.RequestId);
        feed.Machine.ChannelLost(2);
        Assert.Equal(EventRecoveryStatus.State.Failed, Status(unseen).StateValue);
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(seen).StateValue);
        feed.Machine.SnapshotComplete(1, Harness.Live, seen.RequestId);
        Assert.Equal(EventRecoveryStatus.State.Completed, Status(seen).StateValue);
    }

    [Fact]
    public void ALateFailureAfterASnapshotCompleteChangesNothing()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Open(2, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call call = feed.Calls[^1];
        // the first snapshot complete says the API took it, whatever it answers later
        feed.Machine.SnapshotComplete(1, Harness.Live, call.RequestId);
        feed.Refuse(call);
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        feed.Machine.SnapshotComplete(2, Harness.Live, call.RequestId);
        feed.Refuse(call);
        Assert.Equal(EventRecoveryStatus.State.Completed, Status(call).StateValue);
    }

    [Fact]
    public void OneAcceptedWithNothingOfItHeardForTheSnapshotCompleteTimeoutHasTimedOut()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call call = feed.Calls[^1];
        feed.Accept(call);
        feed.Advance(feed.ConfiguredSettings.SnapshotCompleteTimeout);
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        feed.Advance(TimeSpan.FromSeconds(1));
        EventRecoveryStatus timedOut = Status(call);
        Assert.Equal(EventRecoveryStatus.State.TimedOut, timedOut.StateValue);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Now()), timedOut.EndedAt);
        Assert.Equal("no snapshot complete, nor anything of it heard, within PT5M", timedOut.Reason);
    }

    [Fact]
    public void OneTheApiNeverAnsweredHasTimedOutAtTheMaximumRecoveryTime()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call call = feed.Calls[^1];
        feed.Advance(TimeSpan.FromHours(6));
        Assert.Equal(EventRecoveryStatus.State.Pending, Status(call).StateValue);
        feed.Advance(TimeSpan.FromSeconds(1));
        EventRecoveryStatus timedOut = Status(call);
        Assert.Equal(EventRecoveryStatus.State.TimedOut, timedOut.StateValue);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(feed.Now()), timedOut.EndedAt);
        Assert.Equal("no snapshot complete within PT6H", timedOut.Reason);
    }

    [Fact]
    public void AnIdNeverAskedForHasNoStatusNorDoesARecoveryRefusedBeforeItsRequest()
    {
        Assert.Null(feed.RecoveryStatuses.Get(12_345));
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        feed.Machine.ConnectionDown();
        Assert.True(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        Assert.Equal(0, feed.RecoveryStatuses.Size());
        // a producer recovery has a request id, and no status
        feed.Machine.ConnectionUp();
        feed.Alive(Harness.Pre);
        Assert.Null(feed.RecoveryStatuses.Get(feed.LastSnapshot(Harness.Pre).RequestId));
    }

    // ---- what is kept, and for how long

    [Fact]
    public void AnEndedStatusIsKeptFiveMinutesThenForgotten()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Pre).Task.IsCompleted);
        IOutbox.Call call = feed.Calls[^1];
        feed.Complete(call, 1);
        feed.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(EventRecoveryStatus.State.Completed, Status(call).StateValue);

        feed.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Null(feed.RecoveryStatuses.Get(call.RequestId));
        Assert.Equal(1, feed.RecoveryStatuses.Size());
        feed.Machine.Tick();
        Assert.Equal(0, feed.RecoveryStatuses.Size());
    }

    // ---- retention on the monotonic clock

    [Theory]
    [InlineData(30L)]
    [InlineData(-30L)]
    public void AStepOfTheWallClockNeitherForgetsAnEndedStatusEarlyNorKeepsItLonger(long minutes)
    {
        var split = new Harness(Harness.Settings(), true);
        split.Open(1, MessageInterest.AllMessages);
        split.Start();
        Assert.False(split.RecoverEvent(Harness.Pre).Task.IsCompleted);
        IOutbox.Call call = split.Calls[^1];
        split.Complete(call, 1);
        long id = call.RequestId;
        DateTimeOffset endedAt = split.RecoveryStatuses.Get(id)!.EndedAt!.Value;

        split.StepWall(TimeSpan.FromMinutes(minutes));
        split.AdvanceMono(TimeSpan.FromMinutes(5));
        Assert.NotNull(split.RecoveryStatuses.Get(id));
        Assert.Equal(1, split.RecoveryStatuses.Size());

        split.AdvanceMono(TimeSpan.FromMilliseconds(1));
        Assert.Null(split.RecoveryStatuses.Get(id));
        Assert.Equal(0, split.RecoveryStatuses.Size());
        Assert.Equal(Harness.StartAt, endedAt);
    }

    [Fact]
    public void TheInstantsAStatusPublishesAreWallTimeAndAStepOfTheWallClockDoesNotChangeThem()
    {
        var split = new Harness(Harness.Settings(), true);
        split.Open(1, MessageInterest.AllMessages);
        split.Start();
        Assert.False(split.RecoverEvent(Harness.Pre).Task.IsCompleted);
        IOutbox.Call call = split.Calls[^1];
        split.StepWall(TimeSpan.FromMinutes(10));
        split.AdvanceMono(TimeSpan.FromSeconds(3));
        long stepped = split.Now();
        split.Complete(call, 1);

        EventRecoveryStatus completed = split.RecoveryStatuses.Get(call.RequestId)!;
        Assert.Equal(Harness.StartAt, completed.StartedAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(stepped), completed.EndedAt);

        split.StepWall(TimeSpan.FromMinutes(-30));
        EventRecoveryStatus later = split.RecoveryStatuses.Get(call.RequestId)!;
        Assert.Equal(completed, later);
    }

    [Fact]
    public void PastTheBoundTheStatusThatEndedFirstIsForgottenAndCounted()
    {
        var counters = new RecoveryCounters();
        var statuses = new EventRecoveryStatuses(feed.FeedClock, counters, 3);
        for (long id = 1; id <= 5; id++)
        {
            statuses.Pending(id, Harness.Pre, Harness.Match, feed.Clock.GetUtcNow());
        }

        Assert.Equal(5, statuses.Size());
        for (long id = 1; id <= 4; id++)
        {
            statuses.Ended(
                id, EventRecoveryStatus.State.Completed, feed.Clock.GetUtcNow(), null, feed.FeedClock.MonoMillis());
        }

        Assert.Null(statuses.Get(1));
        Assert.Equal(EventRecoveryStatus.State.Completed, statuses.Get(2)!.StateValue);
        Assert.Equal(EventRecoveryStatus.State.Pending, statuses.Get(5)!.StateValue);
        Assert.Equal(4, statuses.Size());
        Assert.Equal(1, counters.EventStatusesDropped());
    }

    [Fact]
    public void TheActorsBoundIsTenThousandEndedStatuses()
    {
        var counters = new RecoveryCounters();
        var statuses = new EventRecoveryStatuses(feed.FeedClock, counters);
        for (long id = 1; id <= EventRecoveryStatuses.EndedKept + 1; id++)
        {
            statuses.Pending(id, Harness.Pre, Harness.Match, feed.Clock.GetUtcNow());
            statuses.Ended(
                id, EventRecoveryStatus.State.Failed, feed.Clock.GetUtcNow(), "refused", feed.FeedClock.MonoMillis());
        }

        Assert.Equal(10_000, EventRecoveryStatuses.EndedKept);
        Assert.Null(statuses.Get(1));
        Assert.NotNull(statuses.Get(2));
        Assert.Equal(1, counters.EventStatusesDropped());
    }

    [Fact]
    public void AnEndedStatusEndsOnceAndAnIdAskedForAgainIsNotForgottenWithTheOldOne()
    {
        var statuses = new EventRecoveryStatuses(feed.FeedClock, new RecoveryCounters());
        var other = new URN("od:match:2");
        statuses.Pending(1, Harness.Pre, Harness.Match, feed.Clock.GetUtcNow());
        statuses.Ended(
            1, EventRecoveryStatus.State.Completed, feed.Clock.GetUtcNow(), null, feed.FeedClock.MonoMillis());
        statuses.Ended(
            1, EventRecoveryStatus.State.Failed, feed.Clock.GetUtcNow(), "late", feed.FeedClock.MonoMillis());
        Assert.Equal(EventRecoveryStatus.State.Completed, statuses.Get(1)!.StateValue);
        statuses.Ended(
            2, EventRecoveryStatus.State.Failed, feed.Clock.GetUtcNow(), "never asked for", feed.FeedClock.MonoMillis());
        Assert.Null(statuses.Get(2));

        // the id asked for again, within the five minutes of the first
        feed.Clock.Advance(TimeSpan.FromMinutes(1));
        statuses.Pending(1, Harness.Live, other, feed.Clock.GetUtcNow());
        feed.Clock.Advance(TimeSpan.FromMinutes(5));
        statuses.Expire(feed.FeedClock.MonoMillis());
        EventRecoveryStatus again = statuses.Get(1)!;
        Assert.Equal(other, again.EventId);
        Assert.Equal(EventRecoveryStatus.State.Pending, again.StateValue);
    }

    [Fact]
    public void TheStatusForgottenEarlyIsWarnedOfAtTheFirstAndNotAtTheSecond()
    {
        var log = new CapturingLogger();
        var counters = new RecoveryCounters();
        var statuses = new EventRecoveryStatuses(
            feed.FeedClock, counters, 1, new Dictionary<long, EventRecoveryStatuses.Kept>(), new RecoveryLog(log));
        DateTimeOffset at = feed.Clock.GetUtcNow();
        statuses.Pending(1, Harness.Pre, Harness.Match, at);
        statuses.Pending(2, Harness.Pre, Harness.Match, at);
        statuses.Ended(1, EventRecoveryStatus.State.Completed, at, null, feed.FeedClock.MonoMillis());
        Assert.Empty(log.Lines);

        statuses.Ended(2, EventRecoveryStatus.State.Completed, at, null, feed.FeedClock.MonoMillis());

        Assert.Equal(
            new List<string>
            {
                "WARN More than 1 event recoveries ended within PT5M: the oldest status is forgotten early, 1 so far"
            },
            log.Lines);
        Assert.Equal(1, counters.EventStatusesDropped());

        statuses.Pending(3, Harness.Pre, Harness.Match, at);
        statuses.Ended(3, EventRecoveryStatus.State.Completed, at, null, feed.FeedClock.MonoMillis());

        Assert.Equal(2, counters.EventStatusesDropped());
        Assert.Single(log.Lines);
    }

    [Fact]
    public void TheOnesInFlightHaveFailedOnceTheFeedCloses()
    {
        feed.Open(1, MessageInterest.AllMessages);
        feed.Start();
        Assert.False(feed.RecoverEvent(Harness.Live).Task.IsCompleted);
        IOutbox.Call call = feed.Calls[^1];
        feed.Accept(call);
        feed.Machine.Close();
        Assert.Equal(EventRecoveryStatus.State.Failed, Status(call).StateValue);
        Assert.Equal("the feed closed", Status(call).Reason);
    }

    [Theory]
    [InlineData(30L)]
    [InlineData(-30L)]
    public void AStatusTheCloseAbandonedIsKeptFiveMonotonicMinutesFromTheAbandonAndPublishesItsWallTime(long minutes)
    {
        var split = new Harness(Harness.Settings(), true);
        split.Open(1, MessageInterest.AllMessages);
        split.Start();
        Assert.False(split.RecoverEvent(Harness.Pre).Task.IsCompleted);
        long id = split.Calls[^1].RequestId;
        split.StepWall(TimeSpan.FromMinutes(1));
        long abandonedWall = split.Now();
        split.RecoveryStatuses.Abandon();

        split.StepWall(TimeSpan.FromMinutes(minutes));
        split.AdvanceMono(TimeSpan.FromMinutes(5));
        EventRecoveryStatus failed = split.RecoveryStatuses.Get(id)!;
        Assert.Equal(EventRecoveryStatus.State.Failed, failed.StateValue);
        Assert.Equal(EventRecoveryStatuses.FeedClosed, failed.Reason);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(abandonedWall), failed.EndedAt);

        split.AdvanceMono(TimeSpan.FromMilliseconds(1));
        Assert.Null(split.RecoveryStatuses.Get(id));
    }

    [Theory]
    [InlineData(30L)]
    [InlineData(-30L)]
    public void ARecoveryTheActorEndsAfterTheCloseAbandonedItReadsFailedFromTheAbandonAndIsKeptFromIt(long minutes)
    {
        var split = new Harness(Harness.Settings(), true);
        split.Open(1, MessageInterest.AllMessages);
        split.Start();
        Assert.False(split.RecoverEvent(Harness.Pre).Task.IsCompleted);
        IOutbox.Call call = split.Calls[^1];
        long id = call.RequestId;
        split.StepWall(TimeSpan.FromMinutes(1));
        long abandonedWall = split.Now();
        split.RecoveryStatuses.Abandon();

        // the actor reaches its end later, by the clocks of both sides: it completes
        split.AdvanceMono(TimeSpan.FromMinutes(2));
        split.StepWall(TimeSpan.FromMinutes(minutes));
        split.Complete(call, 1);
        Assert.NotEqual(abandonedWall, split.Now());
        EventRecoveryStatus failed = split.RecoveryStatuses.Get(id)!;
        Assert.Equal(EventRecoveryStatus.State.Failed, failed.StateValue);
        Assert.Equal(EventRecoveryStatuses.FeedClosed, failed.Reason);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(abandonedWall), failed.EndedAt);
        Assert.Equal(Harness.StartAt, failed.StartedAt);

        split.AdvanceMono(TimeSpan.FromMinutes(3));
        Assert.NotNull(split.RecoveryStatuses.Get(id));
        split.AdvanceMono(TimeSpan.FromMilliseconds(1));
        Assert.Null(split.RecoveryStatuses.Get(id));
        Assert.Equal(0, split.RecoveryStatuses.Size());
    }

    [Fact]
    public void AReadThatSawThePendingStatusDoesNotShowItFailedForACloseThatGaveUpAfterItCompleted()
    {
        var statuses = new ReadHook();
        var recoveries = new EventRecoveryStatuses(feed.FeedClock, new RecoveryCounters(), 10, statuses);
        recoveries.Pending(1, Harness.Pre, Harness.Match, feed.Clock.GetUtcNow());

        // between the read's look at the map and its look at the close: the actor completes the
        // recovery, then the close gives up waiting for the actor
        statuses.AfterNextGet = () =>
        {
            recoveries.Ended(
                1,
                EventRecoveryStatus.State.Completed,
                feed.Clock.GetUtcNow(),
                null,
                feed.FeedClock.MonoMillis());
            recoveries.Abandon();
        };
        EventRecoveryStatus first = recoveries.Get(1)!;
        Assert.Null(statuses.AfterNextGet);
        EventRecoveryStatus next = recoveries.Get(1)!;

        Assert.Equal(EventRecoveryStatus.State.Completed, next.StateValue);
        Assert.Equal(EventRecoveryStatus.State.Pending, first.StateValue);
    }

    /// <summary>The statuses' map, running a test's step once, right after the next read of it.</summary>
    private sealed class ReadHook : IDictionary<long, EventRecoveryStatuses.Kept>
    {
        private readonly Dictionary<long, EventRecoveryStatuses.Kept> _inner = new();

        internal Action? AfterNextGet { get; set; }

        public EventRecoveryStatuses.Kept this[long key]
        {
            get => _inner[key];
            set => _inner[key] = value;
        }

        public ICollection<long> Keys => _inner.Keys;

        public ICollection<EventRecoveryStatuses.Kept> Values => _inner.Values;

        public int Count => _inner.Count;

        public bool IsReadOnly => false;

        public void Add(long key, EventRecoveryStatuses.Kept value) => _inner.Add(key, value);

        public void Add(KeyValuePair<long, EventRecoveryStatuses.Kept> item)
            => ((ICollection<KeyValuePair<long, EventRecoveryStatuses.Kept>>)_inner).Add(item);

        public void Clear() => _inner.Clear();

        public bool Contains(KeyValuePair<long, EventRecoveryStatuses.Kept> item)
            => ((ICollection<KeyValuePair<long, EventRecoveryStatuses.Kept>>)_inner).Contains(item);

        public bool ContainsKey(long key) => _inner.ContainsKey(key);

        public void CopyTo(KeyValuePair<long, EventRecoveryStatuses.Kept>[] array, int arrayIndex)
            => ((ICollection<KeyValuePair<long, EventRecoveryStatuses.Kept>>)_inner).CopyTo(array, arrayIndex);

        public IEnumerator<KeyValuePair<long, EventRecoveryStatuses.Kept>> GetEnumerator() => _inner.GetEnumerator();

        public bool Remove(long key) => _inner.Remove(key);

        public bool Remove(KeyValuePair<long, EventRecoveryStatuses.Kept> item)
            => ((ICollection<KeyValuePair<long, EventRecoveryStatuses.Kept>>)_inner).Remove(item);

        public bool TryGetValue(long key, out EventRecoveryStatuses.Kept value)
        {
            bool found = _inner.TryGetValue(key, out value!);
            Action? step = AfterNextGet;
            if (step != null)
            {
                AfterNextGet = null;
                step();
            }

            return found;
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private EventRecoveryStatus Status(IOutbox.Call call)
    {
        EventRecoveryStatus? status = feed.RecoveryStatuses.Get(call.RequestId);
        Assert.NotNull(status);
        return status;
    }
}
