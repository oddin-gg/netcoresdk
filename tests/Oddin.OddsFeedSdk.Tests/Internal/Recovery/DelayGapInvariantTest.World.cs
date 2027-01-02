using System.Globalization;
using System.Text;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public partial class DelayGapInvariantTest
{
    private sealed record Kind(string Letter)
    {
        internal static readonly Kind Live = new("L");
        internal static readonly Kind Alive = new("A");
        internal static readonly Kind Replay = new("R");
        internal static readonly Kind Marker = new("M");
    }

    /// <summary>
    /// What a queue holds: a live message or an alive, stamped by its producer's clock when it was queued, or a replayed
    /// message or the snapshot complete of a request.
    /// </summary>
    private sealed record Item(int Seq, Kind Kind, long Producer, long Gen, long Enq, long Request);

    /// <summary>A delivery the session took, and its fact: posted once its handling is done.</summary>
    private sealed class Posted
    {
        internal Sess S { get; }
        internal Item Item { get; }
        internal Stamp Taken { get; }
        internal long Epoch { get; }
        internal long Done { get; set; }

        internal Posted(Sess s, Item item, Stamp taken, long epoch)
        {
            S = s;
            Item = item;
            Taken = taken;
            Epoch = epoch;
        }
    }

    /// <summary>
    /// A live message the session never got. It is due once the machine has been told: the first delivery of its
    /// producer behind it the session took has been handled, with everything taken before it, or the drop of a disabled
    /// producer's message, which the machine knows of by the disable; the loss of the queue makes every owed message
    /// due, as the gap it opens must reach back to what the full queue dropped before it.
    /// </summary>
    private sealed class Owed
    {
        internal long Producer { get; }
        internal long Gen { get; }
        internal long Enq { get; }
        internal int Seq { get; }
        internal bool ByDisable { get; }
        internal bool YTaken { get; set; }
        internal long YAt { get; set; }
        internal bool Due { get; set; }
        internal int DueAt { get; set; }

        internal Owed(long producer, long gen, long enq, int seq, bool byDisable)
        {
            Producer = producer;
            Gen = gen;
            Enq = enq;
            Seq = seq;
            ByDisable = byDisable;
        }
    }

    private sealed class Sess
    {
        internal int N { get; }
        internal bool TakesComplete { get; }
        internal int Limit { get; set; }
        internal Queue<Item> Queue { get; } = new();
        internal bool Bound { get; set; } = true;
        internal int Speed { get; set; } = 50;

        /// <summary>
        /// Whether the client's callback on a replayed message is slow: it runs into the next second, so the session
        /// spends that time on the replay, and what queues behind a long replay waits for it.
        /// </summary>
        internal bool SlowReplay { get; set; }

        /// <summary>The epoch of the queue bound now.</summary>
        internal long Epoch { get; set; }

        /// <summary>The message in the client's callback: its fact is not posted yet.</summary>
        internal Posted? Pump { get; set; }

        /// <summary>The time the session spent on replayed messages, as the rules count it: each from its take, 1 s at most.</summary>
        internal List<long[]> Spans { get; } = new();

        /// <summary>The stretches each replayed message was in the queue or in the callback.</summary>
        internal List<long[]> Involved { get; } = new();

        /// <summary>The replayed messages in the queue or in the callback now: seq to when queued.</summary>
        internal Dictionary<int, long> OpenInvolved { get; } = new();

        /// <summary>The latest take of a live message or an alive the machine handled: what was taken before is handled.</summary>
        internal long SettledTake { get; set; }

        /// <summary>The recoveries whose snapshot complete the session took, or whose replay it passed (low priority).</summary>
        internal HashSet<long> Reached { get; } = new();

        /// <summary>The recoveries any message of which the session dropped for a disabled producer.</summary>
        internal HashSet<long> Discarded { get; } = new();

        /// <summary>For a session that takes no snapshot completes: the last seq queued with each accepted recovery.</summary>
        internal Dictionary<long, int> ReachAt { get; } = new();

        /// <summary>The dispatcher's last discards told, as it remembers them.</summary>
        internal long[] Told { get; } = new long[8];

        internal int ToldNext { get; set; }

        internal List<Owed> Owed { get; } = new();

        internal Sess(int n, bool takesComplete, int limit)
        {
            N = n;
            TakesComplete = takesComplete;
            Limit = limit;
        }
    }

    /// <summary>
    /// A recovery the machine asked for. <c>Low</c> is the start of the API's stateful window as the request went
    /// out, by the producer's clock; <c>EdgeRule</c> says the oldest gap the request covers began before it, so that
    /// the request may skip the edge margin past <c>Low</c> too. <c>Served</c> are the sessions whose gap it covers: a
    /// session that takes no snapshot complete is not told of its completion by one, but loses to the window what the
    /// recovery leaves out of it all the same.
    /// </summary>
    private sealed record Request(
        long Id,
        long Producer,
        long After,
        long RequestedAt,
        bool Event,
        long Low,
        bool EdgeRule,
        HashSet<int> Served);

    private sealed record Answer(int At, long Id, long Producer, string Fate);

    private sealed record ResetTodo(Sess S, long Number);

    private sealed record LaneKey(int Session, long Producer);

    private sealed record LaneSnap(bool LateSet, long LateFrom, bool Genuine, List<long> LateAsked);

    /// <summary>
    /// An alive on the alive channel the alive dispatcher holds: its stamp, its receipt, and the producers' state
    /// changes as it was delivered.
    /// </summary>
    private sealed record HeldAlive(long Producer, long Gen, Stamp Received, long StateChanges);

    /// <summary>One run of the world.</summary>
    private sealed partial class World
    {
        private readonly Run _run;
        private readonly JavaRandom _rnd;
        private readonly Harness _h;
        private readonly RecoveryMachine _m;
        private readonly Peek _peek;
        private readonly long _limit;
        private readonly List<Sess> _sessions = new();

        /// <summary>By producer, how far its clock is ahead of the SDK's in a clocks run, behind for a negative one.</summary>
        private readonly long[] _skew = new long[3];

        /// <summary>The producers' stateful recovery window.</summary>
        private readonly long _window;

        /// <summary>
        /// By session, the recoveries whose replay, all of it or a part, went with a lost queue or was sent while the
        /// session's queue was not bound, by request id: the session misses what they sent from their start (rule 15).
        /// A completed recovery that reached the session clears them, unless the session discarded a part of it.
        /// </summary>
        private readonly Dictionary<Sess, Dictionary<long, Request>> _lostReplays = new();

        private int _seq;
        private int _step;
        private readonly List<string> _steps = new();
        private readonly List<string> _cur = new();

        /// <summary>The samples posted and not handled yet, in the order posted.</summary>
        private readonly Queue<Posted> _samples = new();

        private readonly List<Answer> _answers = new();
        private readonly Dictionary<long, Request> _requests = new();
        private readonly HashSet<long> _foreign = new();
        private readonly HashSet<long> _completed = new();

        /// <summary>By producer: disabled now, and until when it was last disabled (long.MaxValue while it is).</summary>
        private readonly bool[] _disabled = new bool[3];

        private readonly long[] _disabledTo = { long.MinValue, long.MinValue, long.MinValue };

        /// <summary>The producers disabled this second and enabled again before its tick.</summary>
        private readonly bool[] _blink = new bool[3];

        /// <summary>The alives on the alive channel delivered this second and handed to the machine at its end.</summary>
        private readonly List<HeldAlive> _heldAlives = new();

        private int _connDownAt;
        private readonly Dictionary<int, int> _reopenAt = new();
        private readonly List<ResetTodo> _resets = new();
        private int _resetsSeen;
        private long _refusals;
        private int _events;

        /// <summary>By producer, when the last recovery of delay gaps alone went out.</summary>
        private readonly Dictionary<long, long> _lastDelayOnly = new();

        /// <summary>When a delivery of the lane last waited longer than the limit with the replay in its wait taken out.</summary>
        private readonly Dictionary<LaneKey, long> _lastGenuine = new();

        private bool _calm;

        /// <summary>
        /// By lane, the delay recoveries of the calm end: when each went out, and its request id. A retry of one that did
        /// not complete is the same recovery.
        /// </summary>
        private readonly Dictionary<LaneKey, List<long[]>> _calmDelay = new();

        private readonly Dictionary<LaneKey, LaneSnap> _prevLanes = new();
        private readonly int[] _statusCount = new int[3];
        private readonly long[] _statusAt = new long[3];

        private string? _violation;

        internal World(Run run)
        {
            _run = run;
            _rnd = new JavaRandom(run.Seed);
            RecoverySettings settings = run.EagerNet ? Eager() : Harness.Settings();
            int windowMinutes = StatefulWindowMinutes;
            JavaRandom? windowRnd = null;
            if (run.ShortWindow)
            {
                // a random source of its own, so the other runs of the seed are what they were without it
                windowRnd = new JavaRandom(run.Seed ^ 0x3a11L);
                windowMinutes = ShortWindows[windowRnd.NextInt(ShortWindows.Length)];
            }

            _window = windowMinutes * 60_000L;
            _h = new Harness(settings, false, windowMinutes);
            _m = _h.Machine;
            _peek = new Peek(_m);
            _limit = settings.MaxInactivity.Ticks / TimeSpan.TicksPerMillisecond;
            if (run.Clocks)
            {
                // a random source of its own: the other runs of the seed draw what they drew without it
                var clockRnd = new JavaRandom(run.Seed ^ 0x5eedL);
                foreach (long p in Producers)
                {
                    _skew[(int)p] = (clockRnd.NextInt(81) - 40) * 1_000L;
                }

                if (windowRnd != null)
                {
                    foreach (long p in Producers)
                    {
                        if (windowRnd.NextInt(3) == 0)
                        {
                            // ahead of the SDK by about the window: from the window less the margin to the window and
                            // half a minute more, so that a start before the window lies past the SDK's clock
                            long margin = EdgeMargin(_window);
                            _skew[(int)p] = _window - margin
                                             + (long)(windowRnd.NextDouble() * (margin + 30_000));
                        }
                    }
                }
            }

            _h.OnRequest = OnRequest;
            int queueLimit = 70 + _rnd.NextInt(150);
            if (run.LowPriority())
            {
                _sessions.Add(new Sess(1, true, queueLimit));
                _sessions.Add(new Sess(2, false, queueLimit));
                _h.Open(new SessionInfo(1, MessageInterest.HighPriorityMessages, true));
                _h.Open(new SessionInfo(2, MessageInterest.LowPriorityMessages, false));
            }
            else
            {
                for (int n = 1; n <= 2; n++)
                {
                    _sessions.Add(new Sess(n, true, queueLimit));
                    _h.Open(new SessionInfo(n, MessageInterest.AllMessages, true));
                }
            }

            _h.Start();
            foreach (Sess s in _sessions)
            {
                s.Epoch = 1;
                _m.ChannelReopened(s.N, 1);
            }

            Note("open sessions 1 and 2" + (run.LowPriority() ? " (high, low priority)" : "") + ", queue limit "
                 + queueLimit + ", window " + _window / 60_000 + " min"
                 + (run.Clocks ? ", producer clocks off by " + _skew[1] + " and " + _skew[2] : ""));
        }

        private static RecoverySettings Eager()
        {
            RecoverySettings s = Harness.Settings();
            return s with { StaleLimit = TimeSpan.FromSeconds(40), StaleWindow = TimeSpan.FromSeconds(20) };
        }

        private void Note(string line)
        {
            _cur.Add(line);
        }

        private void Flush()
        {
            if (_cur.Count != 0)
            {
                _steps.Add(string.Create(
                    CultureInfo.InvariantCulture, $"{_step,4}: {string.Join("; ", _cur)}"));
                _cur.Clear();
            }
        }

        internal string StepList()
        {
            int from = 0;
            var b = new StringBuilder();
            if (Environment.GetEnvironmentVariable("RECOVERY_INVARIANT_VERBOSE") != "1" && _steps.Count > 400)
            {
                from = _steps.Count - 400;
                b.Append('(')
                    .Append(from)
                    .Append(" earlier steps left out; RECOVERY_INVARIANT_VERBOSE=1 prints them)\n");
            }

            for (int i = from; i < _steps.Count; i++)
            {
                b.Append(_steps[i]).Append('\n');
            }

            return b.ToString();
        }

        private long Mono()
        {
            return _h.FeedClock.MonoMillis();
        }

        /// <summary>The producer's clock now: the SDK's but in a clocks run.</summary>
        private long ProducerClock(long p)
        {
            return _h.Now() + _skew[(int)p];
        }

        private void Violated(string rule, string message)
        {
            if (_violation == null)
            {
                _violation = "step " + _step + ": rule " + rule + ": " + message;
            }
        }

        /// <summary>The run: the random steps, then a shutdown at a random step or a calm end.</summary>
        internal string? Play()
        {
            int shutdownAt = _rnd.NextInt(3) == 0 ? Steps / 3 + _rnd.NextInt(Steps * 2 / 3) : -1;
            for (_step = 1; _step <= Steps && _violation == null; _step++)
            {
                if (_step == shutdownAt)
                {
                    // the facts of the last second are partly queued as the feed closes
                    Disruptions();
                    Transport();
                    Produce();
                    Api();
                    foreach (Sess s in _sessions)
                    {
                        Consume(s);
                    }

                    EndBlinks();
                    HandOverAlives();
                    HandleSamples(_rnd.NextInt(_samples.Count + 1));
                    Shutdown();
                    Flush();
                    return _violation;
                }

                Second();
                Flush();
            }

            if (_violation != null)
            {
                return _violation;
            }

            // the calm end: every consumer fast, the API answers, nothing breaks
            _calm = true;
            Note("calm: consumers fast, the API answers, nothing breaks");
            foreach (Sess s in _sessions)
            {
                s.Speed = -1;
                // a session slow on replayed messages stays so, and no queue drops what a recovery sends it
                s.Limit = int.MaxValue;
            }

            foreach (long p in Producers)
            {
                if (_disabled[(int)p])
                {
                    Enable(p);
                }
            }

            int calmFrom = _step;
            for (; _violation == null; _step++)
            {
                Second();
                Flush();
                int lasted = _step - calmFrom + 1;
                if ((lasted >= CalmAtLeast && EverythingUp()) || lasted >= CalmAtMost)
                {
                    break;
                }
            }

            if (_violation == null)
            {
                CheckLiveness();
            }

            Flush();
            return _violation;
        }

        /// <summary>One second of the world.</summary>
        private void Second()
        {
            Disruptions();
            Transport();
            Produce();
            Api();
            foreach (Sess s in _sessions)
            {
                Consume(s);
            }

            EndBlinks();
            HandOverAlives();
            // the actor handles the samples queued before it looks at the clock, most of the time
            if (_rnd.NextInt(8) == 0 && _samples.Count != 0)
            {
                HandleSamples(_rnd.NextInt(_samples.Count));
            }
            else
            {
                HandleSamples(_samples.Count);
            }

            _h.Clock.Advance(TimeSpan.FromMilliseconds(1_000L - FloorMod(Mono(), 1_000L)));
            Call(_m.Tick);
            CheckAfterTick();
        }

        /// <summary>Enables the producers disabled this second and not enabled while the sessions took, before the tick.</summary>
        private void EndBlinks()
        {
            foreach (long p in Producers)
            {
                if (_blink[(int)p])
                {
                    _blink[(int)p] = false;
                    Enable(p);
                }
            }
        }

        /// <summary>
        /// Runs a fact through the machine, publishes the resume points as the actor does after every fact, and checks
        /// what must hold after every fact.
        /// </summary>
        private void Call(Action fact)
        {
            long failed = _h.Counters.Failed();
            long timedOut = _h.Counters.TimedOut();
            long refused = _refusals;
            fact();
            _m.PublishResumePoints();
            bool closing = _peek.Closing();
            foreach (long p in Producers)
            {
                long point = _peek.Published(p);
                if (!closing)
                {
                    CheckPoint(p, "the resume point", point);
                }

                if (_peek.LastAliveAt(p) == 0)
                {
                    continue;
                }

                foreach (Sess s in _sessions)
                {
                    LaneView? lane = _peek.Lane(s.N, p);
                    if (lane != null)
                    {
                        CheckPoint(p, "the checkpoint of session " + s.N, lane.Checkpoint);
                    }
                }
            }

            SeeCompletions();
            if (_h.Counters.Failed() - failed > (_refusals - refused) + (_h.Counters.TimedOut() - timedOut))
            {
                Violated("9 no failures from lateness", "a recovery failed with no refusal and no timeout behind it");
            }

            CheckLanes();
            CheckOwed();
        }

        /// <summary>Rule 12: no point lies after the producer's clock, nor after the SDK's.</summary>
        private void CheckPoint(long p, string what, long point)
        {
            if (point <= 0)
            {
                return;
            }

            long bound = Math.Min(ProducerClock(p), _h.Now());
            if (point > bound)
            {
                Violated(
                    "12 no point ahead",
                    what + " of " + p + ", " + point + ", is after the producer's clock or the" + " SDK's, "
                    + bound);
            }
        }

        /// <summary>The completed recoveries: one covers what the sessions it reached dropped, from its start to its request.</summary>
        private void SeeCompletions()
        {
            foreach (long p in Producers)
            {
                foreach (long id in _peek.Finished(p))
                {
                    if (_completed.Add(id))
                    {
                        Request? r = _requests.GetValueOrDefault(id);
                        if (r == null || r.Event)
                        {
                            continue;
                        }

                        foreach (Sess s in _sessions)
                        {
                            if (!s.Reached.Contains(id) && r.Served.Contains(s.N))
                            {
                                Cover(s, r, true);
                            }

                            if (s.Reached.Contains(id))
                            {
                                Cover(s, r, false);
                                if (!s.Discarded.Contains(r.Id))
                                {
                                    // what the session lost of the producer's replays is asked for again by this one;
                                    // a recovery the session discarded a part of covers nothing of what it dropped
                                    Dictionary<long, Request>? lost = _lostReplays.GetValueOrDefault(s);
                                    if (lost != null)
                                    {
                                        foreach (long key in lost
                                                     .Where(entry => entry.Value.Producer == r.Producer)
                                                     .Select(entry => entry.Key)
                                                     .ToList())
                                        {
                                            lost.Remove(key);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        /// <summary>
        /// What the completed recovery <c>r</c>, which reached the session, covers of what it was owed: what lay from
        /// its start to its request. What lay before the window's start, which the API holds nothing of, and, for a gap
        /// older than the window, what lay in the edge margin past it, is left out by the recovery as it was asked for
        /// (the documented cost of a gap older than the window): it is owed no more, and the rules below that look for a
        /// start kept for it look no further.
        /// </summary>
        private void Cover(Sess s, Request r, bool windowOnly)
        {
            if (s.Discarded.Contains(r.Id))
            {
                return;
            }

            long margin = EdgeMargin(_window);
            s.Owed.RemoveAll(o => o.Producer == r.Producer
                                  && o.Gen <= r.RequestedAt
                                  && ((!windowOnly && o.Gen >= r.After)
                                      || o.Gen < r.Low
                                      || (r.EdgeRule && o.Gen < r.Low + margin)));
        }
    }
}
