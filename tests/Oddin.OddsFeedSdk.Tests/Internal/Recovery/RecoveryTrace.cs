using System.Globalization;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using ClockType = Oddin.OddsFeedSdk.Internal.Clock.FeedClock;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>One recovery scenario with its own outbox, events and clock, writing every output as a trace.</summary>
internal sealed class RecoveryTrace : IOutbox, IRecoveryEvents
{
    private static readonly long[] BothProducers = { Harness.Pre, Harness.Live };

    private readonly HarnessClock _clock = new(false);
    private readonly ClockType _feedClock;
    private readonly RecoveryCounters _counters = new();
    private readonly TraceRecorder _recorder;
    private readonly List<int> _sessions = new();
    private readonly CapturingLogger _log = new();
    private readonly RecoveryMachine _machine;

    internal RecoveryTrace()
    {
        _feedClock = ClockType.Following(_clock);
        var producers = new ProducersType(Harness.List(4320), _clock);
        var statuses = new EventRecoveryStatuses(_feedClock, _counters, new RecoveryLog(_log));
        _recorder = new TraceRecorder(_clock);
        _machine = new RecoveryMachine(
            producers,
            Harness.Settings(),
            this,
            this,
            _feedClock,
            _counters,
            statuses,
            new Random(42),
            new RecoveryLog(_log));
        producers.Listen((id, enabled) =>
        {
            var at = _feedClock.Stamp();
            return () =>
            {
                if (enabled)
                {
                    _machine.ProducerEnabled(id, producers.EnableEpoch(id), at);
                }
                else
                {
                    _machine.ProducerDisabled(id, producers.EnableEpoch(id), at);
                }
            };
        });
    }

    internal RecoveryMachine Machine => _machine;

    public long LastSuccessAt => 0;

    public void CheckCredentials()
    {
    }

    public bool Request(IOutbox.Call call)
    {
        _recorder.Request(call);
        return true;
    }

    public void Cancel(long requestId) => _recorder.Cancel(requestId);

    public void Reset(int session, long number) => _recorder.Reset(session, number);

    public void Reply(TaskCompletionSource<EventRecoveryReply> reply, EventRecoveryReply answer)
        => _recorder.Reply(answer is EventRecoveryReply.Accepted accepted ? accepted.RequestId : null);

    public void ProducerStatus(ProducerStatusChange change) => _recorder.ProducerStatus(change);

    public void ProducerCause(ProducerStatusChange change) => _recorder.ProducerCause(change);

    public void EventRecoveryCompleted(long producerId, URN eventId, long requestId)
        => _recorder.EventRecoveryCompleted(producerId, eventId, requestId);

    public int UndeliveredCompletions() => 0;

    public void SafetyNetReset(int session, long producerId, long ageMillis)
        => _recorder.SafetyNetReset(session, producerId, ageMillis);

    public void SafetyNetRequestFailed(int session, long producerId, string reason)
        => _recorder.SafetyNetRequestFailed(session, producerId, reason);

    public void Lagging(int session, bool lagging) => _recorder.Lagging(session, lagging);

    internal void Step(string title, Action body) => _recorder.Step(title, body);

    internal void Open(int session, MessageInterest interest)
    {
        _sessions.Add(session);
        _machine.SessionOpened(new SessionInfo(session, interest, true));
    }

    internal void Alive(long producer)
        => _machine.Alive(producer, _clock.GetUtcNow().ToUnixTimeMilliseconds(), _feedClock.Stamp(), true);

    internal void SessionAlive(int session, long producer)
        => _machine.SessionAlive(
            session, producer, _clock.GetUtcNow().ToUnixTimeMilliseconds(), _feedClock.Stamp(), true);

    internal void Accept(IOutbox.Call call)
        => _machine.Answered(call.ProducerId, call.RequestId, new RequestOutcome.Accepted(null), _feedClock.MonoMillis());

    internal void SnapshotComplete(int session, long producer, long requestId)
        => _machine.SnapshotComplete(session, producer, requestId);

    internal void RunWithAlives(int seconds)
    {
        for (var second = 1; second <= seconds; second++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            if (((_clock.GetUtcNow() - Harness.StartAt).Ticks / TimeSpan.TicksPerSecond) % 10 == 0)
            {
                foreach (var producer in BothProducers)
                {
                    Alive(producer);
                    foreach (var session in _sessions)
                    {
                        SessionAlive(session, producer);
                    }
                }
            }

            _machine.Tick();
        }
    }

    internal void RunWithoutAlives(int seconds)
    {
        for (var second = 0; second < seconds; second++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            _machine.Tick();
        }
    }

    internal IOutbox.Call.Snapshot LastSnapshot(long producer)
    {
        IOutbox.Call.Snapshot? last = null;
        foreach (var call in _recorder.Calls)
        {
            if (call is IOutbox.Call.Snapshot snapshot && snapshot.ProducerId == producer)
            {
                last = snapshot;
            }
        }

        if (last is null)
        {
            throw new InvalidOperationException(string.Create(
                CultureInfo.InvariantCulture,
                $"no recovery of producer {producer} was asked for"));
        }

        return last;
    }

    internal string Render(string scenario, string commit) => _recorder.Render(scenario, commit, _counters);

    internal static string OpenAndFirstRecovery(string commit)
    {
        var trace = new RecoveryTrace();
        trace.Step("two sessions open", () =>
        {
            trace.Open(1, MessageInterest.AllMessages);
            trace.Open(2, MessageInterest.LiveMessagesOnly);
        });
        trace.Step("start and connection up", () =>
        {
            trace.Machine.Start();
            trace.Machine.ConnectionUp();
        });
        trace.Step("alive of producer 1", () => trace.Alive(Harness.Pre));
        trace.Step("alive of producer 2", () => trace.Alive(Harness.Live));
        trace.Step("both requests accepted", () =>
        {
            trace.Accept(trace.LastSnapshot(Harness.Pre));
            trace.Accept(trace.LastSnapshot(Harness.Live));
        });
        trace.Step("snapshot complete of producer 1 in session 1", () =>
            trace.SnapshotComplete(1, Harness.Pre, trace.LastSnapshot(Harness.Pre).RequestId));
        trace.Step("snapshot complete of producer 2 in session 1", () =>
            trace.SnapshotComplete(1, Harness.Live, trace.LastSnapshot(Harness.Live).RequestId));
        trace.Step("snapshot complete of producer 2 in session 2", () =>
            trace.SnapshotComplete(2, Harness.Live, trace.LastSnapshot(Harness.Live).RequestId));
        trace.Step("thirty seconds with alives", () => trace.RunWithAlives(30));
        return trace.Render("open-and-first-recovery", commit);
    }

    internal static string LostSnapshotComplete(string commit)
    {
        var trace = new RecoveryTrace();
        trace.Step("one session open and connected", () =>
        {
            trace.Open(1, MessageInterest.AllMessages);
            trace.Machine.Start();
            trace.Machine.ConnectionUp();
        });
        trace.Step("alives of both producers", () =>
        {
            trace.Alive(Harness.Pre);
            trace.Alive(Harness.Live);
        });
        trace.Step("both requests accepted", () =>
        {
            trace.Accept(trace.LastSnapshot(Harness.Pre));
            trace.Accept(trace.LastSnapshot(Harness.Live));
        });
        var firstLiveRequest = trace.LastSnapshot(Harness.Live).RequestId;
        trace.Step("snapshot complete of producer 1", () =>
            trace.SnapshotComplete(1, Harness.Pre, trace.LastSnapshot(Harness.Pre).RequestId));
        trace.Step("four minutes with alives", () => trace.RunWithAlives(240));
        trace.Step("two more minutes with alives", () => trace.RunWithAlives(120));
        trace.Step("the new request accepted", () =>
            trace.Accept(trace.LastSnapshot(Harness.Live)));
        trace.Step("late snapshot complete of the first request", () =>
            trace.SnapshotComplete(1, Harness.Live, firstLiveRequest));
        trace.Step("snapshot complete of the new request", () =>
            trace.SnapshotComplete(1, Harness.Live, trace.LastSnapshot(Harness.Live).RequestId));
        trace.Step("thirty seconds with alives", () => trace.RunWithAlives(30));
        return trace.Render("lost-snapshot-complete", commit);
    }

    internal static string ConnectionLoss(string commit)
    {
        var trace = new RecoveryTrace();
        trace.Step("both producers up", () =>
        {
            trace.Open(1, MessageInterest.AllMessages);
            trace.Machine.Start();
            trace.Machine.ConnectionUp();
            trace.Alive(Harness.Pre);
            trace.Alive(Harness.Live);
            trace.Accept(trace.LastSnapshot(Harness.Pre));
            trace.Accept(trace.LastSnapshot(Harness.Live));
            trace.SnapshotComplete(1, Harness.Pre, trace.LastSnapshot(Harness.Pre).RequestId);
            trace.SnapshotComplete(1, Harness.Live, trace.LastSnapshot(Harness.Live).RequestId);
        });
        trace.Step("thirty seconds with alives", () => trace.RunWithAlives(30));
        trace.Step("connection down", () => trace.Machine.ConnectionDown());
        trace.Step("five seconds without a connection", () => trace.RunWithoutAlives(5));
        trace.Step("connection up", () => trace.Machine.ConnectionUp());
        trace.Step("alives of both producers", () =>
        {
            trace.Alive(Harness.Pre);
            trace.Alive(Harness.Live);
        });
        trace.Step("both new requests accepted", () =>
        {
            trace.Accept(trace.LastSnapshot(Harness.Pre));
            trace.Accept(trace.LastSnapshot(Harness.Live));
        });
        trace.Step("snapshot complete of producer 1", () =>
            trace.SnapshotComplete(1, Harness.Pre, trace.LastSnapshot(Harness.Pre).RequestId));
        trace.Step("snapshot complete of producer 2", () =>
            trace.SnapshotComplete(1, Harness.Live, trace.LastSnapshot(Harness.Live).RequestId));
        trace.Step("thirty seconds with alives", () => trace.RunWithAlives(30));
        return trace.Render("connection-loss", commit);
    }
}
