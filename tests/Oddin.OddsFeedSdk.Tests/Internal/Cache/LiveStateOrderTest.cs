using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Tests.Internal.Dispatch;
using Xunit;
using FeedClock = Oddin.OddsFeedSdk.Internal.Clock.FeedClock;

namespace Oddin.OddsFeedSdk.Tests.Internal.Cache;

/// <summary>The arithmetic at the ends of its range, and the order of the records against a plain list.</summary>
public class LiveStateOrderTest
{
    private static readonly Field<long?> Value = Field<long?>.Shared("value");
    private static readonly Field<long?> Extra = Field<long?>.Shared("extra");

    /// <summary>The least and the most the feed's clock can say: a long of nanoseconds, in milliseconds.</summary>
    private const long ClockLeast = (long.MinValue / 1_000_000) - 1;
    private const long ClockMost = long.MaxValue / 1_000_000;

    /// <summary>
    /// The timestamps are the producer's, any long. The receipts are the feed's clock and the margin a
    /// TimeSpan, so their sum is far from the end of long.
    /// </summary>
    [Fact]
    public void AJumpIsToldRightAtTheEndsOfTheClockAndOfTheMargin()
    {
        var usual = Takeover.Defaults;
        long widest = TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMillisecond;
        var wide = new Takeover(TimeSpan.MaxValue, TimeSpan.FromSeconds(10));
        const long wholeClock = ClockMost - ClockLeast;

        Assert.False(usual.Jumped(0, ClockLeast, wholeClock + 30_000, ClockMost));
        Assert.True(usual.Jumped(0, ClockLeast, wholeClock + 30_001, ClockMost));
        Assert.False(wide.Jumped(0, ClockLeast, wholeClock + widest, ClockMost));
        Assert.True(wide.Jumped(0, ClockLeast, wholeClock + widest + 1, ClockMost));
        Assert.True(wide.Jumped(long.MinValue, ClockLeast, long.MaxValue, ClockMost));
    }

    [Fact]
    public void ABoundWhoseDoubleIsNoLongHoldsEveryRecord()
    {
        var time = new SplitClock();
        var clock = FeedClock.Of(time);
        foreach (long maximumSize in new[] { long.MaxValue, (long.MaxValue / 2) + 1, long.MaxValue / 2 })
        {
            var state = new LiveState<string>(maximumSize, clock);
            Assert.Equal(maximumSize, state.MaximumSize());
            Assert.True(state.FeedWriteIfNewer("a", 1, 1_000, 1_000, clock.MonoMillis(), LiveWrite.Of().Put(Value, 1L)));
            Assert.True(state.RestWriteIfQuiet("b", LiveWrite.Of().Put(Value, 2L)));
            Assert.True(state.RestWriteIfQuiet("c", LiveWrite.Of().Put(Value, 3L)));
            Assert.Equal(3L, state.Size());
            Assert.Equal(0L, state.Dropped());
            Assert.True(state.Holds("a"));
            Assert.True(state.Holds("b"));
            Assert.True(state.Holds("c"));
        }
    }

    [Fact]
    public void TheStatusAgeIsToldRightAtTheEndsOfTheClock()
    {
        const long age = LiveState<string>.StatusAgeMillis;
        Assert.True(Written(feed: ClockMost - age, rest: 0).IsFresh(ClockMost));
        Assert.False(Written(feed: ClockMost - age - 1, rest: 0).IsFresh(ClockMost));
        Assert.True(Written(feed: 0, rest: ClockMost - age).IsFresh(ClockMost));
        Assert.False(Written(feed: ClockLeast, rest: ClockLeast).IsFresh(ClockMost));
        Assert.True(Written(feed: ClockLeast, rest: 0).IsFresh(ClockLeast));
    }

    [Fact]
    public void ALiveStateNeedsAPositiveMaximumSize()
    {
        var clock = FeedClock.Of(new SplitClock());
        Assert.Throws<ArgumentException>(() => new LiveState<string>(0, clock));
        Assert.Throws<ArgumentException>(() => new LiveState<string>(-1, clock));
    }

    [Fact]
    public void ARandomRunOfWritesMatchesTheModel()
    {
        var random = new Random(20270101);
        var time = new SplitClock();
        var clock = FeedClock.Of(time);
        const long maximumSize = 3;
        var state = new LiveState<string>(maximumSize, clock);
        var model = new Model(maximumSize, Takeover.Defaults);
        string[] keys = ["k0", "k1", "k2", "k3", "k4"];
        long sequence = 0;
        const long baseTimestamp = 1_000_000_000;
        for (int step = 0; step < 4_000; step++)
        {
            int clockRoll = random.Next(100);
            long advance = clockRoll switch
            {
                < 50 => random.Next(0, 500),
                < 75 => random.Next(500, 10_000),
                < 90 => random.Next(19 * 60_000, 21 * 60_000),
                < 97 => random.Next(23 * 3_600_000, 25 * 3_600_000),
                _ => 0
            };
            if (advance > 0)
            {
                time.AdvanceMono(TimeSpan.FromMilliseconds(advance));
            }

            long now = clock.MonoMillis();
            string key = keys[random.Next(keys.Length)];
            long receivedAt = random.Next(5) == 0
                ? now
                : Math.Max(1, now - random.Next(0, 5_000));
            int operation = random.Next(100);
            bool actual;
            bool expected;
            if (operation < 40)
            {
                long producer = random.Next(1, 3);
                long timestamp = baseTimestamp + random.Next(-60_000, 600_001);
                long ageMillis = random.Next(10) switch
                {
                    0 => LiveState<string>.StatusAgeMillis + 1,
                    1 => LiveState<string>.StatusAgeMillis,
                    2 => -random.Next(0, 600_000),
                    3 => random.Next(0, 300_000),
                    _ => 1_000
                };
                bool mayTakeOver = random.Next(10) != 0;
                sequence++;
                var write = LiveWrite.Of().Put(Value, sequence);
                if (random.Next(5) == 0)
                {
                    write.Put(Extra, sequence);
                }

                actual = state.FeedWriteIfNewer(key, producer, timestamp, ageMillis, receivedAt, mayTakeOver, write);
                expected = model.FeedWriteIfNewer(
                    key, producer, timestamp, ageMillis, receivedAt, mayTakeOver, write, now);
            }
            else if (operation < 55)
            {
                long producer = random.Next(1, 3);
                long timestamp = baseTimestamp + random.Next(-600_000, 600_001);
                sequence++;
                var write = LiveWrite.Of().Put(Value, sequence);
                state.FeedWriteReplayed(key, producer, timestamp, receivedAt, write);
                model.FeedWriteReplayed(key, producer, timestamp, receivedAt, write, now);
                actual = true;
                expected = true;
            }
            else if (operation < 75)
            {
                sequence++;
                var write = LiveWrite.Of().Put(Value, sequence);
                bool abandoned = random.Next(10) == 0;
                actual = state.RestWriteIfQuiet(key, write, () => abandoned);
                expected = model.RestWriteIfQuiet(key, write, () => abandoned, now);
            }
            else if (operation < 95)
            {
                sequence++;
                var write = LiveWrite.Of().Put(Extra, sequence);
                if (random.Next(2) == 0)
                {
                    write.Put(Value, sequence);
                }

                bool abandoned = random.Next(10) == 0;
                actual = state.RestFill(key, write, () => abandoned);
                expected = model.RestFill(key, write, () => abandoned, now);
            }
            else
            {
                actual = state.Get(key) is not null;
                expected = model.Get(key, now) is not null;
            }

            Assert.True(expected == actual, $"step {step}: wrote {actual}, model {expected}");
            AssertSame(state, model, keys, now, step);
        }

        DrainAndCompareOrder(state, model, keys, clock, ref sequence);
    }

    private static LiveState<string>.LiveValues Written(long feed, long rest) => new([], feed, rest);

    private static void AssertSame(LiveState<string> state, Model model, string[] keys, long now, int step)
    {
        Assert.True(model.Size == state.Size(), $"step {step}: size {state.Size()}, model {model.Size}");
        Assert.True(model.Dropped == state.Dropped(), $"step {step}: dropped {state.Dropped()}, model {model.Dropped}");
        foreach (string key in keys)
        {
            bool held = model.Holds(key, now);
            bool stateHeld = state.Holds(key);
            Assert.True(held == stateHeld, $"step {step} key {key}: held {stateHeld}, model {held}");
            if (!held)
            {
                continue;
            }

            var values = state.Get(key)!;
            var record = model.Get(key, now)!;
            Assert.True(
                Equals(record.Values.GetValueOrDefault(Value), values.Get(Value)),
                $"step {step} key {key}: value {values.Get(Value)}, model {record.Values.GetValueOrDefault(Value)}");
            Assert.True(
                Equals(record.Values.GetValueOrDefault(Extra), values.Get(Extra)),
                $"step {step} key {key}: extra {values.Get(Extra)}, model {record.Values.GetValueOrDefault(Extra)}");
            Assert.True(
                values.IsFresh(now) == model.IsFresh(key, now),
                $"step {step} key {key}: fresh {values.IsFresh(now)}, model {model.IsFresh(key, now)}");
        }
    }

    private static void DrainAndCompareOrder(
        LiveState<string> state, Model model, string[] keys, FeedClock clock, ref long sequence)
    {
        long now = clock.MonoMillis();
        var heldBefore = keys.Where(key => model.Holds(key, now)).ToList();
        var expectedGone = new List<string>();
        var actualGone = new List<string>();
        var stillHeld = new HashSet<string>(heldBefore);
        for (int i = 0; i < 20; i++)
        {
            string newKey = "drain-" + i;
            sequence++;
            var write = LiveWrite.Of().Put(Value, sequence);
            Assert.True(state.RestWriteIfQuiet(newKey, write));
            Assert.True(model.RestWriteIfQuiet(newKey, write, () => false, now));
            var expectedNow = stillHeld.Where(key => !model.Holds(key, now)).ToList();
            var actualNow = stillHeld.Where(key => !state.Holds(key)).ToList();
            Assert.Equal(expectedNow, actualNow);
            expectedGone.AddRange(expectedNow);
            actualGone.AddRange(actualNow);
            foreach (string gone in expectedNow)
            {
                stillHeld.Remove(gone);
            }

            Assert.True(model.Size == state.Size(), $"drain {i}: size {state.Size()}, model {model.Size}");
            Assert.True(model.Dropped == state.Dropped(), $"drain {i}: dropped {state.Dropped()}, model {model.Dropped}");
        }

        Assert.Equal(expectedGone, actualGone);
    }

    private sealed record Mark(long Timestamp, long ReceivedAt, long NewestReceivedAt, long Floor);

    private sealed record Record(
        string Key,
        Dictionary<long, Mark> Marks,
        Dictionary<Field, object> Values,
        long ChangedAt,
        long FeedAt,
        long RestAt);

    /// <summary>The same rules as the live state, kept in plain lists, oldest first.</summary>
    private sealed class Model
    {
        private const long Never = 0;
        private const long NoFloor = long.MinValue;
        private const long AheadFromStart = long.MinValue + 1;
        private readonly long _maximumSize;
        private readonly Takeover _takeover;
        private readonly List<Record> _owned = new();
        private readonly List<Record> _others = new();
        private long _dropped;

        internal Model(long maximumSize, Takeover takeover)
        {
            _maximumSize = maximumSize;
            _takeover = takeover;
        }

        internal long Size => _owned.Count + _others.Count;

        internal long Dropped => _dropped;

        internal bool FeedWriteIfNewer(
            string key,
            long producer,
            long timestamp,
            long ageMillis,
            long receivedAt,
            bool mayTakeOver,
            LiveWrite write,
            long now)
        {
            if (ageMillis > LiveState<string>.StatusAgeMillis)
            {
                return false;
            }

            return FeedWrite(key, producer, timestamp, receivedAt, mayTakeOver ? ageMillis : null, write, true, now);
        }

        internal void FeedWriteReplayed(
            string key, long producer, long timestamp, long receivedAt, LiveWrite write, long now) =>
            FeedWrite(key, producer, timestamp, receivedAt, null, write, false, now);

        internal bool RestWriteIfQuiet(string key, LiveWrite write, Func<bool> abandoned, long now)
        {
            long quietSince = now - LiveState<string>.StatusAgeMillis;
            Record? current = Current(key, now);
            bool quiet = current is null || current.Marks.Values.All(mark => mark.NewestReceivedAt < quietSince);
            if (!quiet || abandoned())
            {
                return false;
            }

            Put(
                key,
                new Record(
                    key,
                    current is null ? new Dictionary<long, Mark>() : current.Marks,
                    write.ApplyTo(current is null ? new Dictionary<Field, object>() : current.Values),
                    now,
                    current is null ? Never : current.FeedAt,
                    now),
                false,
                now);
            return true;
        }

        internal bool RestFill(string key, LiveWrite write, Func<bool> abandoned, long now)
        {
            Record? current = Current(key, now);
            if (current is null || abandoned())
            {
                return false;
            }

            var (values, added) = write.Fill(current.Values);
            if (!added)
            {
                return false;
            }

            List<Record> list = _owned.FindIndex(record => record.Key == key) >= 0 ? _owned : _others;
            int index = list.FindIndex(record => record.Key == key);
            list[index] = new Record(key, current.Marks, values, current.ChangedAt, current.FeedAt, current.RestAt);
            return true;
        }

        internal Record? Get(string key, long now) => Current(key, now);

        internal bool Holds(string key, long now) => Current(key, now) is not null;

        internal bool IsFresh(string key, long now)
        {
            Record? current = Current(key, now);
            if (current is null)
            {
                return false;
            }

            long lastFeed = current.Marks.Count == 0
                ? Never
                : current.Marks.Values.Max(mark => mark.NewestReceivedAt);
            long since = now - LiveState<string>.StatusAgeMillis;
            return (lastFeed != Never && lastFeed >= since) || (current.RestAt != Never && current.RestAt >= since);
        }

        private bool FeedWrite(
            string key,
            long producer,
            long timestamp,
            long receivedAt,
            long? correctedAge,
            LiveWrite write,
            bool inOrder,
            long now)
        {
            Record? current = Current(key, now);
            Mark? last = current is null ? null : current.Marks.GetValueOrDefault(producer);
            bool older = false;
            long floor = last is null ? NoFloor : last.Floor;
            if (inOrder && last is not null && last.Timestamp > timestamp)
            {
                if (correctedAge is not { } age
                    || !_takeover.Allows(last.Timestamp, last.NewestReceivedAt, floor, timestamp, receivedAt, age))
                {
                    return false;
                }

                older = true;
                floor = NoFloor;
            }
            else if (inOrder)
            {
                if (correctedAge is not { } age)
                {
                    if (last is not null
                        && floor == NoFloor
                        && _takeover.Jumped(last.Timestamp, last.NewestReceivedAt, timestamp, receivedAt))
                    {
                        floor = last.Timestamp;
                    }
                }
                else if (_takeover.Ahead(age))
                {
                    if (floor == NoFloor)
                    {
                        floor = last is null ? AheadFromStart : last.Timestamp;
                    }
                }
                else if (_takeover.AtProducersNow(age))
                {
                    floor = NoFloor;
                }
            }

            var marks = current is null ? new Dictionary<long, Mark>() : new Dictionary<long, Mark>(current.Marks);
            long newest = last is null || older ? timestamp : Math.Max(last.Timestamp, timestamp);
            long latest = last is null ? receivedAt : Math.Max(last.NewestReceivedAt, receivedAt);
            marks[producer] = new Mark(newest, receivedAt, latest, floor);
            Put(
                key,
                new Record(
                    key,
                    marks,
                    write.ApplyTo(current is null ? new Dictionary<Field, object>() : current.Values),
                    now,
                    now,
                    current is null ? Never : current.RestAt),
                true,
                now);
            return true;
        }

        private Record? Current(string key, long now)
        {
            Record? record = _owned.Find(item => item.Key == key) ?? _others.Find(item => item.Key == key);
            return record is null || Aged(record, now) ? null : record;
        }

        private void Put(string key, Record record, bool byFeed, long now)
        {
            _owned.RemoveAll(item => item.Key == key);
            _others.RemoveAll(item => item.Key == key);
            (byFeed ? _owned : _others).Add(record);
            Trim(key, now);
        }

        private void Trim(string written, long now)
        {
            while (_owned.Count > 0 && !Owns(_owned[0], now))
            {
                Record moved = _owned[0];
                _owned.RemoveAt(0);
                _others.Add(moved);
            }

            DropAged(_owned, now);
            DropAged(_others, now);
            while (_owned.Count + _others.Count > _maximumSize)
            {
                if (DropOldestBut(_others, written))
                {
                    continue;
                }

                if (_owned.Count + _others.Count <= 2 * _maximumSize || !DropOldestBut(_owned, written))
                {
                    return;
                }

                _dropped++;
            }
        }

        private static void DropAged(List<Record> records, long now)
        {
            while (records.Count > 0 && Aged(records[0], now))
            {
                records.RemoveAt(0);
            }
        }

        private static bool DropOldestBut(List<Record> records, string kept)
        {
            for (int looked = 0; looked < 2 && looked < records.Count; looked++)
            {
                if (records[looked].Key != kept)
                {
                    records.RemoveAt(looked);
                    return true;
                }
            }

            return false;
        }

        private static bool Owns(Record record, long now) =>
            record.Marks.Count > 0 && now - record.FeedAt <= LiveState<string>.StatusAgeMillis;

        private static bool Aged(Record record, long now) =>
            now - record.ChangedAt > LiveState<string>.AgeMillis;
    }
}
