using System.Threading.Channels;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

internal sealed partial class RecoveryActor
{
    private void Run()
    {
        try
        {
            // by difference only, as the monotonic clock is read
            long nextTick = _clock.MonoNanos();
            while (!_closed)
            {
                Volatile.Write(ref _turnedAt, _clock.MonoNanos());
                Interlocked.Increment(ref _turns);
                _signal.Reset();
                bool worked = DrainEssential();
                if (_held != null)
                {
                    Fact held = _held;
                    _held = null;
                    if (_closed)
                    {
                        if (held is Fact.RecoverEvent recover && recover.Reply is not null)
                        {
                            Answer(recover.Reply, null);
                        }
                    }
                    else
                    {
                        Handle(held);
                    }

                    worked = true;
                }

                worked |= DrainLesser(_control, _requestsPerTurn, BeforeRequestPoll);
                worked |= DrainLesser(_samples, _samplesPerTurn, BeforeSamplePoll);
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
            Finish();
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

            Handle(fact);
            taken = true;
        }

        return taken;
    }

    /// <summary>
    /// Takes up to <paramref name="most"/> facts of a lesser queue, yielding to the essential facts:
    /// nothing posted after an essential fact is handled before it, so a sample from a new channel
    /// cannot move a checkpoint before the loss of the old one is known. The essential queue is looked
    /// at after a fact is taken, not only before: whoever posted the essential fact and then this one
    /// put the essential fact in first, so once this one is taken, that one is there to see.
    /// </summary>
    /// <param name="queue">The queue to take from.</param>
    /// <param name="most">How many to take at most this turn.</param>
    /// <param name="beforePoll">A test's hook, run between the look at the essential queue and the take.</param>
    private bool DrainLesser(Channel<Fact> queue, int most, Action beforePoll)
    {
        bool took = false;
        for (int i = 0; i < most && !_closed; i++)
        {
            if (EssentialWaiting())
            {
                break;
            }

            beforePoll();
            if (!queue.Reader.TryRead(out Fact? fact))
            {
                break;
            }

            took = true;
            if (_closed)
            {
                if (fact is Fact.RecoverEvent recover && recover.Reply is not null)
                {
                    // taken from the queue the close drains: answered here instead
                    Answer(recover.Reply, null);
                }

                break;
            }

            if (EssentialWaiting())
            {
                // held while the actor yields: handled right after the essential facts it came behind
                _held = fact;
                break;
            }

            Handle(fact);
        }

        return took;
    }

    private bool EssentialWaiting() => _essential.Reader.TryPeek(out _);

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

        long millis = Math.Max(1, remaining / 1_000_000);
#pragma warning disable RS0030 // The one blocking wait: the time to the next tick; whether the tick is due is read from the TimeProvider, and a test moves its clock and calls Wake().
        _signal.Wait(TimeSpan.FromMilliseconds(millis));
#pragma warning restore RS0030
    }

    /// <summary>
    /// One fact, to the end, and the resume points it moved published, even those of a fact the
    /// machine failed on part way. A fact the machine fails on is counted, and the actor goes on: one
    /// bad fact must not end the recovery of every producer.
    /// </summary>
    internal void Handle(Fact fact)
    {
        bool failed = false;
        try
        {
            BeforeHandle(fact);
            switch (fact)
            {
                case Fact.Opened opened:
                    // later (recovery-6): keep the session's transport for the safety net's resets
                    _machine.SessionOpened(opened.Info);
                    break;
                case Fact.Closed closed:
                    // later (recovery-6): forget the session's transport
                    // later (recovery-8): read the session's samples before its closure once the feed is closing
                    _machine.SessionClosed(closed.Session);
                    break;
                case Fact.Start start:
                    _machine.Start(start.At);
                    break;
                case Fact.Alives alives:
                    HandOverAlives(alives.ProducerId, alives.Slot, false);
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
                case Fact.ResetDone reset:
                    _machine.ResetDone(reset.Session, reset.Number, reset.Replaced, reset.Ended, reset.QueueEpoch);
                    break;
                case Fact.RecoverEvent recover:
                    try
                    {
                        _machine.RecoverEvent(recover.ProducerId, recover.EventId, recover.Stateful, recover.Reply);
                    }
                    catch (NotImplementedException)
                    {
                        // later (recovery-7): the machine answers event recoveries
                        if (recover.Reply is not null)
                        {
                            Answer(recover.Reply, null);
                        }

                        throw;
                    }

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

            // later (recovery-8): quietLanesAtClose after an essential fact once the feed is closing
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
