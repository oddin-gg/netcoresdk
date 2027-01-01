using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

internal sealed partial class RecoveryActor
{
    /// <summary>
    /// Stops the actor. The essential facts already queued are handled first, so the resume points
    /// are published as they stand; an event request still queued for the actor at its final close
    /// gets a refusal (the actor can still take a queued one after the shutdown began), as does a
    /// caller still waiting for an event recovery's API answer or a session's channel whose reply the
    /// actor has not assigned by then, while a reply it assigned, an HTTP success handled during
    /// shutdown among them, can still return its request id, even after the actor closed; an event
    /// recovery still pending at the end ends failed; facts posted from now on are dropped.
    /// </summary>
    /// <remarks>
    /// Never started, the machine is closed here, and no start runs it later. Started, its thread
    /// closes it as it ends, and this waits for that, also when the close came between the start and
    /// the thread's own start: the thread then ends at once and closes it.
    /// </remarks>
    internal Task<bool> Close() => Close(_clock.MonoNanos() + Nanos(CloseWait));

    /// <summary>
    /// <see cref="Close()"/> within <paramref name="deadline"/>, on the feed's monotonic clock: the
    /// feed's one shutdown deadline, which its sessions have had their share of. The facts queued are
    /// handled until then at most; those left take the points back, as when their time is up. It waits
    /// <see cref="CloseFloor"/> at least, even past the deadline, for the thread to end, so the
    /// published points are final when it returns true: past the deadline the thread only takes them back
    /// and closes the machine. When it returns false with the thread still held, the thread takes them back
    /// once it is let go.
    /// </summary>
    /// <returns>Whether the actor has ended and its calls and replies have ended.</returns>
    internal async Task<bool> Close(long deadline)
    {
        // read by the thread once it sees the close
        long now = _clock.MonoNanos();
        long floorEnd = now + Nanos(CloseFloor);
        long waitEnd = deadline - floorEnd >= 0 ? deadline : floorEnd;
        long marginStart = waitEnd - Nanos(FinishMargin);
        long handleUntil = deadline - marginStart <= 0 ? deadline : marginStart;
        Interlocked.CompareExchange(ref _handleUntil, handleUntil, NoDeadline);
        Stop();
        if (Interlocked.Exchange(ref _lifecycle, LifecycleClosed) == LifecycleNew)
        {
            CloseMachine();
            End();
        }

        return await WaitClosed(waitEnd).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits for the loop and every tracked task to end, by the feed's wall clock, until
    /// <paramref name="waitEnd"/>; false and one warning when the time is up.
    /// </summary>
    private async Task<bool> WaitClosed(long waitEnd)
    {
        Task closed = _closeTcs.Task;
        if (closed.IsCompleted)
        {
            return true;
        }

        long remaining = waitEnd - _clock.MonoNanos();
        if (remaining <= 0)
        {
            return TimedOut();
        }

        long ticks = Math.Max(1, remaining / 100);
        TimeSpan timeout = TimeSpan.FromTicks(ticks);
        TimeSpan max = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        if (timeout > max)
        {
            timeout = max;
        }

        var timedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (ITimer timer = _clock.Wall().CreateTimer(
            static state => ((TaskCompletionSource)state!).TrySetResult(),
            timedOut,
            timeout,
            Timeout.InfiniteTimeSpan))
        {
            Task first = await Task.WhenAny(closed, timedOut.Task).ConfigureAwait(false);
            if (first == closed || closed.IsCompleted)
            {
                return true;
            }

            return TimedOut();
        }
    }

    /// <summary>The close gave up waiting: one warning, and the pending statuses abandoned when the loop has not ended.</summary>
    private bool TimedOut()
    {
        bool loopEnded;
        int tasks;
        lock (_tasksLock)
        {
            loopEnded = _loopEnded;
            tasks = _tasks.Count;
        }

        if (!loopEnded)
        {
            // it may never end the recoveries in flight: they read as failed, as the close promises, before the
            // client's logger runs
            _statuses.Abandon();
            _log.ActorDidNotStop();
        }
        else
        {
            _log.ActorEndedTasksLeft(tasks);
        }

        return false;
    }

    /// <summary>
    /// The actor's end, on its thread, once its loop has run: a close() that waits for this thread finds what is
    /// queued handled before it returns, never after. The machine is told the feed is closing, and keeps where each
    /// lane that has turned quiet was late from (<see cref="RecoveryMachine.Closing"/>). The samples the actor holds - the
    /// one it took off the queue as the close came, those set aside and those still queued - are read for a late one,
    /// which takes a point back without moving any forward (<see cref="ReadSamplesAtClose"/>): before the essential
    /// facts, since a session's closure among them takes its lane. Then the essential facts queued when the close came
    /// are handled (<see cref="FinishEssential"/>), each followed by a look at the lanes it made quiet.
    /// <para>
    /// Every way out passes those looks:
    /// </para>
    /// <list type="bullet">
    /// <item><description>every fact handled: the last look follows the last fact, and none follows the close;</description></item>
    /// <item><description>the time up part way: each fact handled was followed by its look, and those left take the points back (<see cref="TakeBack"/>);</description></item>
    /// <item><description>the time up before the first, or a post still under way at the deadline: the look as the close began is the one, and every fact queued is left;</description></item>
    /// <item><description>a fact or a step the machine fails on: counted and logged, and the close goes on with the next;</description></item>
    /// <item><description>the loop ended by a failure: the same, as the close.</description></item>
    /// </list>
    /// <para>
    /// A loss whose post was still under way at the deadline is not in the queue, and takes nothing back beyond
    /// the last subscribed alive. Without a run of the loop - closed before it, or never started - nothing was handled,
    /// and <see cref="CloseMachine"/> alone ends the machine.
    /// </para>
    /// </summary>
    private void Finish()
    {
        AtClose("the closing at the close", () => Handle(new Fact.Closing()));
        AtClose("the samples read at the close", ReadSamplesAtClose);
        bool handled = false;
        try
        {
            handled = FinishEssential();
        }
        catch (Exception e)
        {
            Failed("the essential facts at the close", e);
        }

        if (!handled)
        {
            TakeBack();
        }
    }

    /// <summary>
    /// On the actor's thread as it ends, with the machine told the feed is closing: the essential
    /// facts queued when the close came are handled, and the resume points they move published - a
    /// session's close among them moves none forward. One of them can open a gap - an unsubscribed
    /// alive, say - that takes the point back, and a client reads the point at shutdown to resume
    /// from. Each is followed by a look at the lanes it made quiet, published before the next can close
    /// their session. Within <see cref="FinishWait"/>, and the close's deadline; nothing goes out to the workers any more, and nothing posted
    /// after the close is taken, since posting is refused once closed. The samples are not handled, which
    /// could move a point forward; <see cref="ReadSamplesAtClose"/> reads them for one that takes it back.
    /// <para>
    /// It first waits for the essential posts under way to be queued: a fact posted before the
    /// close is then in the queue, and every later one has seen the close.
    /// </para>
    /// </summary>
    /// <returns>
    /// Whether every one was handled, a post under way included; when not, the machine takes
    /// the points back to where those left could have taken them, at the furthest.
    /// </returns>
    private bool FinishEssential()
    {
        long deadline = _clock.MonoNanos() + Volatile.Read(ref _finishWaitNanos);
        long until = Volatile.Read(ref _handleUntil);
        if (until != NoDeadline && until - deadline < 0)
        {
            deadline = until;
        }

        // an essential fact posted before the close is queued once none is counted; one still
        // counted when the time is up is one this cannot handle
        while (Volatile.Read(ref _posting) > 0)
        {
            _postsAwaited.TrySetResult();
            _signal.Reset();
            if (Volatile.Read(ref _posting) == 0)
            {
                break;
            }

            long now = _clock.MonoNanos();
            if (now - deadline >= 0)
            {
                return false;
            }

            long left = deadline - now;
            WaitOnSignal(TimeSpan.FromTicks(Math.Max(1, left / 100)));
        }

        while (_clock.MonoNanos() - deadline < 0 && _essential.Reader.TryRead(out Fact? fact))
        {
            AtClose(fact, () => Handle(fact, true));
        }

        if (_essential.Reader.Count > 0)
        {
            return false;
        }

        // a slot that still waits waits for a change posted after the close, which the actor will not hear of. No
        // look at the quiet lanes follows: the machine has not heard the producer's state as it is now, and the look
        // passes over a producer not enabled as heard (RecoveryMachine.QuietLanesAtClose)
        _finishing = true;
        var slots = new List<(long ProducerId, long SlotId)>();
        lock (_alivesLock)
        {
            foreach (var entry in _alives)
            {
                slots.Add((entry.Key, entry.Value.Id()));
            }
        }

        foreach ((long producerId, long slotId) in slots)
        {
            var fact = new Fact.Alives(producerId, slotId);
            AtClose(fact, () => Handle(fact));
        }

        return true;
    }

    /// <summary>
    /// The essential facts left at the close take the points back to where they could have taken them, at the
    /// furthest: a discard left, queued or with its post under way, to where its recovery began; an alive left, queued
    /// or under way, to where a lane it makes quiet was late from; a lost channel or connection to where the loss
    /// would open its lanes' gaps; and every point to its producer's last subscribed alive.
    /// </summary>
    private void TakeBack()
    {
        AtClose("the discards left at the close", () =>
        {
            foreach (Fact.RecoveryDiscarded discard in _discardsQueued.Keys)
            {
                _machine.DiscardedAtClose(discard.ProducerId, discard.RequestId);
            }
        });
        // what a step that fails part way gathered still counts
        var backTo = new Dictionary<long, long>();
        AtClose("the alives left at the close", () =>
        {
            var slots = new List<SlotLeft>();
            lock (_alivesLock)
            {
                foreach (var entry in _alives)
                {
                    AliveSlot slot = entry.Value;
                    slots.Add(new SlotLeft(
                        entry.Key,
                        slot.HeldUnsubscribed(),
                        slot.InOrder(),
                        slot.Lowest(),
                        slot.EarliestReceipt()));
                }
            }

            foreach (SlotLeft slot in slots)
            {
                Stamp first = slot.First ?? default;
                if (slot.Held != null)
                {
                    LeftAlive(slot.ProducerId, slot.Held, first, backTo);
                }

                foreach (AliveSlot.Seen alive in slot.InOrder)
                {
                    LeftAlive(slot.ProducerId, alive, first, backTo);
                }

                if (slot.Lowest != null)
                {
                    LeftAlive(slot.ProducerId, slot.Lowest, first, backTo);
                }
            }
        });
        AtClose("the losses left at the close", () =>
        {
            while (_essential.Reader.TryRead(out Fact? fact))
            {
                switch (fact)
                {
                    case Fact.ChannelLost lost:
                        _machine.LostAtClose(lost.Session, backTo);
                        break;
                    case Fact.Connection connection when !connection.Up:
                        _machine.ConnectionLostAtClose(backTo);
                        break;
                }
            }
        });
        AtClose("the points taken back at the close", () => _machine.UnhandledAtClose(backTo));
    }

    private void LeftAlive(long producerId, AliveSlot.Seen alive, Stamp first, Dictionary<long, long> backTo)
    {
        _machine.QuietStartsWithAlive(producerId, alive.Received.Mono, backTo);
        _machine.AliveAtClose(producerId, alive.MarkAt, alive.Received, first, alive.Subscribed, backTo);
    }

    private sealed record SlotLeft(
        long ProducerId,
        AliveSlot.Seen? Held,
        List<AliveSlot.Seen> InOrder,
        AliveSlot.Seen? Lowest,
        Stamp? First);

    /// <summary>A step of the close on the machine: one that fails is counted and logged as a fact would be, and the close goes on.</summary>
    private void AtClose(object what, Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Failed(what, e);
        }
    }

    /// <summary>
    /// Reads the samples the actor holds as it closes, not handled - the one it took off the queue, as the close came
    /// or before the essential facts it yields to, then those set aside, then those still queued - for a late one that
    /// takes its lane's point back (<see cref="RecoveryMachine.SampleAtClose"/>), and publishes the points.
    /// </summary>
    private void ReadSamplesAtClose()
    {
        Fact? taken = _heldSample;
        _heldSample = null;
        if (taken != null)
        {
            SampleAtClose(taken);
        }

        foreach (Fact fact in _setAside)
        {
            SampleAtClose(fact);
        }

        _setAside.Clear();
        Volatile.Write(ref _setAsideCount, 0);
        while (_samples.Reader.TryRead(out Fact? fact))
        {
            SampleAtClose(fact);
        }

        PublishResumePoints("the samples read at the close", false);
    }

    /// <summary>
    /// Before a session's closure once the feed is closing, while the actor still runs: reads the samples of that
    /// session the actor holds, not handled - the one it took off the queue before the essential facts it yields to,
    /// those set aside before, then those still queued - as <see cref="ReadSamplesAtClose"/> reads them at the close,
    /// and publishes the points. The closure takes the session's lanes, and with them where a late one would take the
    /// point back to. The other sessions' samples stay queued, to be handled.
    /// </summary>
    private void ReadSamplesBeforeClosure(int session)
    {
        Fact? held = _heldSample;
        if (held != null && OfSession(held, session))
        {
            _heldSample = null;
            SampleAtClose(held);
        }

        // in the order they were queued; the ones of other sessions go to the end, in their order
        int setAside = _setAside.Count;
        for (int i = 0; i < setAside; i++)
        {
            Fact fact = _setAside.Dequeue();
            if (OfSession(fact, session))
            {
                SampleAtClose(fact);
            }
            else
            {
                _setAside.Enqueue(fact);
            }
        }

        // what the channel holds at this moment, not until empty: the others go to the end of the queue
        int count = _samples.Reader.Count;
        for (int i = 0; i < count; i++)
        {
            if (!_samples.Reader.TryRead(out Fact? fact))
            {
                break;
            }

            if (OfSession(fact, session))
            {
                SampleAtClose(fact);
            }
            else
            {
                _setAside.Enqueue(fact);
            }
        }

        Volatile.Write(ref _setAsideCount, _setAside.Count);
        PublishResumePoints("the samples read before a session's closure", false);
    }

    private static bool OfSession(Fact fact, int session)
        => fact switch
        {
            Fact.Processed message => message.Session == session,
            Fact.SessionAlive alive => alive.Session == session,
            _ => false
        };

    private void SampleAtClose(Fact fact)
    {
        try
        {
            switch (fact)
            {
                case Fact.Processed message:
                    _machine.SampleAtClose(
                        message.Session,
                        message.ProducerId,
                        message.GeneratedAt,
                        message.Taken,
                        message.QueueEpoch,
                        message.RequestId);
                    break;
                case Fact.SessionAlive alive:
                    _machine.SampleAtClose(
                        alive.Session,
                        alive.ProducerId,
                        alive.GeneratedAt,
                        alive.Taken,
                        alive.QueueEpoch,
                        0);
                    break;
            }
        }
        catch (Exception e)
        {
            Failed(fact, e);
        }
    }

    /// <summary>
    /// Ends the machine. The essential facts are taken one by one, so one posted meanwhile is either
    /// taken here or dropped by the queue, which takes none any more. The queue of the samples takes none
    /// since the stop, and <see cref="Finish"/> has read those it held; where the loop never ran, one of them
    /// has no lane to take back and goes with the actor.
    /// </summary>
    private void CloseMachine()
    {
        AtClose("the machine's close", () => BeforeMachineClose());
        AtClose("the control queue at the close", () =>
        {
            while (_control.Reader.TryRead(out Fact? waiting))
            {
                if (waiting is Fact.RecoverEvent recover && recover.Reply is not null)
                {
                    Answer(recover.Reply, new EventRecoveryReply.Refused("the recovery actor is closed"));
                }
            }
        });
        AtClose("the essential queue at the close", () =>
        {
            _essential.Writer.TryComplete();
            while (_essential.Reader.TryRead(out _))
            {
            }
        });
        AtClose("the alives at the close", () =>
        {
            lock (_alivesLock)
            {
                _alives.Clear();
            }
        });
        AtClose("the waiting resets at the close", () => _waitingResets.Clear());
        AtClose("the transports at the close", () => _transports.Clear());
        AtClose("the machine at the close", () => _machine.Close());
    }
}
