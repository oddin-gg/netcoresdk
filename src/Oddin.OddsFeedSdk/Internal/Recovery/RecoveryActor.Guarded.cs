using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

internal sealed partial class RecoveryActor
{
    /// <summary>
    /// The events, kept from breaking the machine: one that throws is logged, and the transition it
    /// came from finishes.
    /// </summary>
    internal sealed class Guarded : IRecoveryEvents
    {
        private readonly IRecoveryEvents _events;
        private readonly RecoveryActorLog _log;
        private long _failures;

        internal Guarded(IRecoveryEvents events, RecoveryActorLog log)
        {
            _events = events;
            _log = log;
        }

        public void ProducerStatus(ProducerStatusChange change)
            => Guard("producerStatus", () => _events.ProducerStatus(change));

        public void ProducerCause(ProducerStatusChange change)
            => Guard("producerCause", () => _events.ProducerCause(change));

        public void EventRecoveryCompleted(long producerId, URN eventId, long requestId)
            => Guard("eventRecoveryCompleted", () => _events.EventRecoveryCompleted(producerId, eventId, requestId));

        public int UndeliveredCompletions()
        {
            try
            {
                return _events.UndeliveredCompletions();
            }
            catch (Exception e)
            {
                _log.UndeliveredFailed(e);
                return 0;
            }
        }

        public void SafetyNetReset(int session, long producerId, long ageMillis)
            => Guard("safetyNetReset", () => _events.SafetyNetReset(session, producerId, ageMillis));

        public void SafetyNetRequestFailed(int session, long producerId, string reason)
            => Guard("safetyNetRequestFailed", () => _events.SafetyNetRequestFailed(session, producerId, reason));

        public void Lagging(int session, bool lagging)
            => Guard("lagging", () => _events.Lagging(session, lagging));

        private void Guard(string eventName, Action tell)
        {
            try
            {
                tell();
            }
            catch (Exception e)
            {
                long count = Interlocked.Increment(ref _failures);
                if (count == 1 || count % 1_000 == 0)
                {
                    _log.ListenerFailed(eventName, count, e);
                }
                else
                {
                    _log.ListenerFailedDebug(eventName, e);
                }
            }
        }
    }
}
