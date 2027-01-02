using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public partial class DelayGapInvariantTest
{
    private sealed partial class World
    {
        /// <summary>
        /// Plays a scripted run for one producer: recovery A starts after the first recovery, session 1 loses a
        /// replay of A with its queue, and recovery B covers the lane. With <paramref name="discarded"/> session 1
        /// drops a replay of B while the producer is disabled, so B covers nothing of what it dropped, the record of
        /// A stays, and the machine asks for recovery C; without it session 1 takes B whole, the record of A is
        /// cleared, and no C follows.
        /// </summary>
        internal void ScriptedLostReplay(bool discarded)
        {
            _calm = true;
            long p = Pre;
            Sess s1 = _sessions[0];
            Sess s2 = _sessions[1];
            Assert.Equal(1, s1.N);
            Assert.Equal(2, s2.N);
            Assert.True(s1.TakesComplete && s2.TakesComplete);

            void TakeAll(Sess s)
            {
                while (s.Queue.Count != 0)
                {
                    Item it = s.Queue.Dequeue();
                    Take(s, it);
                }

                if (_samples.Count != 0)
                {
                    HandleSamples(_samples.Count);
                }
            }

            // the producer's first recovery: a full snapshot, completed by both sessions' markers
            Call(() => AliveOf(p, true));
            long firstId = _requests.Keys.Single();
            Assert.Null(_violation);
            _step += 3;
            Api();
            TakeAll(s1);
            TakeAll(s2);
            Assert.Null(_violation);
            Assert.Contains(firstId, _peek.Finished(p));

            // both sessions take an alive, moving their checkpoints past 0
            _h.Clock.Advance(TimeSpan.FromMilliseconds(1_000));
            Call(() => AliveOf(p, true));
            long aliveGen = ProducerClock(p);
            foreach (Sess s in _sessions)
            {
                Enqueue(s, Kind.Alive, p, aliveGen, 0);
            }

            _h.Clock.Advance(TimeSpan.FromMilliseconds(1_000));
            foreach (Sess s in _sessions)
            {
                Item it = s.Queue.Dequeue();
                Take(s, it);
            }

            HandleSamples(_samples.Count);
            Assert.Null(_violation);
            Assert.Equal(aliveGen, _peek.Lane(s1.N, p)!.Checkpoint);

            // the first loss: session 1's channel is lost and reopened, and the machine asks for recovery A
            _h.Clock.Advance(TimeSpan.FromMilliseconds(10_000));
            LoseQueue(s1, "channel lost");
            s1.Bound = false;
            long epoch = s1.Epoch;
            Call(() => _m.ChannelLost(s1.N, epoch));
            s1.Bound = true;
            s1.Epoch++;
            long reopened = s1.Epoch;
            Call(() => _m.ChannelReopened(s1.N, reopened));
            Assert.Null(_violation);
            long aId = _requests.Keys.Single(id => id != firstId);
            Request a = _requests[aId];
            Assert.NotEqual(0, a.After);

            // recovery A is answered: its replay and marker reach both sessions
            _step += 3;
            Api();
            Assert.Null(_violation);

            // session 1 loses A's replay with its queue; the machine is told as the model's channel loss tells it
            LoseQueue(s1, "channel lost");
            s1.Bound = false;
            long lostEpoch = s1.Epoch;
            Call(() => _m.ChannelLost(s1.N, lostEpoch));
            Assert.True(_lostReplays.TryGetValue(s1, out Dictionary<long, Request>? lostA)
                        && lostA!.ContainsKey(aId));
            s1.Bound = true;
            s1.Epoch++;
            long reopenedAgain = s1.Epoch;
            Call(() => _m.ChannelReopened(s1.N, reopenedAgain));
            Assert.Null(_violation);
            long bId = _requests.Keys.Single(id => id != firstId && id != aId);

            // recovery B is answered: its replay and marker reach both sessions
            _step += 3;
            Api();
            Assert.Null(_violation);

            if (discarded)
            {
                // session 1 drops a replay of B while the producer is disabled
                Disable(p);
                Item dropped = s1.Queue.Dequeue();
                Assert.Equal(Kind.Replay, dropped.Kind);
                Assert.Equal(bId, dropped.Request);
                Take(s1, dropped);
                Assert.Contains(bId, s1.Discarded);
                Assert.Null(_violation);

                // the producer is enabled again
                Enable(p);
                Assert.Null(_violation);
            }

            // session 1 takes the rest of B, its marker included; only then session 2 takes its marker
            Assert.DoesNotContain(bId, _completed);
            TakeAll(s1);
            Assert.Contains(bId, s1.Reached);
            Assert.DoesNotContain(bId, _completed);
            Assert.Null(_violation);

            TakeAll(s2);
            Assert.Contains(bId, _completed);
            Assert.Null(_violation);

            if (discarded)
            {
                Assert.Contains(bId, s1.Discarded);
                Assert.Equal(4, _requests.Count);
                long cId = _requests.Keys.Single(id => id != firstId && id != aId && id != bId);

                // rule 15 for C: a start past A's start skips the lost replay, one at A's start does not
                long low = ProducerClock(p) - _window;
                long margin = EdgeMargin(_window);
                long covers = _peek.ActiveCovers(p);
                _violation = null;
                CheckLostReplay(p, "the recovery " + cId, a.After, low, margin, covers);
                Assert.Null(_violation);

                _violation = null;
                CheckLostReplay(p, "the recovery " + cId, a.After + 1, low, margin, covers);
                Assert.NotNull(_violation);
                Assert.Contains("15 no skip of a lost replay", _violation!);
                _violation = null;
            }
            else
            {
                // the machine asks for no C, so the record is checked directly
                Assert.Equal(3, _requests.Count);
                Assert.False(_lostReplays.TryGetValue(s1, out Dictionary<long, Request>? lost)
                             && lost!.ContainsKey(aId));
            }
        }
    }
}
