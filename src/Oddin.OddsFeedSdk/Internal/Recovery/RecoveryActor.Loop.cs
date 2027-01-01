using System.Threading.Channels;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

internal sealed partial class RecoveryActor
{
    private void Run()
    {
        // whether the loop ran: a close that came before it finds nothing handled, and only ends the machine
        bool ran = false;
        try
        {
            // by difference only, as the monotonic clock is read
            long nextTick = _clock.MonoNanos();
            while (!_closed)
            {
                ran = true;
                Volatile.Write(ref _turnedAt, _clock.MonoNanos());
                Interlocked.Increment(ref _turns);
                _signal.Reset();
                bool worked = DrainEssential();
                worked |= DrainLesser(_control, false, _requestsPerTurn, BeforeRequestPoll);
                worked |= DrainLesser(_samples, true, _samplesPerTurn, BeforeSamplePoll);
                long now = _clock.MonoNanos();
                if (now - nextTick >= 0)
                {
                    // read before the drain counts what waits: whatever came by then is handled before the tick,
                    // so a stall, wherever in the turn, is never taken for the producer's silence
                    long at = _clock.MonoMillis();
                    DrainEssential();
                    if (!_closed)
                    {
                        // the drain leaves the alives of a closed actor, so the tick would take them for silence
                        Handle(new Fact.Tick(at));
                    }

                    nextTick = now + _tickNanos;
                    worked = true;
                }

                worked |= LookWaitingResets();

                if (!worked && Pending() == 0 && !_closed)
                {
                    WaitForSignal(now, nextTick);
                }
            }
        }
        catch (Exception e)
        {
            LogStopped(e);
            // after the log, so whoever learns of it finds the cause there; before the close below
            _endedBy = Describe(e);
        }
        finally
        {
            // however the loop ended: nothing posts to a queue nobody takes from
            Stop();
            try
            {
                if (ran)
                {
                    Finish();
                }
            }
            finally
            {
                try
                {
                    CloseMachine();
                }
                finally
                {
                    End();
                }
            }
        }
    }

    /// <summary>
    /// Takes the essential facts there are as it begins, and none that come meanwhile: a fact whose
    /// handling posts another would otherwise hold up the tick for ever.
    /// </summary>
    private bool DrainEssential()
    {
        bool taken = false;
        int count = _essential.Reader.Count;
        for (int i = 0; i < count && !_closed; i++)
        {
            if (!_essential.Reader.TryRead(out Fact? fact))
            {
                break;
            }

            Handle(fact, true);
            taken = true;
        }

        return taken;
    }

    /// <summary>
    /// Takes up to <paramref name="most"/> facts of a lesser queue, each handled after the essential facts there are
    /// once it is taken: nothing posted after an essential fact is handled before it, so a sample from a new channel
    /// cannot move a checkpoint before the loss of the old one is known. Whoever posted the essential fact and then
    /// this one put the essential fact in first, so once this one is taken, that one is there to see. An essential fact
    /// never ends the turn of the lesser ones: the tick would judge a session late by the samples left waiting.
    /// </summary>
    /// <param name="queue">The queue to take from.</param>
    /// <param name="sample">Whether the queue is the samples': one taken is held while the actor yields.</param>
    /// <param name="most">How many to take at most this turn.</param>
    /// <param name="beforePoll">A test's hook, run before the take.</param>
    private bool DrainLesser(Channel<Fact> queue, bool sample, int most, Action beforePoll)
    {
        bool took = false;
        for (int i = 0; i < most && !_closed; i++)
        {
            beforePoll();
            Fact? fact;
            if (sample && _setAside.Count > 0)
            {
                fact = _setAside.Dequeue();
                Volatile.Write(ref _setAsideCount, _setAside.Count);
            }
            else if (!queue.Reader.TryRead(out fact))
            {
                break;
            }

            took = true;
            if (sample)
            {
                // held while the actor yields: its session's closure among the essential facts reads it first
                _heldSample = fact;
            }

            DrainEssential();
            // one look at the close decides for the fact: handled here, or left in its slot for the close to read
            bool open = !_closed;
            if (sample)
            {
                fact = _heldSample;
                if (fact == null || !open)
                {
                    // read at a closure already; or taken as the close came, and read at the close, not handled
                    continue;
                }

                BeforeSampleHandled();
                _heldSample = null;
            }

            if (open)
            {
                Handle(fact);
            }
            else if (fact is Fact.RecoverEvent recover && recover.Reply is not null)
            {
                // taken from the queue the close drains: answered here instead
                Answer(recover.Reply, new EventRecoveryReply.Refused("the recovery actor is closed"));
            }
        }

        return took;
    }

    private void WaitForSignal(long now, long nextTick)
    {
        long remaining = nextTick - now;
        if (remaining < 1)
        {
            remaining = 1;
        }

        bool again;
        lock (_barrierLock)
        {
            if (_barrierRequested)
            {
                _barrierRequested = false;
                again = true;
            }
            else
            {
                _barrier?.TrySetResult();
                _barrier = null;
                again = false;
            }
        }

        if (again)
        {
            return;
        }

        WaitOnSignal(TimeSpan.FromMilliseconds(WaitMillis(remaining, _waitingResets.Count > 0)));
    }

    private void WaitOnSignal(TimeSpan wait)
    {
#pragma warning disable RS0030 // The one blocking wait: the time to the next tick, to the next look at a waiting reset, or to the end of the time to finish; whether the time is due is read from the feed's clock, and a test moves its clock and calls Wake().
        _signal.Wait(wait);
#pragma warning restore RS0030
    }

    /// <summary>
    /// How long the loop sleeps: to the next tick, or at most <see cref="ReopenPollMillis"/> while a
    /// reset waits for its channel to open again. Ticks are not moved by it.
    /// </summary>
    internal static long WaitMillis(long remainingNanos, bool resetWaiting)
    {
        long millis = Math.Max(1, remainingNanos / 1_000_000);
        return resetWaiting ? Math.Min(millis, ReopenPollMillis) : millis;
    }

    /// <summary>
    /// One fact, to the end, and the resume points it moved published, even those of a fact the
    /// machine failed on part way. A fact the machine fails on is counted, and the actor goes on: one
    /// bad fact must not end the recovery of every producer.
    /// </summary>
    internal void Handle(Fact fact) => Handle(fact, false);

    /// <summary>
    /// As above; an essential fact is followed, once the feed is closing, by a look at the lanes it made
    /// quiet, published with it before the next fact can close their session.
    /// </summary>
    internal void Handle(Fact fact, bool essential)
    {
        bool failed = false;
        try
        {
            BeforeHandle(fact);
            switch (fact)
            {
                case Fact.Opened opened:
                    _transports[opened.Info.Id()] = opened.Transport;
                    _machine.SessionOpened(opened.Info);
                    break;
                case Fact.Closed closed:
                    ForgetSession(closed.Session);
                    if (_machine.ClosingBegun())
                    {
                        // the feed closes its sessions once it is closing, while the actor still runs: a late
                        // sample of this one, held or queued, is read before its lanes go
                        ReadSamplesBeforeClosure(closed.Session);
                    }

                    _machine.SessionClosed(closed.Session);
                    break;
                case Fact.Start start:
                    _machine.Start(start.At);
                    break;
                case Fact.Alives alives:
                    HandOverAlives(alives.ProducerId, alives.Slot, _finishing);
                    break;
                case Fact.Processed processed:
                    _machine.Processed(
                        processed.Session,
                        processed.ProducerId,
                        processed.GeneratedAt,
                        processed.MarkAt,
                        processed.Taken,
                        processed.QueueEpoch,
                        processed.RequestId,
                        processed.Done);
                    break;
                case Fact.SessionAlive alive:
                    _machine.SessionAlive(
                        alive.Session,
                        alive.ProducerId,
                        alive.GeneratedAt,
                        alive.MarkAt,
                        alive.Taken,
                        alive.QueueEpoch,
                        alive.Subscribed);
                    break;
                case Fact.SnapshotComplete complete:
                    _completesQueued.TryRemove(complete, out _);
                    _machine.SnapshotComplete(
                        complete.Session, complete.ProducerId, complete.RequestId, complete.QueueEpoch);
                    break;
                case Fact.RecoveryDiscarded discarded:
                    _discardsQueued.TryRemove(discarded, out _);
                    _machine.RecoveryDiscarded(
                        discarded.Session, discarded.ProducerId, discarded.RequestId, discarded.EventRecovery);
                    break;
                case Fact.ChannelLost lost:
                    _machine.ChannelLost(lost.Session, lost.QueueEpoch);
                    break;
                case Fact.ChannelReopened reopened:
                    _machine.ChannelReopened(reopened.Session, reopened.QueueEpoch);
                    break;
                case Fact.Connection connection:
                    if (connection.Up)
                    {
                        _machine.ConnectionUp();
                    }
                    else
                    {
                        _machine.ConnectionDown();
                    }

                    break;
                case Fact.Answered answered:
                    _machine.Answered(answered.ProducerId, answered.RequestId, answered.Outcome, answered.At);
                    break;
                case Fact.EventAnswered answered:
                    _machine.EventAnswered(answered.RequestId, answered.Outcome);
                    break;
                case Fact.ResetDone reset:
                    _machine.ResetDone(reset.Session, reset.Number, reset.Replaced, reset.Ended, reset.QueueEpoch);
                    break;
                case Fact.RecoverEvent recover:
                    _machine.RecoverEvent(recover.ProducerId, recover.EventId, recover.Stateful, recover.Reply);
                    break;
                case Fact.StateChanged changed:
                    try
                    {
                        if (changed.Enabled)
                        {
                            _machine.ProducerEnabled(changed.ProducerId, changed.EnableEpoch, changed.At);
                        }
                        else
                        {
                            _machine.ProducerDisabled(changed.ProducerId, changed.EnableEpoch, changed.At);
                        }
                    }
                    finally
                    {
                        // alives that came after this change, whose slot's fact came before it and found it unheard;
                        // also when the machine failed part way, as it stores the change's epoch first: nothing else
                        // would hand them over
                        HandOverWaitingAlives(changed.ProducerId);
                    }

                    break;
                case Fact.Tick tick:
                    _machine.Tick(tick.At);
                    break;
                case Fact.Closing:
                    _machine.Closing();
                    break;
                default:
                    throw new UnhandledFactException(fact);
            }

            if (essential)
            {
                _machine.QuietLanesAtClose();
            }
        }
        catch (UnhandledFactException)
        {
            throw;
        }
        catch (Exception e)
        {
            failed = true;
            Failed(fact, e);
        }
        finally
        {
            // whatever the fact moved, even one that failed part way, the client reads it from the
            // producer at once
            PublishResumePoints(fact, failed);
        }
    }

    /// <summary>
    /// The producer's slot of alives to the machine, in the place of its own fact in the queue, unless they came after
    /// a change of the producer's state whose fact the machine has not handled yet: the slot then waits, and that fact
    /// hands it over once handled (<see cref="HandOverWaitingAlives"/>). So an alive is handled after the changes made
    /// before it, and after every fact queued before its slot's: the fact of a slot is queued after the alive that
    /// makes it, and a slot an alive after a disable and an enable starts again gets a fact of its own. The slot waits
    /// only when its alive came between a change and the post of its fact, and the change's fact, queued after, hands
    /// it over then. A fact whose slot was started again since finds a slot of another id, and leaves it to that
    /// slot's fact. A slot of alives that tell their offsets alone waits for nothing: the offsets do not depend on the
    /// client's state of the producer.
    /// </summary>
    /// <param name="producerId">The producer the alives are of.</param>
    /// <param name="slotId">The id of the slot the fact was queued for.</param>
    /// <param name="closing">
    /// The closing actor has handled every fact left: a slot that waits for a change posted after the
    /// close, which it will not hear of, is handed over as it stands, so an unsubscribed alive in it still takes
    /// the resume point back.
    /// </param>
    private void HandOverAlives(long producerId, long slotId, bool closing)
    {
        long heard = _machine.StateEpoch(producerId);
        HandOver(
            producerId,
            slot =>
            {
                if (slot.Id() != slotId)
                {
                    return false;
                }

                AliveSlot.Seen? first = slot.First();
                if (!closing
                    && first != null
                    && _producers.ArrivedAfterUnheardChange(producerId, first.EnableEpoch, heard))
                {
                    slot.Waits();
                    return false;
                }

                return true;
            });
    }

    /// <summary>
    /// The producer's slot of alives to the machine once the fact of a change of its state is handled, if
    /// the slot's own fact found it waiting for that change and no change since is still unheard. A slot
    /// whose fact is still queued is not taken here, ahead of what was queued before that fact: the fact
    /// hands it over in its place.
    /// </summary>
    private void HandOverWaitingAlives(long producerId)
    {
        long heard = _machine.StateEpoch(producerId);
        HandOver(
            producerId,
            slot =>
            {
                AliveSlot.Seen? first = slot.First();
                return slot.Waiting()
                       && (first == null
                           || !_producers.ArrivedAfterUnheardChange(producerId, first.EnableEpoch, heard));
            });
    }

    /// <summary>The producer's slot of alives to the machine, taken out of <see cref="_alives"/>, when <paramref name="take"/> says so.</summary>
    private void HandOver(long producerId, Func<AliveSlot, bool> take)
    {
        AliveSlot? taken = null;
        List<AliveSlot.Seen> earlier;
        lock (_alivesLock)
        {
            if (_alives.TryGetValue(producerId, out AliveSlot? slot))
            {
                // those a restart of the slot set aside, whichever fact comes first: the offsets the machine has
                // before it handles what was queued after the alives that told them
                earlier = slot.TakeEarlier();
                if (take(slot))
                {
                    taken = slot;
                    _alives.Remove(producerId);
                }
            }
            else
            {
                earlier = new List<AliveSlot.Seen>();
            }
        }

        foreach (AliveSlot.Seen alive in earlier)
        {
            _machine.OffsetSeen(producerId, alive.GeneratedAt, alive.Received);
        }

        if (taken == null)
        {
            return;
        }

        // every alive's offset before any of them can ask for a recovery: the window's start is
        // read by the earliest clock they show, not by the latest alive's alone
        foreach (AliveSlot.Seen alive in taken.All())
        {
            _machine.OffsetSeen(producerId, alive.GeneratedAt, alive.Received);
        }

        AliveSlot.Seen? first = taken.First();
        if (first != null)
        {
            _machine.ClockSeen(producerId, first.GeneratedAt, first.MarkAt, first.Received, first.EnableEpoch);
        }

        AliveSlot.Seen? lowest = taken.Lowest();
        if (lowest != null && !lowest.Equals(first))
        {
            _machine.ClockSeen(producerId, lowest.GeneratedAt, lowest.MarkAt, lowest.Received, lowest.EnableEpoch);
        }

        AliveSlot.Seen? held = taken.HeldUnsubscribed();
        if (held != null)
        {
            // from before the change, so before the alives that came after it
            _machine.Alive(
                producerId,
                held.GeneratedAt,
                held.MarkAt,
                held.Received,
                held.Subscribed,
                held.EnableEpoch);
        }

        foreach (AliveSlot.Seen alive in taken.InOrder())
        {
            _machine.Alive(
                producerId,
                alive.GeneratedAt,
                alive.MarkAt,
                alive.Received,
                alive.Subscribed,
                alive.EnableEpoch);
        }
    }

    /// <summary>A fact the machine failed on: counted, and logged in a thousand.</summary>
    private void Failed(object what, Exception e)
    {
        _counters.IncrementFactsFailed();
        long count = Interlocked.Increment(ref _factFailures);
        string text = what.ToString() ?? string.Empty;
        if (count == 1 || count % 1_000 == 0)
        {
            _log.FactFailed(text, count, e);
        }
        else
        {
            _log.FactFailedDebug(text, e);
        }
    }

    /// <summary>The points <paramref name="fact"/> moved published; a failure fails the fact, counted once.</summary>
    private void PublishResumePoints(object fact, bool counted)
    {
        try
        {
            _machine.PublishResumePoints();
        }
        catch (Exception e)
        {
            if (!counted)
            {
                _counters.IncrementFactsFailed();
            }

            long count = Interlocked.Increment(ref _publishFailures);
            string text = fact.ToString() ?? string.Empty;
            if (count == 1 || count % 1_000 == 0)
            {
                _log.PublishFailed(text, count, e);
            }
            else
            {
                _log.PublishFailedDebug(text, e);
            }
        }
    }
}
