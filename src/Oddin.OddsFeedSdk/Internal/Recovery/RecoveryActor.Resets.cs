using Oddin.OddsFeedSdk.Internal.Amqp;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

internal sealed partial class RecoveryActor
{
    /// <summary>The sessions' channels, for the safety net's resets; the actor's thread only.</summary>
    private readonly Dictionary<int, ISessionTransport> _transports = new();

    /// <summary>The resets waiting for their session's channel to open again; the actor's thread only.</summary>
    private readonly List<WaitingReset> _waitingResets = new();

    /// <summary>The looks at a waiting reset that threw, one line each in a thousand; the rest are debug.</summary>
    private long _resetLookFailures;

    /// <summary>A reset the safety net ordered, waiting for the session's channel to open again.</summary>
    private sealed class WaitingReset
    {
        internal WaitingReset(
            int session, long number, ISessionTransport transport, long epochBefore, long droppedBefore)
        {
            Session = session;
            Number = number;
            Transport = transport;
            EpochBefore = epochBefore;
            DroppedBefore = droppedBefore;
        }

        internal int Session { get; }

        internal long Number { get; }

        internal ISessionTransport Transport { get; }

        internal long EpochBefore { get; }

        internal long DroppedBefore { get; }

        /// <summary>Whether the growth of the transport's dropped count has been added to the counters.</summary>
        internal bool DroppedCounted { get; set; }
    }

    /// <summary>Forgets a session's channel and drops its waiting reset, as the session closes.</summary>
    private void ForgetSession(int session)
    {
        _transports.Remove(session);
        _waitingResets.RemoveAll(reset => reset.Session == session);
    }

    /// <summary>
    /// Looks at every waiting reset once: reports one whose channel was not replaced or is open again,
    /// and counts the dropped messages of one whose epoch moved. True when the look found something new,
    /// so the loop does not spin on a reset that is still waiting.
    /// </summary>
    private bool LookWaitingResets()
    {
        if (_waitingResets.Count == 0)
        {
            return false;
        }

        bool worked = false;
        for (int i = _waitingResets.Count - 1; i >= 0; i--)
        {
            WaitingReset reset = _waitingResets[i];
            try
            {
                long epoch = reset.Transport.Epoch();
                if (epoch == reset.EpochBefore)
                {
                    _waitingResets.RemoveAt(i);
                    PostEssential(new Fact.ResetDone(
                        reset.Session, reset.Number, false, reset.EpochBefore, reset.EpochBefore));
                    worked = true;
                    continue;
                }

                if (!reset.DroppedCounted)
                {
                    long dropped = reset.Transport.Dropped();
                    _counters.AddResetDropped(dropped - reset.DroppedBefore);
                    reset.DroppedCounted = true;
                    worked = true;
                }

                if (!reset.Transport.IsOpen())
                {
                    continue;
                }

                // read once the channel is open: a channel that failed to open may have moved the epoch again
                long openEpoch = reset.Transport.Epoch();
                _waitingResets.RemoveAt(i);
                PostEssential(new Fact.ResetDone(
                    reset.Session, reset.Number, true, reset.EpochBefore, openEpoch));
                worked = true;
            }
            catch (Exception e)
            {
                ResetLookFailed(reset.Session, e);
            }
        }

        return worked;
    }

    /// <summary>A look at a waiting reset that threw: logged, and tried again on the next turn.</summary>
    private void ResetLookFailed(int session, Exception e)
    {
        long count = Interlocked.Increment(ref _resetLookFailures);
        if (count == 1 || count % 1_000 == 0)
        {
            _log.ResetLookFailed(session, count, e);
        }
        else
        {
            _log.ResetLookFailedDebug(session, e);
        }
    }
}
