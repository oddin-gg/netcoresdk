using System.Net;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Messages;
using Xunit;
using EventRecoveryOutcome = Oddin.OddsFeedSdk.API.Entities.EventRecoveryOutcome;
using EventRecoveryResult = Oddin.OddsFeedSdk.API.Entities.EventRecoveryResult;
using EventRecoveryState = Oddin.OddsFeedSdk.API.Entities.EventRecoveryState;
using PublicEventRecoveryStatus = Oddin.OddsFeedSdk.API.Entities.EventRecoveryStatus;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The client's event recovery calls over the real actor: the old methods' table, the typed results,
/// the caller's wait and token, the status, and the close race of a post.
/// </summary>
public class RecoveryManagerTests
{
    private const string EventText = "od:match:1";

    private static readonly string[] TwoRefusalLog =
    {
        "WARN Recovery of od:match:1 from producer 99 not accepted: unknown producer 99, 1 so far",
        "DEBUG Recovery of od:match:1 from producer 99 not accepted: unknown producer 99"
    };

    private static readonly string[] RefusalAndFailureLog =
    {
        "WARN Recovery of od:match:1 from producer 99 not accepted: unknown producer 99, 1 so far",
        "DEBUG Recovery of od:match:1 from producer 99 not accepted: unknown producer 99",
        "WARN Recovery of od:match:1 from producer 1 failed: the API did not accept it: boom, 1 so far",
        "DEBUG Recovery of od:match:1 from producer 1 failed: the API did not accept it: boom"
    };

    public enum Scenario
    {
        Api200,
        Api202,
        Api404,
        Api503Answer,
        Api401,
        MarkerBeforeAnswer,
        NotOpen,
        ActorClosed,
        NotConnected,
        UnknownProducer,
        NoReceiver,
        OverLimit,
        QueueFull,
        TooManyCompletions,
        DeferredPastTheMaximum,
        CallThrows,
        LostQueue,
        LastReceiverClosed,
        TimedOutInFlight,
        TimedOutDeferred
    }

    private enum LogKind
    {
        None,
        Refused,
        Failed
    }

    public static IEnumerable<object[]> Scenarios()
    {
        foreach (Scenario scenario in Enum.GetValues<Scenario>())
        {
            yield return [scenario, ExceptionHandlingStrategy.CATCH, false];
            yield return [scenario, ExceptionHandlingStrategy.CATCH, true];
            yield return [scenario, ExceptionHandlingStrategy.THROW, false];
            yield return [scenario, ExceptionHandlingStrategy.THROW, true];
        }
    }

    // ---- the old methods' table

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task OldMethodsTranslateEveryResult(
        Scenario scenario, ExceptionHandlingStrategy strategy, bool stateful)
    {
        RunResult run = await RunOldAsync(scenario, strategy, stateful);
        string? reason = ExpectedReason(scenario);
        int requests = ExpectedRequests(scenario);
        LogKind log = ExpectedLog(scenario);

        Assert.Equal(requests, run.Requests);
        if (requests > 0 && scenario != Scenario.OverLimit)
        {
            Assert.Equal(stateful ? "stateful " + EventText : "odds " + EventText, run.RequestedPath);
        }

        if (log == LogKind.Failed && strategy == ExceptionHandlingStrategy.THROW)
        {
            var failure = Assert.IsType<CommunicationException>(run.Error);
            Assert.Equal(reason, failure.Message);
            Assert.Null(run.OldStatus);
            Assert.Empty(run.LogLines);
            return;
        }

        Assert.Null(run.Error);
        Assert.Equal(ExpectedOldStatus(scenario, strategy), run.OldStatus);
        if (log == LogKind.None)
        {
            Assert.Empty(run.LogLines);
        }
        else
        {
            string line = log == LogKind.Refused
                ? $"WARN Recovery of {EventText} from producer {ProducerId(scenario)} not accepted: {reason}, 1 so far"
                : $"WARN Recovery of {EventText} from producer {ProducerId(scenario)} failed: {reason}, 1 so far";
            Assert.Equal(new[] { line }, run.LogLines);
        }
    }

    // ---- the async methods' typed results

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task AsyncMethodsReturnEveryOutcomeAsTypedResult(
        Scenario scenario, ExceptionHandlingStrategy strategy, bool stateful)
    {
        RunResult run = await RunAsyncMethodAsync(scenario, strategy, stateful);

        Assert.Null(run.Error);
        Assert.Empty(run.LogLines);
        Assert.Equal(ExpectedRequests(scenario), run.Requests);
        if (run.Requests > 0 && scenario != Scenario.OverLimit)
        {
            Assert.Equal(stateful ? "stateful " + EventText : "odds " + EventText, run.RequestedPath);
        }

        EventRecoveryResult result = Assert.IsType<EventRecoveryResult>(run.AsyncResult);
        Assert.Equal(ExpectedOutcome(scenario), result.Outcome);
        Assert.Equal(ExpectedReason(scenario), result.Reason);
        Assert.Equal(ExpectedAsyncHttpStatus(scenario), result.HttpStatus);
        if (result.Outcome == EventRecoveryOutcome.Accepted)
        {
            Assert.NotNull(result.RequestId);
            Assert.True(result.RequestId > 0);
        }
        else
        {
            Assert.Null(result.RequestId);
        }
    }

    // ---- the log

    [Fact]
    public async Task RefusalsAndFailuresHaveSeparateThrottlesAndTheRestAreDebug()
    {
        await using var h = new ManagerHarness();
        await h.OpenAsync();
        h.Producer = new FakeProducer(99);
        for (int i = 0; i < 2; i++)
        {
            HttpStatusCode status = await Task.Run(
                () => h.Manager.InitiateEventOddsMessagesRecovery(h.Producer, h.EventId),
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        }

        Assert.Equal(TwoRefusalLog, h.Log.Lines);

        h.Producer = new FakeProducer((int)Harness.Pre);
        h.Actor.Requests.OnSend = (_, _) => throw new InvalidOperationException("boom");
        for (int i = 0; i < 2; i++)
        {
            HttpStatusCode failed = await Task.Run(
                () => h.Manager.InitiateEventOddsMessagesRecovery(h.Producer, h.EventId),
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.InternalServerError, failed);
        }

        Assert.Equal(RefusalAndFailureLog, h.Log.Lines);
    }

    // ---- the path of the recorded request

    [Fact]
    public async Task TheOddsMethodAsksForOddsMessagesAndTheStatefulOneForStatefulMessages()
    {
        await using var h = new ManagerHarness();
        await h.OpenAsync();

        Task<EventRecoveryResult> odds = h.Manager.RecoverEventOddsMessagesAsync(h.Producer, h.EventId, TestContext.Current.CancellationToken);
        RecordedRequest oddsRequest = await h.Actor.Requests.NextAsync().OrHang("the odds request");
        Assert.Equal("odds " + EventText, oddsRequest.Path);
        await odds.OrHang("the odds result");

        Task<EventRecoveryResult> stateful = h.Manager.RecoverEventStatefulMessagesAsync(h.Producer, h.EventId, TestContext.Current.CancellationToken);
        RecordedRequest statefulRequest = await h.Actor.Requests.NextAsync().OrHang("the stateful request");
        Assert.Equal("stateful " + EventText, statefulRequest.Path);
        await stateful.OrHang("the stateful result");
    }

    // ---- the wait

    [Fact]
    public async Task TheWaitEndsAtHttpTimeoutPlusASecond()
    {
        await using var h = new ManagerHarness(httpClientTimeout: TimeSpan.FromSeconds(30));
        await h.OpenAsync();
        h.HoldRequest();

        Task<EventRecoveryResult> call = h.Manager.RecoverEventOddsMessagesAsync(h.Producer, h.EventId, TestContext.Current.CancellationToken);
        await h.Actor.Requests.NextAsync().OrHang("the request");
        Assert.Equal(TimeSpan.FromSeconds(31), h.Clock.LastDueTime);

        h.Clock.Advance(TimeSpan.FromMilliseconds(30_999));
        Assert.False(call.IsCompleted);

        h.Clock.Advance(TimeSpan.FromMilliseconds(1));
        EventRecoveryResult result = await call.OrHang("the timeout");
        Assert.Equal(EventRecoveryOutcome.TimedOut, result.Outcome);
        Assert.Equal("no answer within 31 s", result.Reason);
        Assert.Null(result.RequestId);
        Assert.Null(result.HttpStatus);
    }

    [Fact]
    public async Task AWaitPastIntMaxValueMillisIsCut()
    {
        // the actor keeps its own clock, so a tick after the jump does not end the request by its six hours
        await using var h = new ManagerHarness(httpClientTimeout: TimeSpan.FromDays(30), ownActorClock: true);
        await h.OpenAsync();
        h.HoldRequest();

        Task<EventRecoveryResult> call = h.Manager.RecoverEventOddsMessagesAsync(h.Producer, h.EventId, TestContext.Current.CancellationToken);
        await h.Actor.Requests.NextAsync().OrHang("the request");
        Assert.Equal(TimeSpan.FromMilliseconds(int.MaxValue), h.Clock.LastDueTime);

        h.Clock.Advance(TimeSpan.FromMilliseconds(int.MaxValue));
        EventRecoveryResult result = await call.OrHang("the timeout");
        Assert.Equal(EventRecoveryOutcome.TimedOut, result.Outcome);
        Assert.Equal("no answer within 2147483 s", result.Reason);
    }

    [Fact]
    public async Task AnAnswerAfterTheCallerLeftChangesNothingForItAndTheStatusGoesOn()
    {
        await using var h = new ManagerHarness();
        await h.OpenAsync();
        var answer = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Actor.Requests.OnSend = (_, _) => answer.Task;

        Task<EventRecoveryResult> call = h.Manager.RecoverEventOddsMessagesAsync(h.Producer, h.EventId, TestContext.Current.CancellationToken);
        RecordedRequest request = await h.Actor.Requests.NextAsync().OrHang("the request");
        h.Clock.Advance(TimeSpan.FromSeconds(31));
        EventRecoveryResult result = await call.OrHang("the timeout");
        Assert.Equal(EventRecoveryOutcome.TimedOut, result.Outcome);

        Task given = h.AnswerGiven();
        answer.SetResult(new RequestOutcome.Accepted(202));
        await given.OrHang("the answer given to the actor");
        await h.Actor.Actor.Barrier().OrHang("the answer handled");
        PublicEventRecoveryStatus pending = h.Manager.GetEventRecoveryStatus(request.RequestId)!;
        Assert.Equal(EventRecoveryState.Pending, pending.State);

        h.Session.SnapshotComplete(Harness.Pre, request.RequestId);
        await h.Actor.Actor.Barrier().OrHang("the marker handled");
        PublicEventRecoveryStatus completed = h.Manager.GetEventRecoveryStatus(request.RequestId)!;
        Assert.Equal(EventRecoveryState.Completed, completed.State);
        Assert.Null(completed.Reason);
    }

    [Theory]
    [InlineData("token")]
    [InlineData("clock")]
    public async Task AnAnswerThatCameBeforeTheCallersEndWins(string way)
    {
        await using var h = new ManagerHarness();
        await h.OpenAsync();
        h.Actor.Requests.OnSend = (_, _) =>
            Task.FromResult<RequestOutcome>(new RequestOutcome.Accepted(202));
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<EventRecoveryReply>? reply = null;
        using var releasePoster = new ManualResetEventSlim(false);
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        h.Actor.Actor.AfterPostWrite = fact =>
        {
            if (fact is Fact.RecoverEvent recover)
            {
                reply = recover.Reply;
                written.TrySetResult();
                releasePoster.Wait(cancellation);
            }
        };
        using var cts = new CancellationTokenSource();
        Task<EventRecoveryResult>? call = null;
        Task poster = Task.Run(
            () =>
            {
                call = h.Manager.RecoverEventOddsMessagesAsync(h.Producer, h.EventId, cts.Token);
            },
            cancellation);
        try
        {
            await written.Task.OrHang("the fact written");
            h.Actor.Actor.Wake();
            RecordedRequest request = await h.Actor.Requests.NextAsync().OrHang("the request");
            await reply!.Task.OrHang("the answer of the fact");
            if (way == "token")
            {
                await cts.CancelAsync();
            }
            else
            {
                h.Clock.Advance(TimeSpan.FromSeconds(31));
            }

            releasePoster.Set();
            await poster.OrHang("the post returned");
            EventRecoveryResult result = await call!.OrHang("the result");
            Assert.Equal(EventRecoveryOutcome.Accepted, result.Outcome);
            Assert.Equal(request.RequestId, result.RequestId);
            Assert.Equal(HttpStatusCode.Accepted, result.HttpStatus);
            Assert.Null(result.Reason);
        }
        finally
        {
            releasePoster.Set();
        }
    }

    // ---- the token

    [Fact]
    public async Task ATokenCancelledBeforeTheCallMakesNoAsk()
    {
        await using var h = new ManagerHarness();
        await h.OpenAsync();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        OperationCanceledException failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => h.Manager.RecoverEventOddsMessagesAsync(h.Producer, h.EventId, cts.Token));
        Assert.Equal(cts.Token, failure.CancellationToken);
        Assert.Equal(0, h.Actor.Requests.Count);
        Assert.Equal(0, h.Actor.Actor.Counters().EventRequested());
        Assert.Equal(0, h.Clock.CreatedTimers);
    }

    [Fact]
    public async Task ATokenCancelledWhileQueuedMakesNoRequest()
    {
        await using var h = new ManagerHarness();
        h.Actor.Open(1, MessageInterest.AllMessages);
        using var cts = new CancellationTokenSource();

        Task<EventRecoveryResult> call = h.Manager.RecoverEventOddsMessagesAsync(h.Producer, h.EventId, cts.Token);
        await cts.CancelAsync();
        OperationCanceledException failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Equal(cts.Token, failure.CancellationToken);

        h.Actor.StartUp();
        await h.Actor.Actor.Barrier().OrHang("the queued ask handled");
        Assert.Equal(0, h.Actor.Requests.Count);
        Assert.Equal(0, h.Actor.Actor.Counters().EventRequested());
        Assert.Equal(1, h.Actor.Actor.Counters().EventCallerGone());
    }

    [Fact]
    public async Task AWaitEndedWhileQueuedMakesNoRequest()
    {
        await using var h = new ManagerHarness();
        h.Actor.Open(1, MessageInterest.AllMessages);

        Task<EventRecoveryResult> call = h.Manager.RecoverEventOddsMessagesAsync(h.Producer, h.EventId, TestContext.Current.CancellationToken);
        h.Clock.Advance(TimeSpan.FromSeconds(31));
        EventRecoveryResult result = await call.OrHang("the timeout");
        Assert.Equal(EventRecoveryOutcome.TimedOut, result.Outcome);
        Assert.Equal("no answer within 31 s", result.Reason);

        h.Actor.StartUp();
        await h.Actor.Actor.Barrier().OrHang("the queued ask handled");
        Assert.Equal(0, h.Actor.Requests.Count);
        Assert.Equal(0, h.Actor.Actor.Counters().EventRequested());
        Assert.Equal(1, h.Actor.Actor.Counters().EventCallerGone());
    }

    [Fact]
    public async Task ATokenCancelledWhileDeferredMakesNoRequestAtTheRelease()
    {
        await using var h = new ManagerHarness();
        await h.OpenAsync();
        h.Session.ChannelLost();
        await h.Actor.Actor.Barrier().OrHang("the loss handled");
        using var cts = new CancellationTokenSource();

        Task<EventRecoveryResult> call = h.Manager.RecoverEventOddsMessagesAsync(h.Producer, h.EventId, cts.Token);
        await h.Actor.Actor.Barrier().OrHang("the ask deferred");
        await cts.CancelAsync();
        OperationCanceledException failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Equal(cts.Token, failure.CancellationToken);

        h.Session.ChannelReopened();
        await h.Actor.Actor.Barrier().OrHang("the release handled");
        Assert.Equal(0, h.Actor.Requests.Count);
        Assert.Equal(0, h.Actor.Actor.Counters().EventRequested());
        Assert.Equal(1, h.Actor.Actor.Counters().EventCallerGone());
    }

    [Fact]
    public async Task AWaitEndedWhileDeferredMakesNoRequestAtTheRelease()
    {
        await using var h = new ManagerHarness();
        await h.OpenAsync();
        h.Session.ChannelLost();
        await h.Actor.Actor.Barrier().OrHang("the loss handled");

        Task<EventRecoveryResult> call = h.Manager.RecoverEventOddsMessagesAsync(h.Producer, h.EventId, TestContext.Current.CancellationToken);
        await h.Actor.Actor.Barrier().OrHang("the ask deferred");
        h.Clock.Advance(TimeSpan.FromSeconds(31));
        EventRecoveryResult result = await call.OrHang("the timeout");
        Assert.Equal(EventRecoveryOutcome.TimedOut, result.Outcome);
        Assert.Equal("no answer within 31 s", result.Reason);

        h.Session.ChannelReopened();
        await h.Actor.Actor.Barrier().OrHang("the release handled");
        Assert.Equal(0, h.Actor.Requests.Count);
        Assert.Equal(0, h.Actor.Actor.Counters().EventRequested());
        Assert.Equal(1, h.Actor.Actor.Counters().EventCallerGone());
    }

    [Fact]
    public async Task ATokenCancelledWhileInFlightLetsTheRequestGoOnAndItsStatusBeRead()
    {
        await using var h = new ManagerHarness();
        await h.OpenAsync();
        var answer = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Actor.Requests.OnSend = (_, token) =>
        {
            sent.SetResult(token);
            return answer.Task;
        };
        using var cts = new CancellationTokenSource();

        Task<EventRecoveryResult> call = h.Manager.RecoverEventOddsMessagesAsync(h.Producer, h.EventId, cts.Token);
        RecordedRequest request = await h.Actor.Requests.NextAsync().OrHang("the request");
        await cts.CancelAsync();
        OperationCanceledException failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Equal(cts.Token, failure.CancellationToken);
        CancellationToken requestToken = await sent.Task.OrHang("the request's token");
        Assert.False(requestToken.IsCancellationRequested);

        Task given = h.AnswerGiven();
        answer.SetResult(new RequestOutcome.Accepted(202));
        await given.OrHang("the answer given to the actor");
        await h.Actor.Actor.Barrier().OrHang("the answer handled");
        PublicEventRecoveryStatus pending = h.Manager.GetEventRecoveryStatus(request.RequestId)!;
        Assert.Equal(EventRecoveryState.Pending, pending.State);

        h.Session.SnapshotComplete(Harness.Pre, request.RequestId);
        await h.Actor.Actor.Barrier().OrHang("the marker handled");
        PublicEventRecoveryStatus completed = h.Manager.GetEventRecoveryStatus(request.RequestId)!;
        Assert.Equal(EventRecoveryState.Completed, completed.State);
    }

    // ---- the timer

    [Theory]
    [InlineData("answered")]
    [InlineData("refused")]
    [InlineData("timedOut")]
    [InlineData("token")]
    public async Task TheTimerIsGoneAfterTheCallEnds(string way)
    {
        await using var h = new ManagerHarness();
        await h.OpenAsync();
        using var cts = new CancellationTokenSource();
        if (way == "refused")
        {
            h.Producer = new FakeProducer(99);
        }

        if (way is "timedOut" or "token")
        {
            h.HoldRequest();
        }
        else
        {
            h.Actor.Requests.OnSend = (_, _) =>
                Task.FromResult<RequestOutcome>(new RequestOutcome.Accepted(202));
        }

        Task<EventRecoveryResult> call = h.Manager.RecoverEventOddsMessagesAsync(h.Producer, h.EventId, cts.Token);
        if (way == "timedOut")
        {
            await h.Actor.Requests.NextAsync().OrHang("the request");
            h.Clock.Advance(TimeSpan.FromSeconds(31));
        }
        else if (way == "token")
        {
            await h.Actor.Requests.NextAsync().OrHang("the request");
            await cts.CancelAsync();
        }

        if (way == "token")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        }
        else
        {
            await call.OrHang("the result");
        }

        Assert.Equal(1, h.Clock.CreatedTimers);
        Assert.Equal(0, h.Clock.ActiveTimers);
    }

    // ---- the status

    [Fact]
    public async Task StatusIsNullWithoutAnActorAndForAnUnknownId()
    {
        await using var withoutActor = new ManagerHarness(open: false);
        Assert.Null(withoutActor.Manager.GetEventRecoveryStatus(1));

        await using var h = new ManagerHarness();
        await h.OpenAsync();
        Assert.Null(h.Manager.GetEventRecoveryStatus(12_345));
    }

    [Fact]
    public async Task StatusOfAPendingRecoveryHasEveryMember()
    {
        await using var h = new ManagerHarness();
        await h.OpenAsync();
        DateTimeOffset startedAt = h.Clock.GetUtcNow();

        Task<EventRecoveryResult> call = h.Manager.RecoverEventOddsMessagesAsync(h.Producer, h.EventId, TestContext.Current.CancellationToken);
        RecordedRequest request = await h.Actor.Requests.NextAsync().OrHang("the request");
        EventRecoveryResult result = await call.OrHang("the accepted result");
        long id = Assert.IsType<long>(result.RequestId);
        Assert.Equal(request.RequestId, id);

        PublicEventRecoveryStatus status = h.Manager.GetEventRecoveryStatus(id)!;
        Assert.Equal(id, status.RequestId);
        Assert.Equal((int)Harness.Pre, status.ProducerId);
        Assert.Equal(h.EventId, status.EventId);
        Assert.Equal(EventRecoveryState.Pending, status.State);
        Assert.Equal(startedAt, status.StartedAt);
        Assert.Null(status.EndedAt);
        Assert.Null(status.Reason);
    }

    [Fact]
    public async Task StatusOfACompletedRecoveryHasEveryMember()
    {
        await using var h = new ManagerHarness();
        await h.OpenAsync();
        DateTimeOffset startedAt = h.Clock.GetUtcNow();

        EventRecoveryResult result = await h.Manager.RecoverEventOddsMessagesAsync(h.Producer, h.EventId, TestContext.Current.CancellationToken)
            .OrHang("the accepted result");
        long id = Assert.IsType<long>(result.RequestId);
        h.Clock.Advance(TimeSpan.FromSeconds(2));
        DateTimeOffset endedAt = h.Clock.GetUtcNow();
        h.Session.SnapshotComplete(Harness.Pre, id);
        await h.Actor.Actor.Barrier().OrHang("the marker handled");

        PublicEventRecoveryStatus status = h.Manager.GetEventRecoveryStatus(id)!;
        Assert.Equal(id, status.RequestId);
        Assert.Equal((int)Harness.Pre, status.ProducerId);
        Assert.Equal(h.EventId, status.EventId);
        Assert.Equal(EventRecoveryState.Completed, status.State);
        Assert.Equal(startedAt, status.StartedAt);
        Assert.Equal(endedAt, status.EndedAt);
        Assert.Null(status.Reason);
    }

    [Fact]
    public async Task StatusOfAFailedRecoveryHasEveryMember()
    {
        await using var h = new ManagerHarness();
        await h.OpenAsync();
        h.Actor.Requests.OnSend = (_, _) =>
            Task.FromResult<RequestOutcome>(new RequestOutcome.Failed(404, "answered 404"));
        DateTimeOffset startedAt = h.Clock.GetUtcNow();

        EventRecoveryResult result = await h.Manager.RecoverEventOddsMessagesAsync(h.Producer, h.EventId, TestContext.Current.CancellationToken)
            .OrHang("the failed result");
        Assert.Equal(EventRecoveryOutcome.Failed, result.Outcome);
        long id = LastRequestId(h);
        Assert.True(id > 0);

        PublicEventRecoveryStatus status = h.Manager.GetEventRecoveryStatus(id)!;
        Assert.Equal(id, status.RequestId);
        Assert.Equal((int)Harness.Pre, status.ProducerId);
        Assert.Equal(h.EventId, status.EventId);
        Assert.Equal(EventRecoveryState.Failed, status.State);
        Assert.Equal(startedAt, status.StartedAt);
        Assert.Equal(h.Clock.GetUtcNow(), status.EndedAt);
        Assert.Equal("the API did not accept it: answered 404", status.Reason);
    }

    [Fact]
    public async Task StatusOfATimedOutRecoveryHasEveryMember()
    {
        await using var h = new ManagerHarness();
        await h.OpenAsync();
        DateTimeOffset startedAt = h.Clock.GetUtcNow();

        EventRecoveryResult result = await h.Manager.RecoverEventOddsMessagesAsync(h.Producer, h.EventId, TestContext.Current.CancellationToken)
            .OrHang("the accepted result");
        long id = Assert.IsType<long>(result.RequestId);
        h.Clock.Advance(Harness.Settings().SnapshotCompleteTimeout + TimeSpan.FromSeconds(1));
        h.Actor.Actor.Wake();
        await h.Actor.Actor.Barrier().OrHang("the tick handled");

        PublicEventRecoveryStatus status = h.Manager.GetEventRecoveryStatus(id)!;
        Assert.Equal(id, status.RequestId);
        Assert.Equal((int)Harness.Pre, status.ProducerId);
        Assert.Equal(h.EventId, status.EventId);
        Assert.Equal(EventRecoveryState.TimedOut, status.State);
        Assert.Equal(startedAt, status.StartedAt);
        Assert.Equal(h.Clock.GetUtcNow(), status.EndedAt);
        Assert.Equal("no snapshot complete, nor anything of it heard, within PT5M", status.Reason);
    }

    [Fact]
    public async Task StatusStaysReadableAfterTheActorClosed()
    {
        await using var h = new ManagerHarness();
        await h.OpenAsync();
        EventRecoveryResult result = await h.Manager.RecoverEventOddsMessagesAsync(h.Producer, h.EventId, TestContext.Current.CancellationToken)
            .OrHang("the accepted result");
        long id = Assert.IsType<long>(result.RequestId);
        h.Session.SnapshotComplete(Harness.Pre, id);
        await h.Actor.Actor.Barrier().OrHang("the marker handled");
        PublicEventRecoveryStatus before = h.Manager.GetEventRecoveryStatus(id)!;

        await h.Actor.Actor.Close().OrHang("the close");

        PublicEventRecoveryStatus after = h.Manager.GetEventRecoveryStatus(id)!;
        Assert.Equal(before, after);
    }

    // ---- null arguments

    [Fact]
    public async Task NullArgumentsThrowFromTheCallItself()
    {
        await using var h = new ManagerHarness();

        Assert.Throws<ArgumentNullException>(
            () => h.Manager.InitiateEventOddsMessagesRecovery(null!, h.EventId));
        Assert.Throws<ArgumentNullException>(
            () => h.Manager.InitiateEventStatefulMessagesRecovery(null!, h.EventId));
        Assert.Throws<ArgumentNullException>(
            () => h.Manager.InitiateEventOddsMessagesRecovery(h.Producer, null!));
        Assert.Throws<ArgumentNullException>(
            () => h.Manager.InitiateEventStatefulMessagesRecovery(h.Producer, null!));
        Assert.Throws<ArgumentNullException>(
            () => { _ = h.Manager.RecoverEventOddsMessagesAsync(null!, h.EventId, TestContext.Current.CancellationToken); });
        Assert.Throws<ArgumentNullException>(
            () => { _ = h.Manager.RecoverEventStatefulMessagesAsync(null!, h.EventId, TestContext.Current.CancellationToken); });
        Assert.Throws<ArgumentNullException>(
            () => { _ = h.Manager.RecoverEventOddsMessagesAsync(h.Producer, null!, TestContext.Current.CancellationToken); });
        Assert.Throws<ArgumentNullException>(
            () => { _ = h.Manager.RecoverEventStatefulMessagesAsync(h.Producer, null!, TestContext.Current.CancellationToken); });
    }

    // ---- a synchronization context that never runs anything

    [Fact]
    public async Task ACallFromAThreadWhoseSynchronizationContextNeverRunsReturns()
    {
        await using var h = new ManagerHarness();
        await h.OpenAsync();
        h.Actor.Requests.OnSend = (_, _) => Task.FromResult<RequestOutcome>(new RequestOutcome.Accepted(null));
        var done = new TaskCompletionSource<HttpStatusCode>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new NeverRunsContext());
            try
            {
                done.TrySetResult(h.Manager.InitiateEventOddsMessagesRecovery(h.Producer, h.EventId));
            }
            catch (Exception e)
            {
                done.TrySetException(e);
            }
        })
        {
            IsBackground = true
        };
        thread.Start();

        HttpStatusCode status = await done.Task.OrHang("the old method on the stuck context");
        Assert.Equal(HttpStatusCode.Accepted, status);
    }

    // ---- the close race of a post

    [Fact]
    public async Task ACloseRightAfterTheWriteDoesNotMakeThePosterAnswerRefused()
    {
        await using var h = new ManagerHarness();
        await h.OpenAsync();
        h.HoldRequest();
        var posted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releasePoster = new ManualResetEventSlim(false);
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        h.Actor.Actor.AfterPostWrite = fact =>
        {
            if (fact is Fact.RecoverEvent)
            {
                posted.TrySetResult();
                releasePoster.Wait(cancellation);
            }
        };
        Task<EventRecoveryResult>? call = null;
        Task poster = Task.Run(
            () =>
            {
                call = h.Manager.RecoverEventOddsMessagesAsync(h.Producer, h.EventId, TestContext.Current.CancellationToken);
            },
            cancellation);
        await posted.Task.OrHang("the fact written");
        h.Actor.Actor.Wake();
        RecordedRequest request = await h.Actor.Requests.NextAsync().OrHang("the request");
        Assert.True(request.RequestId > 0);

        await h.Actor.Actor.Close().OrHang("the close");
        releasePoster.Set();
        // the post has returned, with whatever it answered, before the wait can end
        await poster.OrHang("the post returned");
        h.Actor.Actor.AfterPostWrite = _ => { };
        h.Clock.Advance(TimeSpan.FromSeconds(31));

        EventRecoveryResult result = await call!.OrHang("the result");
        Assert.Equal(EventRecoveryOutcome.Failed, result.Outcome);
        Assert.Equal(EventRecoveryStatuses.FeedClosed, result.Reason);
    }

    [Fact]
    public async Task ARequestPostedAfterTheCloseCompletedIsRefusedByThePoster()
    {
        await using var h = new ManagerHarness();
        h.Actor.Open(1, MessageInterest.AllMessages);
        var beforeWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseWrite = new ManualResetEventSlim(false);
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        h.Actor.Actor.BeforePostWrite = fact =>
        {
            if (fact is Fact.RecoverEvent)
            {
                beforeWrite.TrySetResult();
                releaseWrite.Wait(cancellation);
            }
        };

        Task<EventRecoveryResult> call = Task.Run(
            () => h.Manager.RecoverEventOddsMessagesAsync(h.Producer, h.EventId, TestContext.Current.CancellationToken),
            cancellation);
        await beforeWrite.Task.OrHang("the poster before its write");
        await h.Actor.Actor.Close().OrHang("the close");
        releaseWrite.Set();
        h.Actor.Actor.BeforePostWrite = _ => { };

        EventRecoveryResult result = await call.OrHang("the refused result");
        Assert.Equal(EventRecoveryOutcome.Refused, result.Outcome);
        Assert.Equal("the recovery actor is closed", result.Reason);
        Assert.Equal(0, h.Actor.Requests.Count);
    }

    // ---- the scenario runners

    private static async Task<RunResult> RunOldAsync(
        Scenario scenario, ExceptionHandlingStrategy strategy, bool stateful)
    {
        await using ManagerHarness h = HarnessFor(scenario, strategy);
        await ArrangeAsync(h, scenario);
        Task<HttpStatusCode> call = Task.Run(
            () => stateful
                ? h.Manager.InitiateEventStatefulMessagesRecovery(h.Producer, h.EventId)
                : h.Manager.InitiateEventOddsMessagesRecovery(h.Producer, h.EventId),
            TestContext.Current.CancellationToken);
        await DriveAsync(scenario, h);
        HttpStatusCode? status = null;
        Exception? error = null;
        try
        {
            status = await call.OrHang("the old method");
        }
        catch (Exception e)
        {
            error = e;
        }

        return new RunResult(
            status,
            error,
            null,
            h.Actor.Requests.Count,
            h.LastRequestPath,
            h.Log.Lines);
    }

    private static async Task<RunResult> RunAsyncMethodAsync(
        Scenario scenario, ExceptionHandlingStrategy strategy, bool stateful)
    {
        await using ManagerHarness h = HarnessFor(scenario, strategy);
        await ArrangeAsync(h, scenario);
        Task<EventRecoveryResult> call = stateful
            ? h.Manager.RecoverEventStatefulMessagesAsync(h.Producer, h.EventId, TestContext.Current.CancellationToken)
            : h.Manager.RecoverEventOddsMessagesAsync(h.Producer, h.EventId, TestContext.Current.CancellationToken);
        await DriveAsync(scenario, h);
        EventRecoveryResult? result = null;
        Exception? error = null;
        try
        {
            result = await call.OrHang("the async method");
        }
        catch (Exception e)
        {
            error = e;
        }

        return new RunResult(
            null,
            error,
            result,
            h.Actor.Requests.Count,
            h.LastRequestPath,
            h.Log.Lines);
    }

    private static ManagerHarness HarnessFor(Scenario scenario, ExceptionHandlingStrategy strategy)
        => new(
            strategy,
            // past the maximum recovery time, so that the refusal comes before the caller's own deadline
            httpClientTimeout: scenario == Scenario.DeferredPastTheMaximum
                ? Harness.Settings().MaxRecoveryTime + TimeSpan.FromHours(1)
                : null,
            open: scenario != Scenario.NotOpen,
            controlCapacity: scenario == Scenario.QueueFull ? 2 : RecoveryActor.ControlCapacity);

    private static async Task ArrangeAsync(ManagerHarness h, Scenario scenario)
    {
        switch (scenario)
        {
            case Scenario.Api200:
                h.Actor.Requests.OnSend = (_, _) =>
                    Task.FromResult<RequestOutcome>(new RequestOutcome.Accepted(200));
                await h.OpenAsync();
                break;
            case Scenario.Api202:
                h.Actor.Requests.OnSend = (_, _) =>
                    Task.FromResult<RequestOutcome>(new RequestOutcome.Accepted(202));
                await h.OpenAsync();
                break;
            case Scenario.Api404:
                h.Actor.Requests.OnSend = (_, _) =>
                    Task.FromResult<RequestOutcome>(new RequestOutcome.Failed(404, "answered 404"));
                await h.OpenAsync();
                break;
            case Scenario.Api503Answer:
                h.Actor.Requests.OnSend = (_, _) =>
                    Task.FromResult<RequestOutcome>(new RequestOutcome.Failed(503, "answered 503"));
                await h.OpenAsync();
                break;
            case Scenario.Api401:
                h.Actor.Requests.OnSend = (_, _) =>
                    Task.FromResult<RequestOutcome>(new RequestOutcome.CredentialsRejected(401, "answered 401", 0));
                await h.OpenAsync();
                break;
            case Scenario.MarkerBeforeAnswer:
            case Scenario.LostQueue:
            case Scenario.LastReceiverClosed:
            case Scenario.TimedOutInFlight:
                h.HoldRequest();
                await h.OpenAsync();
                break;
            case Scenario.NotOpen:
                break;
            case Scenario.ActorClosed:
                await h.OpenAsync();
                await h.Actor.Actor.Close().OrHang("the actor closed");
                break;
            case Scenario.NotConnected:
                h.Session = h.Actor.Open(1, MessageInterest.AllMessages);
                h.Actor.Actor.Start();
                await h.Actor.Actor.Barrier().OrHang("the actor started");
                break;
            case Scenario.UnknownProducer:
                h.Producer = new FakeProducer(99);
                await h.OpenAsync();
                break;
            case Scenario.NoReceiver:
                h.Session = h.Actor.Open(1, MessageInterest.LiveMessagesOnly);
                h.Actor.StartUp();
                await h.Actor.Actor.Barrier().OrHang("the actor started");
                break;
            case Scenario.OverLimit:
                await h.OpenAsync();
                for (int i = 0; i < 128; i++)
                {
                    EventRecoveryReply reply = await h.Actor.Actor
                        .RecoverEvent(Harness.Pre, Harness.Match, false)
                        .OrHang("a pre-filled event recovery");
                    Assert.IsType<EventRecoveryReply.Accepted>(reply);
                }

                break;
            case Scenario.QueueFull:
                // the actor is not started, so what is asked first stays in its queue
                h.Session = h.Actor.Open(1, MessageInterest.AllMessages);
                for (int i = 0; i < 2; i++)
                {
                    _ = h.Actor.Actor.RecoverEvent(Harness.Pre, Harness.Match, false);
                }

                break;
            case Scenario.TooManyCompletions:
                h.Actor.Told.Undelivered = RecoveryMachine.MaxPendingCompletions;
                await h.OpenAsync();
                break;
            case Scenario.CallThrows:
                h.Actor.Requests.OnSend = (_, _) => throw new InvalidOperationException("boom");
                await h.OpenAsync();
                break;
            case Scenario.TimedOutDeferred:
            case Scenario.DeferredPastTheMaximum:
                await h.OpenAsync();
                h.Session.ChannelLost();
                await h.Actor.Actor.Barrier().OrHang("the loss handled");
                h.Actor.Actor.BeforeHandle = fact =>
                {
                    if (fact is Fact.RecoverEvent)
                    {
                        h.Deferred.TrySetResult();
                    }
                };
                break;
            default:
                await h.OpenAsync();
                break;
        }
    }

    private static async Task DriveAsync(Scenario scenario, ManagerHarness h)
    {
        switch (scenario)
        {
            case Scenario.MarkerBeforeAnswer:
                {
                    RecordedRequest request = await h.Actor.Requests.NextAsync().OrHang("the request");
                    h.Session.SnapshotComplete(Harness.Pre, request.RequestId);
                    break;
                }
            case Scenario.LostQueue:
                {
                    await h.Actor.Requests.NextAsync().OrHang("the request");
                    h.Actor.Actor.Down("lost");
                    break;
                }
            case Scenario.LastReceiverClosed:
                {
                    await h.Actor.Requests.NextAsync().OrHang("the request");
                    h.Session.Closed();
                    break;
                }
            case Scenario.TimedOutInFlight:
                {
                    await h.Actor.Requests.NextAsync().OrHang("the request");
                    h.Clock.Advance(TimeSpan.FromSeconds(31));
                    break;
                }
            case Scenario.TimedOutDeferred:
                {
                    await h.Deferred.Task.OrHang("the ask deferred");
                    await h.Actor.Actor.Barrier().OrHang("the ask deferred");
                    h.Clock.Advance(TimeSpan.FromSeconds(31));
                    break;
                }
            case Scenario.DeferredPastTheMaximum:
                {
                    await h.Deferred.Task.OrHang("the ask deferred");
                    await h.Actor.Actor.Barrier().OrHang("the ask deferred");
                    h.Clock.Advance(Harness.Settings().MaxRecoveryTime + TimeSpan.FromSeconds(1));
                    h.Session.ChannelReopened();
                    break;
                }
            default:
                break;
        }
    }

    private static int ProducerId(Scenario scenario) => scenario == Scenario.UnknownProducer ? 99 : (int)Harness.Pre;

    private static int ExpectedRequests(Scenario scenario) => scenario switch
    {
        Scenario.NotOpen or Scenario.ActorClosed or Scenario.NotConnected or Scenario.UnknownProducer
            or Scenario.NoReceiver or Scenario.QueueFull or Scenario.TooManyCompletions
            or Scenario.DeferredPastTheMaximum or Scenario.TimedOutDeferred => 0,
        Scenario.OverLimit => 128,
        _ => 1
    };

    private static string? ExpectedReason(Scenario scenario) => scenario switch
    {
        Scenario.Api404 => "the API did not accept it: answered 404",
        Scenario.Api503Answer => "the API did not accept it: answered 503",
        Scenario.Api401 => "the API did not accept it: answered 401",
        Scenario.NotOpen => "the feed is not open",
        Scenario.ActorClosed => "the recovery actor is closed",
        Scenario.NotConnected => "the connection is not up",
        Scenario.UnknownProducer => "unknown producer 99",
        Scenario.NoReceiver => "no session can receive it",
        Scenario.OverLimit => "too many event recoveries in flight for producer 1",
        Scenario.QueueFull => "the recovery actor's queue is full",
        Scenario.TooManyCompletions => "too many completions are waiting to be told",
        Scenario.DeferredPastTheMaximum => "waited for a session's channel longer than the maximum recovery time",
        Scenario.CallThrows => "the API did not accept it: boom",
        Scenario.LostQueue => "its snapshot went with a lost queue",
        Scenario.LastReceiverClosed => EventRecoveryStatuses.ReceiversGone,
        Scenario.TimedOutInFlight or Scenario.TimedOutDeferred => "no answer within 31 s",
        _ => null
    };

    private static EventRecoveryOutcome ExpectedOutcome(Scenario scenario) => scenario switch
    {
        Scenario.Api200 or Scenario.Api202 or Scenario.MarkerBeforeAnswer => EventRecoveryOutcome.Accepted,
        Scenario.NotOpen or Scenario.ActorClosed or Scenario.NotConnected or Scenario.UnknownProducer
            or Scenario.NoReceiver or Scenario.OverLimit or Scenario.QueueFull or Scenario.TooManyCompletions
            or Scenario.DeferredPastTheMaximum => EventRecoveryOutcome.Refused,
        Scenario.Api404 or Scenario.Api503Answer or Scenario.Api401 or Scenario.CallThrows
            or Scenario.LostQueue or Scenario.LastReceiverClosed => EventRecoveryOutcome.Failed,
        Scenario.TimedOutInFlight or Scenario.TimedOutDeferred => EventRecoveryOutcome.TimedOut,
        _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "unknown scenario")
    };

    private static HttpStatusCode? ExpectedAsyncHttpStatus(Scenario scenario) => scenario switch
    {
        Scenario.Api200 => HttpStatusCode.OK,
        Scenario.Api202 => HttpStatusCode.Accepted,
        Scenario.Api404 => HttpStatusCode.NotFound,
        Scenario.Api503Answer => HttpStatusCode.ServiceUnavailable,
        Scenario.Api401 => HttpStatusCode.Unauthorized,
        _ => null
    };

    private static HttpStatusCode ExpectedOldStatus(Scenario scenario, ExceptionHandlingStrategy strategy)
    {
        HttpStatusCode? status = ExpectedAsyncHttpStatus(scenario);
        if (status != null)
        {
            return status.Value;
        }

        return scenario switch
        {
            Scenario.MarkerBeforeAnswer => HttpStatusCode.Accepted,
            Scenario.NotOpen or Scenario.ActorClosed or Scenario.NotConnected or Scenario.UnknownProducer
                or Scenario.NoReceiver or Scenario.OverLimit or Scenario.QueueFull or Scenario.TooManyCompletions
            or Scenario.DeferredPastTheMaximum => HttpStatusCode.ServiceUnavailable,
            _ => strategy == ExceptionHandlingStrategy.THROW
                ? throw new InvalidOperationException("the scenario throws")
                : HttpStatusCode.InternalServerError
        };
    }

    private static LogKind ExpectedLog(Scenario scenario) => scenario switch
    {
        Scenario.NotOpen or Scenario.ActorClosed or Scenario.NotConnected or Scenario.UnknownProducer
            or Scenario.NoReceiver or Scenario.OverLimit or Scenario.QueueFull or Scenario.TooManyCompletions
            or Scenario.DeferredPastTheMaximum => LogKind.Refused,
        Scenario.CallThrows or Scenario.LostQueue or Scenario.LastReceiverClosed
            or Scenario.TimedOutInFlight or Scenario.TimedOutDeferred => LogKind.Failed,
        _ => LogKind.None
    };

    private static long LastRequestId(ManagerHarness h)
    {
        IReadOnlyList<RecordedRequest> requests = h.Actor.Requests.Recorded;
        Assert.NotEmpty(requests);
        return requests[^1].RequestId;
    }

    private sealed record RunResult(
        HttpStatusCode? OldStatus,
        Exception? Error,
        EventRecoveryResult? AsyncResult,
        int Requests,
        string? RequestedPath,
        IReadOnlyList<string> LogLines);

    private sealed class ManagerHarness : IAsyncDisposable
    {
        internal readonly ManagerClock Clock = new();
        internal readonly ActorHarness Actor;
        internal readonly CapturingLogger Log = new();
        internal readonly RecoveryManager Manager;
        internal ISessionFacts Session = null!;
        internal IProducer Producer = new FakeProducer((int)Harness.Pre);
        internal URN EventId = Harness.Match;
        internal TaskCompletionSource Deferred { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal ManagerHarness(
            ExceptionHandlingStrategy strategy = ExceptionHandlingStrategy.CATCH,
            TimeSpan? httpClientTimeout = null,
            bool open = true,
            int controlCapacity = RecoveryActor.ControlCapacity,
            bool ownActorClock = false)
        {
            Actor = new ActorHarness(
                clock: ownActorClock ? new ManagerClock() : Clock,
                controlCapacity: controlCapacity);
            Manager = new RecoveryManager(
                () => open ? Actor.Actor : null,
                httpClientTimeout ?? TimeSpan.FromSeconds(30),
                strategy,
                Clock,
                Log);
        }

        internal string? LastRequestPath
        {
            get
            {
                IReadOnlyList<RecordedRequest> requests = Actor.Requests.Recorded;
                return requests.Count == 0 ? null : requests[^1].Path;
            }
        }

        internal async Task OpenAsync()
        {
            Session = Actor.Open(1, MessageInterest.AllMessages);
            Actor.StartUp();
            await Actor.Actor.Barrier().OrHang("the actor started");
        }

        /// <summary>Ends once the actor is given the answer of an event recovery's request; a barrier after it has it handled.</summary>
        internal Task AnswerGiven()
        {
            var given = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Actor.Actor.BeforeHandle = fact =>
            {
                if (fact is Fact.EventAnswered)
                {
                    given.TrySetResult();
                }
            };
            return given.Task;
        }

        internal void HoldRequest()
        {
            var held = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            Actor.Requests.OnSend = (_, token) =>
            {
                token.Register(() => held.TrySetCanceled(token));
                return held.Task;
            };
        }

        public async ValueTask DisposeAsync() => await Actor.DisposeAsync();
    }

    private sealed class NeverRunsContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
        }
    }

    /// <summary>A clock the test moves, with timers that fire when it passes their due time.</summary>
    private sealed class ManagerClock : TimeProvider
    {
        private readonly Lock _lock = new();
        private readonly List<ManagerTimer> _timers = new();
        private readonly List<TimeSpan> _dueTimes = new();
        private DateTimeOffset _now = Harness.StartAt;
        private int _created;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        internal TimeSpan LastDueTime
        {
            get
            {
                lock (_lock)
                {
                    return _dueTimes[^1];
                }
            }
        }

        internal int CreatedTimers => Volatile.Read(ref _created);

        internal int ActiveTimers
        {
            get
            {
                lock (_lock)
                {
                    return _timers.Count;
                }
            }
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                return _now;
            }
        }

        public override long GetTimestamp()
        {
            lock (_lock)
            {
                return _now.UtcTicks;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManagerTimer(this, callback, state);
            timer.Change(dueTime, period);
            lock (_lock)
            {
                _timers.Add(timer);
                _dueTimes.Add(dueTime);
                Interlocked.Increment(ref _created);
            }

            return timer;
        }

        internal void Advance(TimeSpan by)
        {
            List<(TimerCallback Callback, object? State)> due = new();
            lock (_lock)
            {
                _now = _now.Add(by);
                foreach (ManagerTimer timer in _timers)
                {
                    if (timer.TryFire(_now, out TimerCallback? callback, out object? state))
                    {
                        due.Add((callback!, state));
                    }
                }
            }

            foreach ((TimerCallback callback, object? state) in due)
            {
                callback(state);
            }
        }

        private sealed class ManagerTimer : ITimer
        {
            private readonly ManagerClock _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private DateTimeOffset? _due;
            private TimeSpan _period = Timeout.InfiniteTimeSpan;
            private bool _disposed;

            internal ManagerTimer(ManagerClock owner, TimerCallback callback, object? state)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_owner._lock)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    _period = period;
                    _due = dueTime == Timeout.InfiniteTimeSpan ? null : _owner._now.Add(dueTime);
                    return true;
                }
            }

            internal bool TryFire(DateTimeOffset now, out TimerCallback? callback, out object? state)
            {
                callback = null;
                state = null;
                if (_disposed || _due is not { } due || now < due)
                {
                    return false;
                }

                callback = _callback;
                state = _state;
                _due = _period > TimeSpan.Zero && _period != Timeout.InfiniteTimeSpan ? now + _period : null;
                return true;
            }

            public void Dispose()
            {
                lock (_owner._lock)
                {
                    _disposed = true;
                    _owner._timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
