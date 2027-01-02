using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Recovery;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public partial class DelayGapInvariantTest
{
    private sealed partial class World
    {
        // ---- what happens to the world

        private void Disruptions()
        {
            if (_calm)
            {
                return;
            }

            foreach (Sess s in _sessions)
            {
                if (_rnd.NextInt(45) == 0)
                {
                    s.Speed = Speeds[_rnd.NextInt(Speeds.Length)];
                    s.SlowReplay = _rnd.NextInt(3) == 0;
                    Note("s" + s.N + " speed " + s.Speed + (s.SlowReplay ? ", slow on replayed messages" : ""));
                }

                if (s.Bound && _connDownAt == 0 && _rnd.NextInt(700) == 0)
                {
                    LoseQueue(s, "channel lost");
                    s.Bound = false;
                    long epoch = s.Epoch;
                    Call(() => _m.ChannelLost(s.N, epoch));
                    _reopenAt[s.N] = _step + 1 + _rnd.NextInt(5);
                }
            }

            if (_connDownAt == 0 && _rnd.NextInt(1200) == 0)
            {
                foreach (Sess s in _sessions)
                {
                    LoseQueue(s, "connection down");
                    s.Bound = false;
                }

                Call(_m.ConnectionDown);
                _connDownAt = _step + 1 + _rnd.NextInt(4);
            }

            foreach (long p in Producers)
            {
                int i = (int)p;
                if (!_disabled[i] && _rnd.NextInt(1500) == 0)
                {
                    Disable(p);
                    Note("disable " + p);
                }
                else if (_disabled[i] && !_blink[i] && _rnd.NextInt(60) == 0)
                {
                    Enable(p);
                }
                else if (!_disabled[i] && _rnd.NextInt(300) == 0)
                {
                    // disabled for what the sessions take this second, and enabled again before the tick
                    Disable(p);
                    _blink[i] = true;
                    Note("disable " + p + " until the tick");
                }

                if (_connDownAt == 0 && !_disabled[i] && _rnd.NextInt(1500) == 0)
                {
                    Note("unsubscribed alive of " + p);
                    Call(() => AliveOf(p, false));
                }
            }

            if (_connDownAt == 0 && _rnd.NextInt(150) == 0)
            {
                long p = Producers[_rnd.NextInt(2)];
                URN match = new("od", "match", _rnd.NextInt(5));
                Note("event recovery of " + match + " of " + p);
                Call(() => _m.RecoverEvent(p, match, false, new TaskCompletionSource<EventRecoveryReply>()));
            }

            if (_connDownAt == 0 && _rnd.NextInt(200) == 0)
            {
                // another client's replay, routed to one session's queue too, with its snapshot complete
                Sess s = _sessions[_rnd.NextInt(_sessions.Count)];
                _events++;
                long id = 900_000L + _events;
                _foreign.Add(id);
                long p = Producers[_rnd.NextInt(2)];
                int n = 1 + _rnd.NextInt(4);
                for (int k = 0; k < n; k++)
                {
                    Enqueue(s, Kind.Replay, p, _h.Now() - Hour, id);
                }

                if (s.TakesComplete)
                {
                    Enqueue(s, Kind.Marker, p, 0, id);
                }

                Note("s" + s.N + ": another client's replay " + id + " of " + p + ", " + n + " messages");
            }

            if (_connDownAt == 0 && _rnd.NextInt(300) == 0)
            {
                // a client that asks for many events at once
                long p = Producers[_rnd.NextInt(2)];
                for (int k = 0; k < 30; k++)
                {
                    _events++;
                    URN match = new("od", "match", 100 + _events);
                    Call(() => _m.RecoverEvent(p, match, false, new TaskCompletionSource<EventRecoveryReply>()));
                }

                Note("30 event recoveries of " + p);
            }
        }

        private void Disable(long p)
        {
            int i = (int)p;
            _disabled[i] = true;
            _disabledTo[i] = long.MaxValue;
            Call(() => _h.Producers.SetProducerState(p, false));
        }

        private void Enable(long p)
        {
            int i = (int)p;
            _disabled[i] = false;
            _disabledTo[i] = Mono();
            Note("enable " + p);
            Call(() => _h.Producers.SetProducerState(p, true));
        }

        /// <summary>Whether the producer was disabled at some time since <c>at</c>.</summary>
        private bool DisabledSince(long p, long at)
        {
            return _disabledTo[(int)p] > at;
        }

        /// <summary>The session's queue is gone, with what it held.</summary>
        private void LoseQueue(Sess s, string why)
        {
            // the loss opens a gap that must reach back to what the full queue dropped before it
            foreach (Owed o in s.Owed)
            {
                if (!o.Due)
                {
                    o.Due = true;
                    o.DueAt = _step;
                }
            }

            int lost = 0;
            foreach (Item it in s.Queue)
            {
                if (it.Kind == Kind.Live)
                {
                    Owe(s, it, false, true);
                    lost++;
                }
                else if (it.Kind == Kind.Replay && !DisabledSince(it.Producer, it.Enq))
                {
                    LoseReplay(s, it.Request);
                }

                LeaveQueue(s, it);
            }

            s.Queue.Clear();
            // the replay it was to take went with the queue: what a later delivery of the new queue passes is no
            // part of it
            s.ReachAt.Clear();
            Note("s" + s.N + " " + why + ": " + lost + " live lost");
        }

        /// <summary>The session lost what the recovery sent, or a part of it.</summary>
        private void LoseReplay(Sess s, long request)
        {
            Request? r = _requests.GetValueOrDefault(request);
            if (r != null && !r.Event)
            {
                if (!_lostReplays.TryGetValue(s, out Dictionary<long, Request>? lost))
                {
                    lost = new Dictionary<long, Request>();
                    _lostReplays[s] = lost;
                }

                lost[request] = r;
            }
        }

        private void Owe(Sess s, Item it, bool byDisable, bool due)
        {
            var o = new Owed(it.Producer, it.Gen, it.Enq, it.Seq, byDisable);
            if (due)
            {
                o.Due = true;
                o.DueAt = _step;
            }

            s.Owed.Add(o);
        }

        private void Transport()
        {
            if (_connDownAt != 0 && _step >= _connDownAt)
            {
                _connDownAt = 0;
                Note("connection up");
                // the reconnect binds a new queue for every session, the one whose channel was lost before too
                foreach (Sess s in _sessions)
                {
                    s.Bound = true;
                    s.Epoch++;
                    _reopenAt.Remove(s.N);
                    long epoch = s.Epoch;
                    Call(() => _m.ChannelReopened(s.N, epoch));
                }

                Call(_m.ConnectionUp);
            }

            foreach (Sess s in _sessions)
            {
                if (_reopenAt.TryGetValue(s.N, out int at) && _step >= at && _connDownAt == 0)
                {
                    _reopenAt.Remove(s.N);
                    s.Bound = true;
                    s.Epoch++;
                    Note("s" + s.N + " channel reopened");
                    long epoch = s.Epoch;
                    Call(() => _m.ChannelReopened(s.N, epoch));
                }
            }

            for (; _resetsSeen < _h.Resets.Count; _resetsSeen++)
            {
                int n = _h.Resets[_resetsSeen];
                _resets.Add(new ResetTodo(
                    _sessions.First(s => s.N == n),
                    _h.ResetNumbers[_resetsSeen]));
            }

            for (int i = 0; i < _resets.Count;)
            {
                ResetTodo todo = _resets[i];
                Sess s = todo.S;
                if (!s.Bound || _connDownAt != 0)
                {
                    // the transport makes it once the channel is open again
                    i++;
                    continue;
                }

                _resets.RemoveAt(i);
                if (_rnd.NextInt(10) == 0)
                {
                    Note("s" + s.N + " reset not made");
                    long epoch = s.Epoch;
                    Call(() => _m.ResetDone(s.N, todo.Number, false, epoch, epoch));
                    continue;
                }

                LoseQueue(s, "reset");
                long ended = s.Epoch;
                s.Epoch++;
                long epoch2 = s.Epoch;
                Call(() => _m.ResetDone(s.N, todo.Number, true, ended, epoch2));
            }
        }

        private void Enqueue(Sess s, Kind kind, long producer, long gen, long request)
        {
            _seq++;
            var it = new Item(_seq, kind, producer, gen, Mono(), request);
            if (!s.Bound)
            {
                if (kind == Kind.Live)
                {
                    // published while the session has no queue: lost, and the loss's gap covers it
                    Owe(s, it, false, true);
                }
                else if (kind == Kind.Replay && !_disabled[(int)producer])
                {
                    // what a recovery sends goes nowhere
                    LoseReplay(s, request);
                }

                return;
            }

            if (kind == Kind.Replay)
            {
                s.OpenInvolved[it.Seq] = it.Enq;
            }

            s.Queue.Enqueue(it);
            while (s.Queue.Count > s.Limit)
            {
                Drop(s);
            }
        }

        /// <summary>The queue is full: its head is dropped.</summary>
        private void Drop(Sess s)
        {
            Item head = s.Queue.Dequeue();
            long now = Mono();
            LeaveQueue(s, head);
            if (head.Kind == Kind.Replay && now - head.Enq > _limit + Premise)
            {
                // a late lane's: its late start reaches back to what the recoveries it may hold asked from
                LoseReplay(s, head.Request);
            }

            if (head.Kind != Kind.Live)
            {
                return;
            }

            long waited = now - head.Enq;
            bool tainted = false;
            foreach (long[] span in s.Involved)
            {
                if (span[1] > head.Enq && span[0] < now + 1)
                {
                    tainted = true;
                    break;
                }
            }

            foreach (long enq in s.OpenInvolved.Values)
            {
                if (enq <= now)
                {
                    tainted = true;
                    break;
                }
            }

            if (DisabledSince(head.Producer, head.Enq))
            {
                Note("s" + s.N + " dropped L" + head.Seq + " of " + head.Producer
                     + ": its producer was disabled since it was queued, not checked");
            }
            else if (waited <= _limit + Premise)
            {
                Note("s" + s.N + " dropped L" + head.Seq + " of " + head.Producer + " after " + waited
                     + " ms: under the premise, not checked");
            }
            else if (tainted)
            {
                Note("s" + s.N + " dropped L" + head.Seq + " of " + head.Producer
                     + " with replay traffic in its wait: not checked");
            }
            else
            {
                Note("s" + s.N + " dropped L" + head.Seq + " of " + head.Producer + " (waited " + waited
                     + " ms): owed");
                Owe(s, head, false, false);
            }
        }

        /// <summary>A replayed message leaves the queue or the callback: its stay counts as replay traffic.</summary>
        private void LeaveQueue(Sess s, Item it)
        {
            if (s.OpenInvolved.Remove(it.Seq, out long enq))
            {
                s.Involved.Add(new[] { enq, Mono() + 1 });
            }
        }

        private void Produce()
        {
            long second = (_h.Now() - Harness.StartAt.ToUnixTimeMilliseconds()) / 1_000;
            foreach (long p in Producers)
            {
                long gen = ProducerClock(p);
                if (second % 10 == 0 && _connDownAt == 0)
                {
                    if (_rnd.NextInt(3) == 0)
                    {
                        // the alive dispatcher holds it: the actor gets it at the end of the second
                        _heldAlives.Add(new HeldAlive(p, gen, _h.FeedClock.Stamp(), _h.Producers.StateChanges()));
                    }
                    else
                    {
                        Call(() => AliveOf(p, true));
                    }

                    foreach (Sess s in _sessions)
                    {
                        Enqueue(s, Kind.Alive, p, gen, 0);
                    }
                }

                if (_rnd.NextInt(10) < 8)
                {
                    if (_run.LowPriority())
                    {
                        Enqueue(_sessions[_rnd.NextInt(2)], Kind.Live, p, gen, 0);
                    }
                    else
                    {
                        foreach (Sess s in _sessions)
                        {
                            Enqueue(s, Kind.Live, p, gen, 0);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// The alives the alive dispatcher held hand over, as the actor hands them to the machine: each in the enable
        /// epoch its producer had as it was delivered. One delivered when the producer was disabled, or that was
        /// disabled and enabled since, as by a blink of this second, gives its offset alone: a sample of the producer's
        /// clock, no alive, and no evidence of a lane's lateness.
        /// </summary>
        private void HandOverAlives()
        {
            foreach (HeldAlive alive in _heldAlives)
            {
                long p = alive.Producer;
                long epoch = _h.Producers.EnableEpochAt(p, alive.StateChanges);
                if (!_h.Producers.EnabledIn(p, epoch))
                {
                    Note("an alive of " + p + " delivered in a disabled enable epoch: its offset alone");
                    Call(() => _m.OffsetSeen(p, alive.Gen, alive.Received));
                    continue;
                }

                Call(() =>
                {
                    _m.OffsetSeen(p, alive.Gen, alive.Received);
                    _m.ClockSeen(p, alive.Gen, alive.Gen, alive.Received, epoch);
                    _m.Alive(p, alive.Gen, alive.Gen, alive.Received, true, epoch);
                });
            }

            _heldAlives.Clear();
        }

        /// <summary>An alive of the producer on the alive channel, stamped by its clock.</summary>
        private void AliveOf(long p, bool subscribed)
        {
            long gen = ProducerClock(p);
            _m.Alive(p, gen, gen, _h.FeedClock.Stamp(), subscribed);
        }
    }
}
