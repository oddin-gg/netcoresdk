using System.Text;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public partial class DelayGapInvariantTest
{
    private sealed partial class World
    {
        /// <summary>The API's side of a request the machine sends: its fate, and what the test checks of its pace.</summary>
        private void OnRequest(IOutbox.Call call)
        {
            switch (call)
            {
                case IOutbox.Call.Event ev:
                    _requests[ev.RequestId] = new Request(
                        ev.RequestId, ev.ProducerId, 0, 0, true, 0, false, new HashSet<int>());
                    _answers.Add(new Answer(_step + _rnd.NextInt(3), ev.RequestId, ev.ProducerId, Fate()));
                    break;
                case IOutbox.Call.Snapshot snapshot:
                    SnapshotRequested(snapshot);
                    break;
            }
        }

        private void SnapshotRequested(IOutbox.Call.Snapshot snapshot)
        {
            long p = snapshot.ProducerId;
            DateTimeOffset? from = snapshot.After;
            long after = from == null ? 0 : from.Value.ToUnixTimeMilliseconds();
            long covers = _peek.ActiveCovers(p);
            bool delayOnly = _peek.TrackGapFrom(p) == -1;
            var lateLanes = new List<LaneView>();
            var lateSessions = new List<Sess>();
            foreach (Sess s in _sessions)
            {
                LaneView? lane = _peek.Lane(s.N, p);
                GapView? gap = lane?.Gap;
                if (lane == null || gap == null || gap.Seq > covers)
                {
                    continue;
                }

                if (gap.OnlyLate)
                {
                    lateLanes.Add(lane);
                    lateSessions.Add(s);
                }
                else
                {
                    delayOnly = false;
                }
            }

            delayOnly = delayOnly && lateLanes.Count != 0;
            long now = Mono();
            if (delayOnly)
            {
                // every session that receives the recovery, whether its lane has a gap the request covers or not: the
                // replay reaches each queue
                foreach (Sess s in _sessions)
                {
                    LaneView? lane = _peek.Lane(s.N, p);
                    if (lane == null)
                    {
                        continue;
                    }

                    bool quiet = _peek.Quiet(s.N, p, now);
                    if ((lane.Age != long.MinValue && lane.Age > _limit && _peek.OffsetFresh(p, now)) || quiet)
                    {
                        Violated(
                            "8 pacing",
                            "recovery " + snapshot.RequestId + " of a delay gap alone went out while"
                            + " session " + s.N + "'s lane is late (age " + lane.Age + ", quiet " + quiet
                            + ")");
                    }
                }

                long every = RecoveryMachine.DelayRecoveryEvery * _limit;
                if (_lastDelayOnly.TryGetValue(p, out long last) && now - last < every)
                {
                    Violated(
                        "8 pacing",
                        "delay recoveries of producer " + p + " " + (now - last) + " ms apart, less than " + every);
                }

                _lastDelayOnly[p] = now;
                if (_calm)
                {
                    foreach (Sess s in lateSessions)
                    {
                        var key = new LaneKey(s.N, p);
                        if (!_calmDelay.TryGetValue(key, out List<long[]>? asked))
                        {
                            asked = new List<long[]>();
                            _calmDelay[key] = asked;
                        }

                        if (asked.Count != 0 && !_completed.Contains(asked[^1][1]))
                        {
                            // the one before failed or timed out: this asks for it again
                            asked.RemoveAt(asked.Count - 1);
                        }

                        asked.Add(new[] { now, snapshot.RequestId });
                    }
                }
            }

            Request request = CheckRequestStart(snapshot, after);
            _requests[snapshot.RequestId] = request;
            Note("request " + snapshot.RequestId + " of " + p + " from " + after
                 + (delayOnly ? " (delay only)" : ""));
            _answers.Add(new Answer(_step + _rnd.NextInt(3), snapshot.RequestId, p, Fate()));
        }

        /// <summary>
        /// How many more messages a recovery's replay has for the time it covers: one per two seconds of it, at most 30,
        /// a full snapshot's too. An event recovery's has none more.
        /// </summary>
        private int ReplaySize(long id)
        {
            Request? r = _requests.GetValueOrDefault(id);
            if (r == null || r.Event)
            {
                return 0;
            }

            return (int)Math.Min(30L, Math.Max(0L, r.RequestedAt - r.After) / 2_000);
        }

        /// <summary>
        /// Checks where a recovery starts against the API's stateful window as the producer's clock places it as the
        /// request goes out (the alives of the model are on time, so the machine's readings of that clock are exact), and
        /// gives the request the window's start for what it covers of what was owed (<see cref="Cover"/>):
        ///
        /// <list type="bullet">
        ///   <item>rule 12, no point ahead: the start lies after neither the producer's clock nor the SDK's, but for a
        ///       producer ahead of the SDK by about its window or more, whose start before the window lies up to the
        ///       margin past the window's start, which is after the SDK's clock;</item>
        ///   <item>rule 13, no start before the window: the API refuses one;</item>
        ///   <item>rule 14, no skip inside the window: the start lies after neither the start of a gap it covers that
        ///       began inside the window, nor a start inside the window of a recovery that a gap it covers asks for again
        ///       (<c>Gap.asked</c>, which takes in what a lane held: its late start's, its lost queue's, its disabled
        ///       start's); the edge margin applies to a gap that began before the window alone;</item>
        ///   <item>rule 15, no skip of a lost replay: the start lies after no start inside the window of a recovery whose
        ///       replay a session lost with its queue, or was sent while the session's queue was not bound, that no
        ///       completed recovery has reached the session since (one the session discarded a part of does not count),
        ///       and that lies at or after the start of the session's gap the request covers: the machine must have kept
        ///       that start for the gap, whatever path lost the replay. One that started before the gap repeated what the
        ///       session had taken live then (the model's replays carry no messages of their own: a session's live
        ///       messages are what rule 1 counts).</item>
        /// </list>
        ///
        /// <para>The replay a queue loses includes one its length limit drops after it waited longer than the maximum
        /// inactivity and the premise of rule 1: the lane is late, and its late start keeps what the recoveries it may
        /// hold asked from. A replay dropped sooner is no loss the machine can know of (a known limit, as is a replay
        /// larger than the queue).</para>
        ///
        /// <para>Not checked, as the machine's design has it: what a lane holds without a gap - a late start with what it
        /// asked from (<c>Lane.lateAsked</c>), the starts of completed recoveries it may still hold (<c>Lane.owed</c>) - is no gap the request covers, so a request that goes out for another lane or the producer is
        /// free to start past it (the short window's runs reach this often); the lane asks for it when it opens its gap,
        /// which rules 14 and 15 then check, and rule 4 sees that a late start only moves earlier, and goes into its gap
        /// with what it asked from. Not checked either: a lost replay of a recovery that was given up, not completed, that
        /// started inside the edge margin of a gap older than the window: it was that gap's edge as the window was, the
        /// recovery that asks again starts from the edge as the window has moved it, and that is the cost of such a gap,
        /// as is the margin itself in rule 1. A producer that is disabled has no request.</para>
        /// </summary>
        private Request CheckRequestStart(IOutbox.Call.Snapshot snapshot, long after)
        {
            long p = snapshot.ProducerId;
            long id = snapshot.RequestId;
            long covers = _peek.ActiveCovers(p);
            // a completion that made the machine ask for this recovery, handled in the same fact, counts
            SeeCompletions();
            long producerNow = ProducerClock(p);
            long low = producerNow - _window;
            long margin = EdgeMargin(_window);
            long oldest = OldestGap(p);
            var served = new HashSet<int>();
            foreach (Sess s in _sessions)
            {
                LaneView? lane = _peek.Lane(s.N, p);
                if (lane != null && lane.Gap != null && lane.Gap.Seq <= covers)
                {
                    served.Add(s.N);
                }
            }

            var request = new Request(
                id,
                p,
                after,
                _peek.ActiveRequestedAt(p),
                false,
                low,
                oldest != long.MaxValue && oldest < low,
                served);
            if (after == 0)
            {
                // a full snapshot has no start
                return request;
            }

            string what = "the recovery " + id;
            long edge = low + margin;
            if (edge > _h.Now())
            {
                // a producer ahead by about its window: capped at the SDK's clock, a start before the window would
                // stay before it
                if (after > Math.Min(producerNow, edge))
                {
                    Violated(
                        "12 no point ahead",
                        what + " of " + p + ", " + after + ", is after the producer's clock and the margin past its"
                        + " window's start, " + Math.Min(producerNow, edge));
                }
            }
            else
            {
                CheckPoint(p, what, after);
            }

            if (after < low)
            {
                Violated(
                    "13 no start before the window",
                    what + " of " + p + " starts at " + after + ", before the window's start " + low);
            }

            CheckNoSkip(p, what, after, low, covers, _peek.TrackGap(p), "the producer's gap");
            foreach (Sess s in _sessions)
            {
                LaneView? lane = _peek.Lane(s.N, p);
                if (lane != null)
                {
                    CheckNoSkip(p, what, after, low, covers, lane.Gap, "the gap of session " + s.N);
                }
            }

            CheckLostReplay(p, what, after, low, margin, covers);

            return request;
        }

        /// <summary>Rule 15 for one request: the start skips no lost replay of a session it waits for.</summary>
        private void CheckLostReplay(long p, string what, long after, long low, long margin, long covers)
        {
            HashSet<int> awaited = _peek.Awaited(p);
            foreach (Sess s in _sessions)
            {
                LaneView? lane = _peek.Lane(s.N, p);
                GapView? gap = lane?.Gap;
                if (gap == null || gap.Seq > covers || !awaited.Contains(s.N))
                {
                    continue;
                }

                if (!_lostReplays.TryGetValue(s, out Dictionary<long, Request>? lost))
                {
                    continue;
                }

                foreach (Request x in lost.Values)
                {
                    // a replay that started before the lane's gap repeated what the session had taken live before that
                    // gap began: no need of it; one that started in the edge margin of a gap older than the window was
                    // that gap's edge as the window was, and a recovery that was given up (its session lost its queue
                    // before it completed) is asked again from the edge as the window has moved it: the cost of such a
                    // gap. A completed recovery's start is kept (Gap.asked) and not excused.
                    bool inMargin = gap.From < low && x.After < low + margin && !_completed.Contains(x.Id);
                    if (x.Producer == p
                        && x.After != 0
                        && x.After >= low
                        && x.After >= gap.From
                        && !inMargin
                        && after > x.After)
                    {
                        Violated(
                            "15 no skip of a lost replay",
                            what + " of " + p + " starts at " + after + ", past " + x.After + ", where recovery "
                            + x.Id + " started, whose replay session " + s.N
                            + " lost, inside the window from " + low + " (its gap starts at "
                            + gap.From + " and asks again from " + ListText(gap.Asked)
                            + "; the oldest gap of the" + " producer starts at " + OldestGap(p) + ")");
                    }
                }
            }
        }

        /// <summary>Rule 14 for one gap: the request, which covers the gaps numbered up to <c>covers</c>, skips none of it.</summary>
        private void CheckNoSkip(
            long p, string what, long after, long low, long covers, GapView? gap, string whose)
        {
            if (gap == null || gap.Seq > covers)
            {
                return;
            }

            if (gap.From >= low && after > gap.From)
            {
                Violated(
                    "14 no skip inside the window",
                    what + " of " + p + " starts at " + after + ", past the start " + gap.From + " of " + whose
                    + ", inside the window from " + low);
            }

            foreach (long at in gap.Asked)
            {
                // one before the gap's own start asked for what the session had: no need of it
                if (at >= low && at >= gap.From && after > at)
                {
                    Violated(
                        "14 no skip inside the window",
                        what + " of " + p + " starts at " + after + ", past " + at + ", where a recovery " + whose
                        + " asks for again started, inside the window from " + low);
                }
            }
        }

        /// <summary>The start of the oldest gap of the producer or of any of its lanes; <see cref="long.MaxValue"/> for none.</summary>
        private long OldestGap(long p)
        {
            GapView? track = _peek.TrackGap(p);
            long oldest = track == null ? long.MaxValue : track.From;
            foreach (Sess s in _sessions)
            {
                LaneView? lane = _peek.Lane(s.N, p);
                if (lane != null && lane.Gap != null)
                {
                    oldest = Math.Min(oldest, lane.Gap.From);
                }
            }

            return oldest;
        }

        private string Fate()
        {
            if (_calm)
            {
                return "accept";
            }

            int n = _rnd.NextInt(100);
            if (n < 4)
            {
                return "refuse";
            }
            else if (n < 6)
            {
                return "silent";
            }
            else if (n < 8)
            {
                return "nomarker";
            }

            return "accept";
        }

        private void Api()
        {
            var due = new List<Answer>();
            for (int i = 0; i < _answers.Count;)
            {
                Answer a = _answers[i];
                if (a.At <= _step)
                {
                    due.Add(a);
                    _answers.RemoveAt(i);
                }
                else
                {
                    i++;
                }
            }

            foreach (Answer a in due)
            {
                switch (a.Fate)
                {
                    case "refuse":
                        Note("refuse " + a.Id);
                        Call(() =>
                        {
                            _refusals++;
                            AnswerRequest(a, new RequestOutcome.Failed(null, "503"));
                        });
                        break;
                    case "silent":
                        Note("no answer to " + a.Id);
                        break;
                    default:
                        Note("accept " + a.Id + (a.Fate == "nomarker" ? " (no snapshot complete)" : ""));
                        Call(() => AnswerRequest(a, new RequestOutcome.Accepted(null)));
                        int n = _rnd.NextInt(5) + ReplaySize(a.Id);
                        foreach (Sess s in _sessions)
                        {
                            for (int k = 0; k < n; k++)
                            {
                                if (!_run.LowPriority() || _rnd.NextBoolean() == (s.N == 1))
                                {
                                    Enqueue(s, Kind.Replay, a.Producer, _h.Now() - Hour, a.Id);
                                }
                            }

                            if (s.TakesComplete && a.Fate != "nomarker")
                            {
                                Enqueue(s, Kind.Marker, a.Producer, 0, a.Id);
                            }
                        }

                        foreach (Sess s in _sessions)
                        {
                            if (!s.TakesComplete && s.Bound)
                            {
                                // what was queued up to here, the recovery's replay with it, is past once this is
                                s.ReachAt[a.Id] = _seq;
                            }
                        }

                        break;
                }
            }
        }

        private void AnswerRequest(Answer a, RequestOutcome outcome)
        {
            Request? r = _requests.GetValueOrDefault(a.Id);
            if (r != null && r.Event)
            {
                _m.EventAnswered(a.Id, outcome);
            }
            else
            {
                _m.Answered(a.Producer, a.Id, outcome, _h.FeedClock.MonoMillis());
            }
        }

        /// <summary>The session takes from its queue for a second.</summary>
        private void Consume(Sess s)
        {
            if (!s.Bound)
            {
                return;
            }

            int n = s.Speed < 0 ? 200 : s.Speed;
            var took = new StringBuilder();
            for (int k = 0; k < n && s.Queue.Count != 0; k++)
            {
                foreach (long p in Producers)
                {
                    if (_blink[(int)p] && _rnd.NextInt(3) == 0)
                    {
                        // enabled again while the sessions take: what they take next of it reaches the machine
                        _blink[(int)p] = false;
                        Enable(p);
                    }
                }

                Item it = s.Queue.Dequeue();
                _h.Clock.Advance(TimeSpan.FromMilliseconds(1));
                Take(s, it);
                if (s.SlowReplay && s.Pump != null && s.Pump.Item.Kind == Kind.Replay)
                {
                    // the callback on it runs until the session's next take, in the next second
                    took.Append(' ')
                        .Append(it.Kind.Letter)
                        .Append(it.Seq)
                        .Append('/')
                        .Append(it.Producer);
                    break;
                }

                took.Append(' ')
                    .Append(it.Kind.Letter)
                    .Append(it.Seq)
                    .Append('/')
                    .Append(it.Producer);
            }

            if (took.Length != 0)
            {
                Note("s" + s.N + " took" + took);
            }

            Posted? pump = s.Pump;
            bool slow = s.SlowReplay && pump != null && pump.Item.Kind == Kind.Replay;
            if (pump != null && s.Speed != 0 && !slow && _rnd.NextInt(2) == 0)
            {
                SettlePump(s, pump);
            }
        }

        /// <summary>The session takes a delivery: the dispatcher hands it to the client once the last callback is done.</summary>
        private void Take(Sess s, Item it)
        {
            Posted? pump = s.Pump;
            if (pump != null)
            {
                SettlePump(s, pump);
            }

            Stamp stamp = _h.FeedClock.Stamp();
            long now = stamp.Mono;
            if (it.Kind == Kind.Live || it.Kind == Kind.Alive)
            {
                // the first delivery of its producer behind an owed message
                foreach (Owed o in s.Owed)
                {
                    if (o.Producer == it.Producer && !o.YTaken && it.Seq > o.Seq)
                    {
                        o.YTaken = true;
                        o.YAt = now;
                    }
                }
            }

            if (_disabled[(int)it.Producer] && (it.Kind == Kind.Replay || it.Kind == Kind.Marker))
            {
                // before the queue position reaches the recovery: one whose last replay was dropped must not count
                // as reached and covering
                s.Discarded.Add(it.Request);
            }

            if (s.ReachAt.Count != 0)
            {
                foreach (long key in s.ReachAt.Keys.ToList())
                {
                    if (it.Seq >= s.ReachAt[key])
                    {
                        s.ReachAt.Remove(key);
                        Reached(s, key);
                    }
                }
            }

            if (_disabled[(int)it.Producer])
            {
                Discard(s, it);
                return;
            }

            var posted = new Posted(s, it, stamp, s.Epoch);
            switch (it.Kind)
            {
                case var kind when kind == Kind.Alive:
                    posted.Done = now;
                    _samples.Enqueue(posted);
                    break;
                case var kind when kind == Kind.Marker:
                    if (!_foreign.Contains(it.Request))
                    {
                        Reached(s, it.Request);
                    }

                    Call(() => _m.SnapshotComplete(s.N, it.Producer, it.Request, s.Epoch));
                    break;
                default:
                    s.Pump = posted;
                    break;
            }
        }

        /// <summary>
        /// The dispatcher drops what a disabled producer sends, and tells the drop of a recovery's message the machine
        /// issued; an event recovery's is told as one, and a foreign id is not told.
        /// </summary>
        private void Discard(Sess s, Item it)
        {
            LeaveQueue(s, it);
            if (it.Kind == Kind.Live)
            {
                OwedNote(s, it);
                Owe(s, it, true, true);
            }
            else if (it.Kind == Kind.Replay)
            {
                if (!ToldBefore(s, it.Request))
                {
                    s.Told[s.ToldNext] = it.Request;
                    s.ToldNext = (s.ToldNext + 1) % s.Told.Length;
                    TellDiscarded(s, it);
                }
            }
            else if (it.Kind == Kind.Marker)
            {
                TellDiscarded(s, it);
                Call(() => _m.SnapshotComplete(s.N, it.Producer, it.Request, s.Epoch));
            }
        }

        /// <summary>
        /// Tells the actor of the drop of a recovery's message as its inbox does: an id it did not issue is not told,
        /// and an event recovery's is told as one.
        /// </summary>
        private void TellDiscarded(Sess s, Item it)
        {
            if (_requests.TryGetValue(it.Request, out Request? r))
            {
                Call(() => _m.RecoveryDiscarded(s.N, it.Producer, it.Request, r.Event));
            }
        }

        private void OwedNote(Sess s, Item it)
        {
            Note("s" + s.N + " dropped L" + it.Seq + " of disabled " + it.Producer + ": owed");
        }

        private static bool ToldBefore(Sess s, long request)
        {
            foreach (long told in s.Told)
            {
                if (told == request)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// The session took the recovery's snapshot complete, or passed the last of what it sent. One whose replay it
        /// dropped for a disabled producer is reached too, but covers nothing (<see cref="Cover"/>).
        /// </summary>
        private void Reached(Sess s, long request)
        {
            s.Reached.Add(request);
            Request? r = _requests.GetValueOrDefault(request);
            if (r != null && !r.Event && _completed.Contains(request))
            {
                Cover(s, r, false);
            }
        }

        /// <summary>The client's callback ends: the message's fact is posted.</summary>
        private void SettlePump(Sess s, Posted posted)
        {
            s.Pump = null;
            long done = Mono();
            posted.Done = done;
            Item it = posted.Item;
            if (it.Kind == Kind.Replay)
            {
                long taken = posted.Taken.Mono;
                s.Spans.Add(new[] { taken, Math.Min(done, taken + ReplayTime.MaxSpan) });
                LeaveQueue(s, it);
                Prune(s);
                if (_rnd.NextInt(50) == 0)
                {
                    // the actor's queue was full: a replayed message's sample is dropped
                    Note("s" + s.N + " sample of R" + it.Seq + " dropped");
                    return;
                }
            }

            _samples.Enqueue(posted);
        }

        private void Prune(Sess s)
        {
            long horizon = Mono() - TimeSpan.FromMinutes(30).Ticks / TimeSpan.TicksPerMillisecond;
            s.Spans.RemoveAll(span => span[1] < horizon);
            s.Involved.RemoveAll(span => span[1] < horizon);
        }

        /// <summary>The actor handles the first <c>n</c> samples queued.</summary>
        private void HandleSamples(int n)
        {
            for (int k = 0; k < n; k++)
            {
                HandleSample(_samples.Dequeue());
            }
        }

        private void HandleSample(Posted posted)
        {
            Sess s = posted.S;
            Item it = posted.Item;
            long p = it.Producer;
            Stamp taken = posted.Taken;
            bool current = _peek.Current(s.N, posted.Epoch);
            bool fresh = _peek.OffsetFresh(p, Mono());
            switch (it.Kind)
            {
                case var kind when kind == Kind.Alive:
                    Call(() => _m.SessionAlive(s.N, p, it.Gen, it.Gen, taken, posted.Epoch, true));
                    break;
                case var kind when kind == Kind.Live:
                    Call(() => _m.Processed(s.N, p, it.Gen, it.Gen, taken, posted.Epoch, 0, posted.Done));
                    break;
                case var kind when kind == Kind.Replay:
                    Call(() => _m.Processed(s.N, p, it.Gen, it.Gen, taken, posted.Epoch, it.Request, posted.Done));
                    break;
                default:
                    throw new InvalidOperationException("a snapshot complete is no sample");
            }

            if (it.Kind == Kind.Replay)
            {
                return;
            }

            s.SettledTake = Math.Max(s.SettledTake, taken.Mono);
            MarkDue(s);
            if (!current || !fresh)
            {
                return;
            }

            // the rule of evidence: late with the replay in its wait taken out, by the producer's clock
            long age = taken.Wall + _skew[(int)p] - it.Gen;
            long from = taken.Mono - age;
            long replay = 0;
            foreach (long[] span in s.Spans)
            {
                replay += Math.Max(0, Math.Min(span[1], taken.Mono) - Math.Max(span[0], from));
            }

            if (age - replay > _limit)
            {
                var key = new LaneKey(s.N, p);
                _lastGenuine[key] = Mono();
                LaneView? lane = _peek.Lane(s.N, p);
                GapView? gap = lane?.Gap;
                bool intoGap = gap != null && gap.FromLate;
                if (!_disabled[(int)p] && lane != null && !(lane.LateSet && lane.Genuine) && !intoGap)
                {
                    Violated(
                        "6 evidence",
                        "s" + s.N + " took " + it.Kind.Letter + it.Seq + " of " + p + " late by "
                        + age + " ms, " + replay + " ms of it replay: no genuine late start (late start "
                        + lane.LateSet + ")");
                }
            }
        }

        /// <summary>The owed messages whose telling delivery has been handled, with everything taken before it, are due.</summary>
        private void MarkDue(Sess s)
        {
            foreach (Owed o in s.Owed)
            {
                if (!o.Due && o.YTaken && s.SettledTake >= o.YAt)
                {
                    o.Due = true;
                    o.DueAt = _step;
                }
            }
        }
    }
}
