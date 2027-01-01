using System.Globalization;
using Oddin.OddsFeedSdk.Internal.Recovery;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public partial class DelayGapInvariantTest
{
    private sealed partial class World
    {
        // ---- what must hold

        /// <summary>Rule 1: every owed message is covered, or a start the machine keeps for its lane is at or before it.</summary>
        private void CheckOwed()
        {
            foreach (Sess s in _sessions)
            {
                if (s.Owed.Count == 0)
                {
                    continue;
                }

                LaneView? pre = _peek.Lane(s.N, Pre);
                LaneView? live = _peek.Lane(s.N, Live);
                long preGap = _peek.TrackGapFrom(Pre);
                long liveGap = _peek.TrackGapFrom(Live);
                foreach (Owed o in s.Owed)
                {
                    if (!o.Due || (!o.ByDisable && DisabledSince(o.Producer, o.Enq)))
                    {
                        continue;
                    }

                    LaneView? lane = o.Producer == Pre ? pre : live;
                    if (lane == null)
                    {
                        continue;
                    }

                    long trackGap = o.Producer == Pre ? preGap : liveGap;
                    GapView? gap = lane.Gap;
                    bool covered = lane.Start <= o.Gen
                                   || (gap != null && gap.From <= o.Gen)
                                   || (trackGap != -1 && trackGap <= o.Gen)
                                   // a disabled start covers only while the producer is disabled: its enable is a gap
                                   || (_disabled[(int)o.Producer] && lane.DisabledFrom <= o.Gen);
                    if (!covered)
                    {
                        Violated(
                            "1 owed or covered",
                            "s" + s.N + " lost L" + o.Seq + " of " + o.Producer + " (generated "
                            + o.Gen + ", due since step " + o.DueAt
                            + "): no start of its lane is at or before it"
                            + " (start " + lane.Start + ", late " + lane.LateSet + ")");
                        return;
                    }
                }
            }
        }

        /// <summary>
        /// Rules 4, 5 and 7: a late start moves only earlier and goes only into a gap, or ends with a spell that was
        /// not genuine; genuine is sticky; the state is bounded.
        /// </summary>
        private void CheckLanes()
        {
            if (_peek.Closing())
            {
                return;
            }

            foreach (Sess s in _sessions)
            {
                int size = _peek.StateSize(s.N);
                if (size > 64)
                {
                    Violated("7 bounded", "session " + s.N + " keeps " + size + " entries");
                }

                foreach (long p in Producers)
                {
                    LaneView? lane = _peek.Lane(s.N, p);
                    if (lane == null)
                    {
                        continue;
                    }

                    var key = new LaneKey(s.N, p);
                    var now = new LaneSnap(lane.LateSet, lane.LateFrom, lane.Genuine, lane.LateAskedStarts);
                    _prevLanes.TryGetValue(key, out LaneSnap? prev);
                    _prevLanes[key] = now;
                    if (prev == null || !prev.LateSet)
                    {
                        continue;
                    }

                    GapView? gap = lane.Gap;
                    bool intoGap = gap != null && gap.From <= prev.LateFrom;
                    if (now.LateSet && now.LateFrom > prev.LateFrom)
                    {
                        Violated(
                            "4 starts only earlier",
                            "lane " + p + " of session " + s.N + ": the late start moved" + " later, "
                            + prev.LateFrom + " to " + now.LateFrom);
                    }
                    else if (!now.LateSet && !intoGap && prev.Genuine)
                    {
                        Violated(
                            "4 starts only earlier",
                            "lane " + p + " of session " + s.N + ": a genuine late start" + " from "
                            + prev.LateFrom + " went into no gap");
                    }
                    else if (gap != null && !now.LateSet && intoGap && prev.Genuine)
                    {
                        // what the late start kept of the recoveries it may hold goes with it: the recovery that covers
                        // the gap asks again from no later than the earliest of them inside the window (rule 14), which
                        // the gap must know of (it keeps the last eight); a full snapshot has no start to ask from
                        foreach (long at in prev.LateAsked)
                        {
                            if (at != 0
                                && gap.From != 0
                                && !gap.Asked.Contains(at)
                                && gap.Asked.Count < Peek.StartsKept)
                            {
                                Violated(
                                    "4 starts only earlier",
                                    "lane " + p + " of session " + s.N + ": the late start from " + prev.LateFrom
                                    + " went into a gap that does not ask again from " + at
                                    + ", where a recovery it may hold started (the gap asks from "
                                    + ListText(gap.Asked) + ")");
                            }
                        }
                    }
                    else if (now.LateSet && prev.Genuine && !now.Genuine)
                    {
                        Violated(
                            "5 genuine sticky",
                            "lane " + p + " of session " + s.N + ": genuine cleared with the" + " start kept");
                    }
                }
            }
        }

        /// <summary>
        /// Rule 3: a producer that is up has no lane with a late start or a gap. Not one disabled since its status last
        /// changed: the machine tells no status of a disabled producer, and one enabled again keeps the status it had
        /// until its recovery completes.
        /// </summary>
        private void CheckAfterTick()
        {
            foreach (long p in Producers)
            {
                int i = (int)p;
                int changes = _h.StatusesOf(p).Count;
                if (changes != _statusCount[i])
                {
                    _statusCount[i] = changes;
                    _statusAt[i] = Mono();
                }

                if (_h.Producers.IsProducerDown(p)
                    || !_h.Producers.IsProducerEnabled(p)
                    || DisabledSince(p, _statusAt[i]))
                {
                    continue;
                }

                foreach (Sess s in _sessions)
                {
                    LaneView? lane = _peek.Lane(s.N, p);
                    GapView? gap = lane?.Gap;
                    if (lane != null && (lane.LateSet || (gap != null && !gap.PendingReset)))
                    {
                        Violated(
                            "3 up means nothing owed",
                            "producer " + p + " is up with session " + s.N + "'s lane" + " late " + lane.LateSet
                            + " or with a gap " + (lane.Gap != null));
                    }
                }
            }
        }

        /// <summary>Whether every producer is up, with no lane late or with a gap: the calm end may stop.</summary>
        private bool EverythingUp()
        {
            foreach (long p in Producers)
            {
                if (_h.Producers.IsProducerDown(p))
                {
                    return false;
                }

                foreach (Sess s in _sessions)
                {
                    LaneView? lane = _peek.Lane(s.N, p);
                    if (lane != null && (lane.LateSet || lane.Gap != null))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        /// <summary>Rules 10 and 11, at the calm end.</summary>
        private void CheckLiveness()
        {
            foreach (long p in Producers)
            {
                if (_h.Producers.IsProducerDown(p))
                {
                    ProducerStatusChange? last = _h.LastStatus(p);
                    Violated(
                        "10 liveness",
                        "producer " + p + " is still down after the calm end ("
                        + (last == null ? "never up" : CauseName(last.Cause)) + ")");
                }

                foreach (Sess s in _sessions)
                {
                    LaneView? lane = _peek.Lane(s.N, p);
                    if (lane != null && (lane.LateSet || lane.Gap != null))
                    {
                        Violated(
                            "10 liveness",
                            "session " + s.N + "'s lane of " + p + " keeps a late start " + lane.LateSet
                            + " or a gap " + (lane.Gap != null));
                    }

                    var key = new LaneKey(s.N, p);
                    long genuineAt = _lastGenuine.GetValueOrDefault(key, long.MinValue);
                    long after = 0;
                    if (_calmDelay.TryGetValue(key, out List<long[]>? asked))
                    {
                        foreach (long[] one in asked)
                        {
                            if (one[0] > genuineAt)
                            {
                                after++;
                            }
                        }
                    }

                    if (after > 1)
                    {
                        Violated(
                            "11 no loop",
                            after + " delay recoveries of session " + s.N + "'s lane of " + p
                            + " in the calm end after its last genuine lateness");
                    }
                }
            }
        }

        /// <summary>
        /// The feed closes: the machine is told it is closing, the samples still queued are dropped (the actor reads
        /// them for a late one, which only takes the point further back), and the sessions close. Rule 2: the resume
        /// point published is at or before every message owed that the machine was told of.
        /// </summary>
        private void Shutdown()
        {
            Note("shutdown with " + _samples.Count + " samples queued, which the close drops");
            Call(_m.Closing);
            _samples.Clear();
            foreach (Sess s in _sessions)
            {
                Call(() => _m.SessionClosed(s.N));
            }

            _m.Close();
            _m.PublishResumePoints();
            foreach (Sess s in _sessions)
            {
                foreach (Owed o in s.Owed)
                {
                    if (!o.Due || (!o.ByDisable && DisabledSince(o.Producer, o.Enq)))
                    {
                        continue;
                    }

                    long point = _peek.Published(o.Producer);
                    if (point != -1 && point > o.Gen)
                    {
                        Violated(
                            "2 resume point",
                            "shutdown: the resume point of " + o.Producer + ", " + point + ", is past L" + o.Seq
                            + " lost by session " + s.N + " (generated " + o.Gen + ")");
                    }
                }
            }
        }

        /// <summary>A list of numbers as Java's <c>List.toString</c> writes it.</summary>
        private static string ListText(List<long> list)
            => "[" + string.Join(", ", list.Select(value => value.ToString(CultureInfo.InvariantCulture))) + "]";

        /// <summary>A status cause as Java's enum constant name writes it.</summary>
        private static string CauseName(StatusCause cause) => cause switch
        {
            StatusCause.Starting => "STARTING",
            StatusCause.FirstRecoveryCompleted => "FIRST_RECOVERY_COMPLETED",
            StatusCause.RecoveryCompleted => "RECOVERY_COMPLETED",
            StatusCause.DelayStabilized => "DELAY_STABILIZED",
            StatusCause.Unsubscribed => "UNSUBSCRIBED",
            StatusCause.AliveIntervalViolation => "ALIVE_INTERVAL_VIOLATION",
            StatusCause.ProcessingDelay => "PROCESSING_DELAY",
            StatusCause.ConnectionLost => "CONNECTION_LOST",
            StatusCause.ChannelLost => "CHANNEL_LOST",
            StatusCause.SessionOpened => "SESSION_OPENED",
            StatusCause.SafetyNetReset => "SAFETY_NET_RESET",
            StatusCause.RecoveryFailed => "RECOVERY_FAILED",
            StatusCause.RecoveryDiscarded => "RECOVERY_DISCARDED",
            StatusCause.EnabledAgain => "ENABLED_AGAIN",
            _ => cause.ToString()
        };
    }
}
