using System.Collections;
using System.Reflection;
using Oddin.OddsFeedSdk.Internal.Recovery;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public partial class DelayGapInvariantTest
{
    // ---- what the test reads of the machine's state

    /// <summary>A gap, as the test reads it; <c>Asked</c> are the starts of the recoveries it asks for again.</summary>
    private sealed record GapView(
        long From,
        long Seq,
        bool PendingReset,
        bool OnlyLate,
        bool FromLate,
        bool AfterReset,
        List<long> Asked);

    /// <summary>A lane, as the test reads it; <c>Start</c> is where a recovery would have to start for it to miss nothing.</summary>
    private sealed record LaneView(
        long Checkpoint,
        GapView? Gap,
        long DisabledFrom,
        bool LateSet,
        long LateFrom,
        bool Genuine,
        long Age,
        long Start,
        List<long> LateAskedStarts);

    /// <summary>Reads the machine's private state by reflection: the test is in the machine's package, but not in its class.</summary>
    private sealed class Peek
    {
        private static readonly Type SessionType = Nested("SessionState");
        private static readonly Type LaneType = Nested("Lane");
        private static readonly Type TrackType = Nested("Track");
        private static readonly Type GapType = Nested("Gap");
        private static readonly Type ActiveType = Nested("Active");
        private static readonly Type FinishedType = Nested("Finished");
        private static readonly Type StartsType = Nested("Starts");

        private static readonly FieldInfo SessionsField = Field(typeof(RecoveryMachine), "_sessions");
        private static readonly FieldInfo TracksField = Field(typeof(RecoveryMachine), "_tracks");
        private static readonly FieldInfo ClosingField = Field(typeof(RecoveryMachine), "_closing");
        private static readonly FieldInfo LanesField = Field(SessionType, "Lanes");
        private static readonly FieldInfo ReplayedField = Field(SessionType, "Replayed");
        private static readonly FieldInfo CheckpointField = Field(LaneType, "Checkpoint");
        private static readonly FieldInfo LaneGapField = Field(LaneType, "LaneGap");
        private static readonly FieldInfo DisabledFromField = Field(LaneType, "DisabledFrom");
        private static readonly FieldInfo LateSetField = Field(LaneType, "LateSet");
        private static readonly FieldInfo LateFromField = Field(LaneType, "LateFrom");
        private static readonly FieldInfo GenuineField = Field(LaneType, "Genuine");
        private static readonly FieldInfo LateAskedField = Field(LaneType, "LateAsked");
        private static readonly FieldInfo AgeField = Field(LaneType, "Age");
        private static readonly FieldInfo JumpsField = Field(LaneType, "Jumps");
        private static readonly FieldInfo GapFromField = Field(GapType, "From");
        private static readonly FieldInfo GapSeqField = Field(GapType, "Seq");
        private static readonly FieldInfo PendingResetField = Field(GapType, "PendingReset");
        private static readonly FieldInfo OnlyLateField = Field(GapType, "OnlyLate");
        private static readonly FieldInfo FromLateField = Field(GapType, "FromLate");
        private static readonly FieldInfo AfterResetField = Field(GapType, "AfterReset");
        private static readonly FieldInfo AskedField = Field(GapType, "Asked");
        private static readonly FieldInfo StartsValuesField = Field(StartsType, "_values");

        /// <summary>How many starts a <c>Starts</c> keeps: past them the earliest goes.</summary>
        internal static readonly int StartsKept = (int)GetStatic(Field(StartsType, "Kept"));

        private static readonly FieldInfo TrackGapField = Field(TrackType, "ProducerGap");
        private static readonly FieldInfo ActiveField = Field(TrackType, "ActiveRecovery");
        private static readonly FieldInfo FinishedField = Field(TrackType, "FinishedList");
        private static readonly FieldInfo PublishedField = Field(TrackType, "Published");
        private static readonly FieldInfo LastAliveAtField = Field(TrackType, "LastAliveAt");
        private static readonly FieldInfo CoversField = Field(ActiveType, "Covers");
        private static readonly FieldInfo RequestedAtField = Field(ActiveType, "RequestedAt");
        private static readonly FieldInfo AwaitedField = Field(ActiveType, "Awaited");
        private static readonly MethodInfo LaneStartMethod = Method(typeof(RecoveryMachine), "LaneStart", LaneType);
        private static readonly MethodInfo CurrentMethod =
            Method(typeof(RecoveryMachine), "Current", SessionType, typeof(long));
        private static readonly MethodInfo OffsetFreshMethod =
            Method(typeof(RecoveryMachine), "OffsetFresh", TrackType, typeof(long));
        private static readonly MethodInfo QuietMethod =
            Method(typeof(RecoveryMachine), "Quiet", TrackType, LaneType, typeof(long));
        private static readonly MethodInfo FinishedIdMethod = PropertyGetter(FinishedType, "RequestId");

        private readonly RecoveryMachine _m;

        internal Peek(RecoveryMachine m)
        {
            _m = m;
        }

        private static Type Nested(string name)
            => typeof(RecoveryMachine).GetNestedType(name, BindingFlags.Public | BindingFlags.NonPublic)
               ?? throw new InvalidOperationException("no type " + name);

        private static FieldInfo Field(Type type, string name)
            => type.GetField(
                   name,
                   BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
               ?? throw new InvalidOperationException("no field " + name);

        private static MethodInfo Method(Type type, string name, params Type[] parameters)
            => type.GetMethod(
                   name,
                   BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static,
                   null,
                   parameters,
                   null)
               ?? throw new InvalidOperationException("no method " + name);

        private static MethodInfo PropertyGetter(Type type, string name)
        {
            PropertyInfo property = type.GetProperty(
                                        name,
                                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                        | BindingFlags.Static)
                                    ?? throw new InvalidOperationException("no property " + name);
            return property.GetMethod ?? throw new InvalidOperationException("no getter " + name);
        }

        private static object? Get(FieldInfo field, object owner)
        {
            return field.GetValue(owner);
        }

        private static long GetLong(FieldInfo field, object owner)
            => (long)RequireNonNull(Get(field, owner), field.Name);

        private static bool GetBoolean(FieldInfo field, object owner)
            => (bool)RequireNonNull(Get(field, owner), field.Name);

        private static object GetStatic(FieldInfo field)
            => RequireNonNull(field.GetValue(null), field.Name);

        private static object RequireNonNull(object? value, string name)
            => value ?? throw new InvalidOperationException("no value " + name);

        private static object Invoke(MethodInfo method, object? owner, params object[] arguments)
        {
            try
            {
                return RequireNonNull(method.Invoke(owner, arguments), method.Name);
            }
            catch (TargetInvocationException e)
            {
                throw new InvalidOperationException(e.InnerException?.Message ?? e.Message, e.InnerException ?? e);
            }
        }

        private object? Session(int id)
        {
            var sessions = (IDictionary)RequireNonNull(Get(SessionsField, _m), "_sessions");
            return sessions.Contains(id) ? sessions[id] : null;
        }

        private object? RawLane(int id, long producer)
        {
            object? session = Session(id);
            if (session == null)
            {
                return null;
            }

            var lanes = (IDictionary)RequireNonNull(Get(LanesField, session), "Lanes");
            return lanes.Contains(producer) ? lanes[producer] : null;
        }

        private object Track(long producer)
        {
            var tracks = (IDictionary)RequireNonNull(Get(TracksField, _m), "_tracks");
            if (!tracks.Contains(producer))
            {
                throw new InvalidOperationException("no track " + producer);
            }

            return RequireNonNull(tracks[producer], "track " + producer);
        }

        internal bool Closing()
        {
            return GetBoolean(ClosingField, _m);
        }

        internal LaneView? Lane(int id, long producer)
        {
            object? lane = RawLane(id, producer);
            if (lane == null)
            {
                return null;
            }

            return new LaneView(
                GetLong(CheckpointField, lane),
                View(Get(LaneGapField, lane)),
                GetLong(DisabledFromField, lane),
                GetBoolean(LateSetField, lane),
                GetLong(LateFromField, lane),
                GetBoolean(GenuineField, lane),
                GetLong(AgeField, lane),
                (long)Invoke(LaneStartMethod, null, lane),
                StartsOf(RequireNonNull(Get(LateAskedField, lane), "LateAsked")));
        }

        private static GapView? View(object? gap)
        {
            return gap == null
                ? null
                : new GapView(
                    GetLong(GapFromField, gap),
                    GetLong(GapSeqField, gap),
                    GetBoolean(PendingResetField, gap),
                    GetBoolean(OnlyLateField, gap),
                    GetBoolean(FromLateField, gap),
                    GetBoolean(AfterResetField, gap),
                    StartsOf(RequireNonNull(Get(AskedField, gap), "Asked")));
        }

        private static List<long> StartsOf(object starts)
        {
            var values = (long[])RequireNonNull(Get(StartsValuesField, starts), "_values");
            return values.ToList();
        }

        /// <summary>The producer's own gap, or null for none.</summary>
        internal GapView? TrackGap(long producer)
        {
            return View(Get(TrackGapField, Track(producer)));
        }

        /// <summary>Where the producer's own gap starts, or -1 for none.</summary>
        internal long TrackGapFrom(long producer)
        {
            GapView? gap = TrackGap(producer);
            return gap == null ? -1 : gap.From;
        }

        /// <summary>The sessions whose snapshot complete the producer's recovery in flight waits for.</summary>
        internal HashSet<int> Awaited(long producer)
        {
            var ids = new HashSet<int>();
            object active = RequireNonNull(Get(ActiveField, Track(producer)), "ActiveRecovery");
            var awaited = (IEnumerable)RequireNonNull(Get(AwaitedField, active), "Awaited");
            foreach (object id in awaited)
            {
                ids.Add((int)id);
            }

            return ids;
        }

        internal long ActiveCovers(long producer)
        {
            return GetLong(CoversField, RequireNonNull(Get(ActiveField, Track(producer)), "ActiveRecovery"));
        }

        internal long ActiveRequestedAt(long producer)
        {
            return GetLong(RequestedAtField, RequireNonNull(Get(ActiveField, Track(producer)), "ActiveRecovery"));
        }

        /// <summary>The request ids of the producer's last completed recoveries, newest first.</summary>
        internal List<long> Finished(long producer)
        {
            var ids = new List<long>();
            var finished = (IEnumerable)RequireNonNull(Get(FinishedField, Track(producer)), "FinishedList");
            foreach (object one in finished)
            {
                ids.Add((long)Invoke(FinishedIdMethod, one));
            }

            return ids;
        }

        internal long Published(long producer)
        {
            return GetLong(PublishedField, Track(producer));
        }

        internal long LastAliveAt(long producer)
        {
            return GetLong(LastAliveAtField, Track(producer));
        }

        internal bool OffsetFresh(long producer, long mono)
        {
            return (bool)Invoke(OffsetFreshMethod, _m, Track(producer), mono);
        }

        internal bool Quiet(int id, long producer, long mono)
        {
            object? lane = RawLane(id, producer);
            return lane != null && (bool)Invoke(QuietMethod, _m, Track(producer), lane, mono);
        }

        /// <summary>Whether a delivery of the queue of <c>epoch</c> is evidence of the session's current queue.</summary>
        internal bool Current(int id, long epoch)
        {
            object? session = Session(id);
            return session != null && (bool)Invoke(CurrentMethod, null, session, epoch);
        }

        /// <summary>The entries a session and its lanes keep that could grow: replay episodes and jumps.</summary>
        internal int StateSize(int id)
        {
            object? session = Session(id);
            if (session == null)
            {
                return 0;
            }

            int n = ((ReplayTime)RequireNonNull(Get(ReplayedField, session), "Replayed")).Episodes();
            var lanes = (IDictionary)RequireNonNull(Get(LanesField, session), "Lanes");
            foreach (object lane in lanes.Values)
            {
                n += ((ICollection)RequireNonNull(Get(JumpsField, lane), "Jumps")).Count;
            }

            return n;
        }
    }
}
