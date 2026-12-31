using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public class HarnessTests
{
    [Fact]
    public void SettingsHaveTheDesignsNumbers()
    {
        var expected = new RecoverySettings(
            TimeSpan.FromSeconds(20),
            TimeSpan.FromMinutes(360),
            TimeSpan.FromMinutes(5),
            null,
            7,
            3,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMinutes(10),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromMinutes(2),
            TimeSpan.FromMinutes(1),
            3,
            TimeSpan.FromMinutes(1),
            128,
            TimeSpan.FromSeconds(1));

        Assert.Equal(expected, Harness.Settings());
        Assert.Equal(
            expected with { MaxInactivity = TimeSpan.FromSeconds(40) },
            Harness.Settings(TimeSpan.FromSeconds(40)));
        Assert.Equal(
            expected with { MaxRecoveryTime = TimeSpan.FromMinutes(90), SnapshotCompleteTimeout = TimeSpan.FromSeconds(30) },
            Harness.Settings(TimeSpan.FromMinutes(90), TimeSpan.FromSeconds(30)));
        Assert.Equal(
            expected with { InitialSnapshotInterval = TimeSpan.FromMinutes(5) },
            Harness.WithInitialSnapshotInterval(TimeSpan.FromMinutes(5)));
        Assert.Null(Harness.WithInitialSnapshotInterval(null).InitialSnapshotInterval);
    }

    [Fact]
    public void TheConstructorBuildsAMachineThatHasAskedForNothing()
    {
        var harness = new Harness();

        Assert.Equal(Harness.Settings(), harness.ConfiguredSettings);
        Assert.Equal(Harness.StartAt, harness.Clock.GetUtcNow());
        Assert.Equal(Stamp.Of(Harness.StartAt.ToUnixTimeMilliseconds()), harness.FeedClock.Stamp());
        Assert.Equal(1_000_000_000L, harness.Clock.TimestampFrequency);
        Assert.Equal(new List<long> { 1, 2 }, harness.Producers.GetAvailableProducers().Keys);
        Assert.Empty(harness.Calls);
        Assert.Empty(harness.Cancelled);
        Assert.Empty(harness.Resets);
        Assert.Empty(harness.ResetNumbers);
        Assert.Empty(harness.Replied);
        Assert.Empty(harness.Statuses);
        Assert.Empty(harness.PublicStatuses);
        Assert.Empty(harness.Events);
        Assert.Empty(harness.FailureReasons);
        Assert.Empty(harness.FailureBackoffs);
        Assert.Empty(harness.Sessions);
        Assert.Equal(0, harness.CompletionsTold);
        Assert.Equal(0, harness.CompletionsDelivered);
        Assert.Equal(0, harness.Counters.Requested());
        Assert.Equal(0, harness.Counters.FactsFailed());
    }

    [Fact]
    public async Task AContinuationOfAReplyReadsTheStateAtTheMomentOfTheReply()
    {
        var harness = new Harness();
        var reply = Harness.NewReply();
        var state = "before";
        string? read = null;
        _ = reply.Task.ContinueWith(
            _ => read = state,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        harness.Outbox.Reply(reply, 1);
        state = "after";

        Assert.Equal("before", read);
        Assert.Contains(reply, harness.Replied);
        Assert.Equal(1L, (await reply.Task)!.Value);

        var failed = Harness.NewReply();
        state = "before";
        read = null;
        _ = failed.Task.ContinueWith(
            _ => read = state,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        var failure = new FormatException("failed");

        harness.Outbox.Fail(failed, failure);
        state = "after";

        Assert.Equal("before", read);
        Assert.Contains(failed, harness.Replied);
        Assert.Same(failure, await Assert.ThrowsAsync<FormatException>(() => failed.Task));
    }

    [Fact]
    public void TimersAreNotSupported()
    {
        var harness = new Harness();

        Assert.Throws<NotSupportedException>(
            () => harness.Clock.CreateTimer(_ => { }, null, TimeSpan.Zero, TimeSpan.Zero));
    }

    [Fact]
    public void BothClockModesStartWhereTheyShould()
    {
        var startMillis = Harness.StartAt.ToUnixTimeMilliseconds();

        var following = new Harness();
        Assert.Equal(new Stamp(startMillis, startMillis), following.FeedClock.Stamp());
        Assert.Equal(startMillis, following.FeedClock.MonoMillis());
        Assert.Equal(startMillis * 1_000_000L, following.Clock.GetTimestamp());

        var split = new Harness(Harness.Settings(), true);
        Assert.Equal(startMillis, split.FeedClock.WallMillis());
        Assert.Equal(1, split.FeedClock.MonoMillis());
        Assert.Equal(new Stamp(startMillis, 1), split.FeedClock.Stamp());
        Assert.Equal(5_000_000_000L, split.Clock.GetTimestamp());
    }

    [Fact]
    public void ProducersAreListed()
    {
        var harness = new Harness(Harness.Settings(), false, 60);
        var all = harness.Producers.GetAvailableProducers();

        Assert.Equal(new List<long> { 1, 2 }, all.Keys);
        Assert.Equal("pre", all[1].GetName());
        Assert.Equal("pre feed", all[1].GetDescription());
        Assert.Equal("https://api.example.invalid/v1/pre", all[1].GetApiUrl());
        Assert.True(all[1].IsAvailable());
        Assert.Equal(60, all[1].GetStatefulRecoveryWindowInMinutes());
        Assert.Equal(ProducerScope.Prematch, Assert.Single(all[1].GetProducerScopes()));

        Assert.Equal("live", all[2].GetName());
        Assert.Equal("live feed", all[2].GetDescription());
        Assert.Equal("https://api.example.invalid/v1/live", all[2].GetApiUrl());
        Assert.True(all[2].IsAvailable());
        Assert.Equal(60, all[2].GetStatefulRecoveryWindowInMinutes());
        Assert.Equal(ProducerScope.Live, Assert.Single(all[2].GetProducerScopes()));

        Assert.Equal(new List<long> { 1 }, harness.Producers.GetActiveProducersInScope(ProducerScope.Prematch).Keys);
        Assert.Equal(new List<long> { 2 }, harness.Producers.GetActiveProducersInScope(ProducerScope.Live).Keys);

        var listed = Harness.List(4320);
        Assert.Equal(2, listed.Count);
        Assert.Equal(4320, listed[0].StatefulRecoveryWindowInMinutes);
        Assert.Equal(4320, listed[1].StatefulRecoveryWindowInMinutes);
    }

    [Fact]
    public void AdvanceMovesTheClockBeforeTheTick()
    {
        var following = new Harness();
        var start = following.Now();
        following.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(start + 5_000, following.Now());
        Assert.Equal(start + 5_000, following.FeedClock.WallMillis());
        Assert.Equal(start + 5_000, following.FeedClock.MonoMillis());

        following.StepWall(TimeSpan.FromSeconds(5));
        Assert.Equal(start + 10_000, following.Now());
        Assert.Equal(start + 10_000, following.FeedClock.MonoMillis());

        var split = new Harness(Harness.Settings(), true);
        var wall = split.Now();
        var mono = split.FeedClock.MonoMillis();
        split.StepWall(TimeSpan.FromSeconds(5));
        Assert.Equal(wall + 5_000, split.Now());
        Assert.Equal(mono, split.FeedClock.MonoMillis());
        split.AdvanceMono(TimeSpan.FromSeconds(7));
        Assert.Equal(wall + 5_000, split.Now());
        Assert.Equal(mono + 7_000, split.FeedClock.MonoMillis());
        split.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(wall + 8_000, split.Now());
        Assert.Equal(mono + 10_000, split.FeedClock.MonoMillis());
    }

    [Fact]
    public void SnapshotsFiltersByProducerAndKind()
    {
        var harness = new Harness();
        var first = new IOutbox.Call.Snapshot(1, "pre", 10, null);
        var other = new IOutbox.Call.Snapshot(2, "live", 11, null);
        var eventCall = new IOutbox.Call.Event(1, "pre", 12, new URN("od:match:1"), false);
        harness.Calls.Add(first);
        harness.Calls.Add(eventCall);
        harness.Calls.Add(other);

        Assert.Equal(new[] { first }, harness.Snapshots(1));
        Assert.Equal(new[] { other }, harness.Snapshots(2));
        Assert.Empty(harness.Snapshots(3));
    }

    [Fact]
    public void LastSnapshotWithoutARequestNamesTheProducer()
    {
        var harness = new Harness();

        var thrown = Assert.Throws<InvalidOperationException>(() => harness.LastSnapshot(2));
        Assert.Contains("producer 2", thrown.Message, StringComparison.Ordinal);

        var first = new IOutbox.Call.Snapshot(2, "live", 10, null);
        var second = new IOutbox.Call.Snapshot(2, "live", 11, null);
        harness.Calls.Add(first);
        harness.Calls.Add(second);
        Assert.Same(second, harness.LastSnapshot(2));
    }

    [Fact]
    public void RefuseMapsEveryStatus()
    {
        long atMono = 1_234;
        var startRejected = Assert.IsType<RequestOutcome.StartRejected>(Harness.Refusal(404, true, atMono));
        Assert.Equal(404, startRejected.HttpStatus);
        Assert.Equal("answered 404", startRejected.Message);

        var notRange = Assert.IsType<RequestOutcome.Failed>(Harness.Refusal(404, false, atMono));
        Assert.Equal(404, notRange.HttpStatus);

        var unauthorized = Assert.IsType<RequestOutcome.CredentialsRejected>(Harness.Refusal(401, false, atMono));
        Assert.Equal(401, unauthorized.HttpStatus);
        Assert.Equal(atMono, unauthorized.AtMono);
        Assert.IsType<RequestOutcome.CredentialsRejected>(Harness.Refusal(401, true, atMono));

        var forbidden = Assert.IsType<RequestOutcome.CredentialsRejected>(Harness.Refusal(403, false, atMono));
        Assert.Equal(403, forbidden.HttpStatus);
        Assert.Equal(atMono, forbidden.AtMono);

        foreach (var status in new[] { 200, 400, 408, 429, 500, 503 })
        {
            var failed = Assert.IsType<RequestOutcome.Failed>(Harness.Refusal(status, false, atMono));
            Assert.Equal(status, failed.HttpStatus);
            Assert.Equal($"answered {status}", failed.Message);
        }
    }

    [Fact]
    public void HarnessClockMovesEachSideOnlyInItsMode()
    {
        var split = new HarnessClock(true);
        Assert.Equal(Harness.StartAt, split.GetUtcNow());
        Assert.Equal(5_000_000_000L, split.GetTimestamp());
        split.StepWall(TimeSpan.FromSeconds(2));
        Assert.Equal(Harness.StartAt.AddSeconds(2), split.GetUtcNow());
        Assert.Equal(5_000_000_000L, split.GetTimestamp());
        split.AdvanceMono(TimeSpan.FromSeconds(3));
        Assert.Equal(Harness.StartAt.AddSeconds(2), split.GetUtcNow());
        Assert.Equal(8_000_000_000L, split.GetTimestamp());
        split.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(Harness.StartAt.AddSeconds(3), split.GetUtcNow());
        Assert.Equal(9_000_000_000L, split.GetTimestamp());

        var following = new HarnessClock(false);
        Assert.Equal(Harness.StartAt.ToUnixTimeMilliseconds() * 1_000_000L, following.GetTimestamp());
        following.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(
            (Harness.StartAt.ToUnixTimeMilliseconds() + 1_000) * 1_000_000L,
            following.GetTimestamp());
    }
}
