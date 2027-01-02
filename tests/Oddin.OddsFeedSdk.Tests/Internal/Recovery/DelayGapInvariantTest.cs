using System.Globalization;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// A randomized test of the delay gap and the rules around it, against a model of what really happens to each
/// session's queue.
/// </summary>
/// <remarks>
/// <para>
/// The model is a queue with a length limit that drops its head when full, live traffic, alives, the replays and
/// snapshot completes of the recoveries the machine asks for and of other clients' recoveries, and the order in
/// which the facts of what a session took reach the machine. The dispatcher hands one delivery at a time to the
/// client and posts its fact once the callback is done, so an alive is never taken while a message is unsettled;
/// the samples queue behind the essential facts, which the actor handles first. Each run is a random sequence of
/// deliveries on time, late and replayed, consumers that slow down and stall, or spend a second in the callback of
/// each replayed message, alives, refusals, answers that never come, snapshot completes that never come, timeouts,
/// event recoveries, lost channels, lost connections, the safety net's resets made and not made, producers disabled
/// and enabled (for long, or between two ticks), unsubscribed alives, ticks, and a shutdown at any step or a calm
/// end, in which every consumer is fast but for its replayed messages, the API answers, and no queue drops
/// anything. A third of the alives on the alive channel reach the machine at the end of their second, as the alive
/// dispatcher and the actor hand them over: each counts in the enable epoch its producer had as it was delivered,
/// and one delivered while the producer was disabled, or before a disable and an enable, is dropped. A recovery's
/// replay grows with the time it covers, so that what queues behind it can be late for the replay alone. A quarter
/// of the seeds run a high-priority session beside a low-priority one, which takes no snapshot completes; the
/// others two sessions that receive everything. The machine runs as the actor runs it, with no actor thread; what
/// the test reads of its state it reads by reflection.
/// </para>
/// <para>
/// Each seed also runs with the producers' stateful recovery window of one, two, three or five minutes instead of
/// three days (a drawn one, from a random source of its own), so that the silences of the API, its refusals and its
/// slow retries leave gaps older than the window: the clamp of a recovery's start to the window, the edge margin,
/// and the retry from where a recovery that a session may hold asked are reached. In a run with clocks off, one
/// producer in three is ahead of the SDK by about its window, where a start before the window is asked for from the
/// margin past the window's start, after the SDK's clock.
/// </para>
/// <para>
/// After every fact, and after every tick, the rules below are checked:
/// </para>
/// <list type="number">
/// <item><description>
/// Owed or covered: every live message a queue dropped, lost with its queue, or a session dropped for a disabled
/// producer, is covered by a completed recovery the session took the snapshot complete of (for a low-priority
/// session, whose queue it passed), or by a start the machine keeps for its lane - its start, its gap, the
/// producer's gap, or, only while the producer is disabled, its disabled start - once the machine has been told of
/// it: a delivery of the producer behind it handled, or the loss. <b>The premise:</b> a message dropped from a
/// queue after it waited no longer than the maximum inactivity plus 15 s is not checked (the delay gap starts at a
/// lateness above the maximum inactivity, and the alives' interval is the margin), nor one with replay traffic in
/// its wait, nor one whose producer was disabled since it was queued.
/// </description></item>
/// <item><description>
/// Resume point: at a shutdown, the published resume point is at or before every message owed.
/// </description></item>
/// <item><description>
/// Up means nothing owed: a producer reported up has no lane with a late start or a gap, but a reset's not made.
/// </description></item>
/// <item><description>
/// Starts only earlier: a late start moves only earlier, and leaves only into a gap, or as a spell that was not
/// genuine; into a gap it takes the starts of the recoveries it may hold that it asked from
/// (<c>Lane.lateAsked</c>), which the gap asks again from.
/// </description></item>
/// <item><description>
/// Genuine is sticky while the start is kept.
/// </description></item>
/// <item><description>
/// Evidence: a live delivery or an alive that waited longer than the limit with the time its session spent on
/// replayed messages in its wait (at most 1 s each, as the rules count it) taken out leaves a genuine late start,
/// or a gap the lateness opened.
/// </description></item>
/// <item><description>
/// Bounded: a session keeps few replay episodes and jumps.
/// </description></item>
/// <item><description>
/// Pacing: a recovery of nothing but delay gaps goes out at most once per three maximum inactivities per producer,
/// and never while one of its lanes is late.
/// </description></item>
/// <item><description>
/// No failures from lateness: no recovery fails without a refusal or a timeout behind it.
/// </description></item>
/// <item><description>
/// Liveness: at a calm end every producer is up, with no lane late or with a gap.
/// </description></item>
/// <item><description>
/// No loop: at a calm end, at most one delay recovery per lane after its last genuine lateness; a retry of one that
/// did not complete counts with it.
/// </description></item>
/// <item><description>
/// No point ahead: no resume point, checkpoint or recovery start lies after the producer's clock or the SDK's, but
/// for a producer ahead of the SDK by about its window, whose start before the window is asked for from the margin
/// past the window's start.
/// </description></item>
/// <item><description>
/// No start before the window: the API refuses one.
/// </description></item>
/// <item><description>
/// No skip inside the window: a recovery starts after no start inside the window of a gap it covers, or of a
/// recovery that gap asks for again; only a gap that began before the window, whose edge margin is the documented
/// cost, is asked for from past its start.
/// </description></item>
/// <item><description>
/// No skip of a lost replay: a recovery starts after no start inside the window of a recovery whose replay a
/// session it waits for lost with its queue, or was sent while its queue was not bound, that lies at or after the
/// start of that session's gap it covers, and that no completed recovery has reached the session since (one the
/// session discarded a part of does not count). See <see cref="World.CheckLostReplay"/>.
/// </description></item>
/// </list>
/// <para>
/// A message of a recovery's own that the window left out (before its start, or in the edge margin past it for a
/// gap older than the window) is owed no more once the recovery completes: the API holds nothing of the first, and
/// the second is the cost of such a gap.
/// </para>
/// <para>
/// Not modelled: what the actor does as it closes, which reads the samples
/// still queued and looks at the quiet lanes (the close modelled is the machine's alone, without them); a sample of a live message or an alive lost to a full actor queue;
/// a recovery whose replay the queue limit cut while its snapshot complete got through, which counts as covering; a
/// session opened or closed while the feed runs; a step of the wall clock.
/// </para>
/// <para>
/// Sixteen seeds, each in eight variants (four with the window of three days, four with the short one), and the
/// named runs below, run in the normal build; <c>RECOVERY_INVARIANT_SEEDS</c> more
/// (60 unless it says otherwise) from <c>RECOVERY_INVARIANT_FIRST_SEED</c> (1000). A job of its own in CI runs 2,000. <c>RECOVERY_INVARIANT_VERBOSE=1</c> prints the whole step list of a failing run, not only its
/// last 400 seconds.
/// </para>
/// </remarks>
public partial class DelayGapInvariantTest
{
    private const int FixedSeeds = 16;

    /// <summary>
    /// The fixed seeds, each with the safety net as configured by default and with an eager one that resets often (a
    /// stale limit of 40 s for a window of 20 s), so that its recoveries meet refusals, lost channels and late lanes;
    /// each with the producers' clocks the SDK's, and off from it by a steady offset of up to 40 s either way.
    /// </summary>
    public static IEnumerable<object[]> FixedRuns()
    {
        for (long seed = 1; seed <= FixedSeeds; seed++)
        {
            foreach (Run run in Run.Variants(seed))
            {
                yield return new object[] { run };
            }
        }
    }

    /// <summary>
    /// More seeds: <c>RECOVERY_INVARIANT_SEEDS</c> of them from <c>RECOVERY_INVARIANT_FIRST_SEED</c>, so that
    /// jobs side by side can share them out.
    /// </summary>
    public static IEnumerable<object[]> MoreRuns()
    {
        long seeds = PositiveVariable("RECOVERY_INVARIANT_SEEDS", 60);
        long first = PositiveVariable("RECOVERY_INVARIANT_FIRST_SEED", 1000);
        for (long seed = first; seed < first + seeds; seed++)
        {
            foreach (Run run in Run.Variants(seed))
            {
                yield return new object[] { run };
            }
        }
    }

    private static long PositiveVariable(string name, long otherwise)
    {
        string? raw = Environment.GetEnvironmentVariable(name);
        if (raw == null)
        {
            return otherwise;
        }

        if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) || value <= 0)
        {
            throw new InvalidOperationException(name + " must be a positive number, was '" + raw + "'");
        }

        return value;
    }

    /// <summary>
    /// Runs that broke a rule while the model was built, named by what broke. Each was the model's fault, not the
    /// machine's, but the last: it is the machine's, and the reset keeps the starts since; each must keep the rules
    /// now.
    /// </summary>
    public static IEnumerable<TheoryDataRow<Run>> RegressionRuns()
    {
        yield return new TheoryDataRow<Run>(new Run(105, false, false))
        {
            TestDisplayName = "a delay recovery whose snapshot complete the queue limit dropped timed out, and its retry"
                              + " counted as a second recovery"
        };
        yield return new TheoryDataRow<Run>(new Run(2028, false, false))
        {
            TestDisplayName = "a session slow on replayed messages lost the snapshot completes of the calm end to its queue"
                              + " limit, and the cap's cool-down outlasted the calm end"
        };
        yield return new TheoryDataRow<Run>(new Run(1359, true, true))
        {
            TestDisplayName = "a safety net's reset dropped the starts a lane's late start asked from, which the gap it left"
                              + " asks again from, so a recovery after the reset could start past them"
        };
    }

    [Theory]
    [MemberData(nameof(FixedRuns))]
    public void ARandomRunKeepsTheRules(Run run)
    {
        run.Check();
    }

    [Theory]
    [MemberData(nameof(RegressionRuns))]
    public void ARunThatBrokeARuleKeepsThemNow(Run run)
    {
        run.Check();
    }

    /// <summary>
    /// A recovery a session discarded a part of keeps the record of a replay the session lost earlier, so rule 15
    /// still sees a later recovery that starts past it; one the session took whole clears the record.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALostReplayIsKeptOnlyWhenTheRecoveryWasDiscarded(bool discarded)
    {
        var world = new World(new Run(1, false, false));
        world.ScriptedLostReplay(discarded);
    }

    [Theory]
    [MemberData(nameof(MoreRuns))]
    public void MoreRandomRunsKeepTheRules(Run run)
    {
        run.Check();
    }

    /// <summary>
    /// One run: a seed, the safety net's settings, whether the producers' clocks are off from the SDK's, and whether
    /// the producers' stateful recovery window is a few minutes long instead of three days. A quarter of the seeds run a
    /// low-priority session beside a high-priority one.
    /// </summary>
    public sealed record Run(long Seed, bool EagerNet, bool Clocks, bool ShortWindow)
    {
        public Run(long seed, bool eagerNet, bool clocks)
            : this(seed, eagerNet, clocks, false)
        {
        }

        public static IEnumerable<Run> Variants(long seed)
        {
            foreach (bool shortWindow in new[] { false, true })
            {
                yield return new Run(seed, false, false, shortWindow);
                yield return new Run(seed, true, false, shortWindow);
                yield return new Run(seed, false, true, shortWindow);
                yield return new Run(seed, true, true, shortWindow);
            }
        }

        public bool LowPriority() => FloorMod(Seed, 4) == 3;

        public void Check()
        {
            var world = new World(this);
            string? violation = world.Play();
            if (violation != null)
            {
                Assert.Fail(this + ": " + violation + "\n" + world.StepList());
            }
        }

        public override string ToString()
        {
            return "seed " + Seed + (EagerNet ? ", eager net" : "") + (Clocks ? ", clocks off" : "")
                   + (ShortWindow ? ", short window" : "") + (LowPriority() ? ", low priority" : "");
        }
    }

    // ---- the model

    private static readonly long[] Producers = { Pre, Live };

    private const long Pre = Harness.Pre;
    private const long Live = Harness.Live;

    /// <summary>
    /// How far past the window's start a recovery of a gap older than the window may start: a minute, at most a quarter
    /// of the window.
    /// </summary>
    private static long EdgeMargin(long window)
        => Math.Min(TimeSpan.FromMinutes(1).Ticks / TimeSpan.TicksPerMillisecond, window / 4);

    /// <summary>How many deliveries a session takes a second; -1 takes all, 0 stalls in the callback it is in.</summary>
    private static readonly int[] Speeds = { -1, 50, 4, 2, 1, 1, 0, 0 };

    /// <summary>The stateful recovery window of the normal runs, and of the short window's: one, two, three or five minutes.</summary>
    private const int StatefulWindowMinutes = 4320;

    private static readonly int[] ShortWindows = { 1, 2, 3, 5 };

    private const int Steps = 900;
    private const int CalmAtLeast = 8 * 60;
    private const int CalmAtMost = 20 * 60;
    private const long Hour = 3_600_000L;

    /// <summary>The premise of rule 1: a message dropped after waiting no longer than the maximum inactivity and this is not checked.</summary>
    private const long Premise = 15_000L;

    private static long FloorMod(long x, long y)
    {
        long r = x % y;
        return r < 0 ? r + y : r;
    }
}
