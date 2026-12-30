using System.Globalization;
using System.Text;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Managers.Recovery;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>Writes the recovery trace in the fixed text format, one line per outbox call and event.</summary>
internal sealed class TraceRecorder
{
    private readonly HarnessClock _clock;
    private readonly long _startMillis;
    private readonly Dictionary<long, int> _requestNumbers = new();
    private readonly List<TraceStep> _steps = new();
    private List<string>? _output;

    internal TraceRecorder(HarnessClock clock)
    {
        _clock = clock;
        _startMillis = Harness.StartAt.ToUnixTimeMilliseconds();
    }

    internal List<IOutbox.Call> Calls { get; } = new();

    internal void Step(string title, Action body)
    {
        _output = new List<string>();
        body();
        _steps.Add(new TraceStep(title, _output));
        _output = null;
    }

    internal void Request(IOutbox.Call call)
    {
        Calls.Add(call);
        switch (call)
        {
            case IOutbox.Call.Snapshot snapshot:
                var after = snapshot.After is null
                    ? "none"
                    : snapshot.After.Value.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
                Emit(string.Create(
                    CultureInfo.InvariantCulture,
                    $"request snapshot #{Number(snapshot.RequestId)} producer={snapshot.ProducerId} name={snapshot.Producer} after={after}"));
                break;
            case IOutbox.Call.Event eventCall:
                Emit(string.Create(
                    CultureInfo.InvariantCulture,
                    $"request event #{Number(eventCall.RequestId)} producer={eventCall.ProducerId} name={eventCall.Producer} event={eventCall.EventId} stateful={Bool(eventCall.Stateful)}"));
                break;
        }
    }

    internal void Cancel(long requestId)
        => Emit(string.Create(CultureInfo.InvariantCulture, $"cancel #{Number(requestId)}"));

    internal void Reset(int session, long number)
        => Emit(string.Create(CultureInfo.InvariantCulture, $"reset session={session} number={number}"));

    internal void Reply(long? requestId)
        => Emit(requestId is null
            ? "reply none"
            : string.Create(CultureInfo.InvariantCulture, $"reply #{Number(requestId.Value)}"));

    internal void Fail() => Emit("fail");

    internal void ProducerStatus(ProducerStatusChange change) => Emit(StatusLine("status", change));

    internal void ProducerCause(ProducerStatusChange change) => Emit(StatusLine("cause", change));

    internal void EventRecoveryCompleted(long producerId, URN eventId, long requestId)
        => Emit(string.Create(
            CultureInfo.InvariantCulture,
            $"event-completed producer={producerId} event={eventId} #{Number(requestId)}"));

    internal void SafetyNetReset(int session, long producerId, long ageMillis)
        => Emit(string.Create(
            CultureInfo.InvariantCulture,
            $"net-reset session={session} producer={producerId} age={ageMillis}"));

    internal void SafetyNetRequestFailed(int session, long producerId, string reason)
        => Emit(string.Create(
            CultureInfo.InvariantCulture,
            $"net-failed session={session} producer={producerId} reason={reason}"));

    internal void Lagging(int session, bool lagging)
        => Emit(string.Create(
            CultureInfo.InvariantCulture,
            $"lagging session={session} value={Bool(lagging)}"));

    internal static int UndeliveredCompletions() => 0;

    internal int Number(long requestId)
    {
        if (_requestNumbers.TryGetValue(requestId, out var existing))
        {
            return existing;
        }

        var next = _requestNumbers.Count + 1;
        _requestNumbers[requestId] = next;
        return next;
    }

    internal string Render(string scenario, string commit, RecoveryCounters counters)
    {
        var text = new StringBuilder();
        text.Append("# commit ").Append(commit).Append('\n');
        text.Append("# scenario ").Append(scenario).Append('\n');
        foreach (var step in _steps)
        {
            text.Append("== ").Append(step.Title).Append('\n');
            foreach (var line in step.Lines)
            {
                text.Append(line).Append('\n');
            }
        }

        text.Append("== counters\n");
        AppendCounter(text, "requested", counters.Requested());
        AppendCounter(text, "reissued", counters.Reissued());
        AppendCounter(text, "failed", counters.Failed());
        AppendCounter(text, "timed-out", counters.TimedOut());
        AppendCounter(text, "abandoned", counters.Abandoned());
        AppendCounter(text, "completed", counters.Completed());
        AppendCounter(text, "unknown-completions", counters.UnknownCompletions());
        AppendCounter(text, "unknown-producers", counters.UnknownProducers());
        AppendCounter(text, "event-requested", counters.EventRequested());
        AppendCounter(text, "event-refused", counters.EventRefused());
        AppendCounter(text, "event-expired", counters.EventExpired());
        AppendCounter(text, "event-abandoned", counters.EventAbandoned());
        AppendCounter(text, "event-caller-gone", counters.EventCallerGone());
        AppendCounter(text, "event-statuses-dropped", counters.EventStatusesDropped());
        AppendCounter(text, "resets", counters.Resets());
        AppendCounter(text, "reset-dropped", counters.ResetDropped());
        AppendCounter(text, "reset-requests-failed", counters.ResetRequestsFailed());
        AppendCounter(text, "facts-dropped", counters.FactsDropped());
        AppendCounter(text, "facts-failed", counters.FactsFailed());
        return text.ToString();
    }

    private static void AppendCounter(StringBuilder text, string name, long value)
        => text.Append(name).Append(' ').Append(value.ToString(CultureInfo.InvariantCulture)).Append('\n');

    private static string StatusLine(string kind, ProducerStatusChange change)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{kind} producer={change.ProducerId} down={Bool(change.Down)} delayed={Bool(change.Delayed)} cause={Kebab(change.Cause.ToString())} reason={ReasonName(change.Reason())} at={change.Timestamp}");

    private static string Bool(bool value) => value ? "true" : "false";

    private static string Kebab(string name)
    {
        var text = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0)
                {
                    text.Append('-');
                }

                text.Append(char.ToLowerInvariant(c));
            }
            else
            {
                text.Append(c);
            }
        }

        return text.ToString();
    }

    private static string ReasonName(ProducerStatusReason reason) => reason switch
    {
        ProducerStatusReason.DownAliveIntervalViolation => "alive-interval-violation",
        ProducerStatusReason.DownProcessingQueueDelayViolation => "processing-queue-delay-violation",
        ProducerStatusReason.DownOther => "other",
        ProducerStatusReason.UpFirstRecoveryCompleted => "first-recovery-completed",
        ProducerStatusReason.UpProcessingQueueDelayStabilized => "processing-queue-delay-stabilized",
        ProducerStatusReason.UpReturnedFromInactivity => "returned-from-inactivity",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null)
    };

    private void Emit(string line)
    {
        if (_output is null)
        {
            throw new InvalidOperationException("output outside a step: " + line);
        }

        var elapsed = _clock.GetUtcNow().ToUnixTimeMilliseconds() - _startMillis;
        _output.Add(string.Create(CultureInfo.InvariantCulture, $"+{elapsed} {line}"));
    }

    private sealed record TraceStep(string Title, List<string> Lines);
}
