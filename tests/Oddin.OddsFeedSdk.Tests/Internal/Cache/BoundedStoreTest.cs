using Oddin.OddsFeedSdk.Internal.Cache;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Cache;

public class BoundedStoreTest
{
    private const long AgeNanos = 1_000;
    private static readonly TimeSpan Age = TimeSpan.FromTicks(10);

    [Fact]
    public void TheBoundDropsTheLeastRecentlyUsed()
    {
        var dropped = new List<(string Key, string Value, bool ForRoom)>();
        var store = new BoundedStore<string, string>(2, Age, (key, value, room) => dropped.Add((key, value, room)));
        store.Set("a", "1", 0);
        store.Set("b", "2", 0);
        Assert.Equal("1", store.Get("a", 0)); // a is used, so b is the least recently used
        store.Set("c", "3", 0);

        Assert.Null(store.Get("b", 0));
        Assert.Equal("1", store.Get("a", 0));
        Assert.Equal("3", store.Get("c", 0));
        Assert.Equal([("b", "2", true)], dropped);
    }

    [Fact]
    public void GetCountsAsAUseAndPeekDoesNot()
    {
        var used = new BoundedStore<string, string>(2, Age);
        used.Set("a", "1", 0);
        used.Set("b", "2", 0);
        Assert.Equal("1", used.Get("a", 0));
        used.Set("c", "3", 0);
        Assert.Null(used.Peek("b", 0));
        Assert.Equal("1", used.Peek("a", 0));
        Assert.Equal("3", used.Peek("c", 0));

        var peeked = new BoundedStore<string, string>(2, Age);
        peeked.Set("a", "1", 0);
        peeked.Set("b", "2", 0);
        Assert.Equal("1", peeked.Peek("a", 0));
        peeked.Set("c", "3", 0);
        Assert.Null(peeked.Peek("a", 0));
        Assert.Equal("2", peeked.Peek("b", 0));
        Assert.Equal("3", peeked.Peek("c", 0));
    }

    [Fact]
    public void TheAgeCountsFromTheLastSetToTheExactNanosecond()
    {
        var dropped = new List<(string Key, string Value, bool ForRoom)>();
        var store = new BoundedStore<string, string>(10, Age, (key, value, room) => dropped.Add((key, value, room)));
        store.Set("a", "1", 0);
        Assert.Equal("1", store.Peek("a", AgeNanos - 1));
        Assert.Empty(dropped);
        Assert.Null(store.Peek("a", AgeNanos)); // dropped at exactly its age
        Assert.Equal([("a", "1", false)], dropped);

        store.Set("b", "2", 0);
        store.Set("b", "3", 500); // a new Set counts its age from then
        Assert.Equal("3", store.Peek("b", 500 + AgeNanos - 1));
        Assert.Null(store.Peek("b", 500 + AgeNanos));

        store.Set("c", "4", 0);
        Assert.Equal("4", store.Get("c", 500)); // a use does not move its age
        Assert.Null(store.Peek("c", AgeNanos));
    }

    [Fact]
    public void DroppedIsToldAgeFromRoomAndNotForAReplacedValue()
    {
        var dropped = new List<(string Key, string Value, bool ForRoom)>();
        var store = new BoundedStore<string, string>(2, Age, (key, value, room) => dropped.Add((key, value, room)));
        store.Set("a", "1", 0);
        store.Set("a", "2", 0); // replaced, not dropped
        Assert.Empty(dropped);
        store.Set("b", "3", 0);
        store.Set("c", "4", 0); // a is the least recently used
        Assert.Equal([("a", "2", true)], dropped);

        Assert.Equal(0L, store.Count(AgeNanos));
        Assert.Equal([("a", "2", true), ("b", "3", false), ("c", "4", false)], dropped);
    }

    [Fact]
    public void ADroppedKeyCanBeAddedAgain()
    {
        var store = new BoundedStore<string, string>(1, Age);
        store.Set("a", "1", 0);
        store.Set("b", "2", 0); // drops a for room
        Assert.Null(store.Peek("a", 0));
        store.Set("a", "3", 0); // drops b for room
        Assert.Equal("3", store.Peek("a", 0));
        Assert.Null(store.Peek("b", 0));

        Assert.Null(store.Peek("a", AgeNanos)); // aged out
        store.Set("a", "4", AgeNanos);
        Assert.Equal("4", store.Peek("a", AgeNanos));
    }

    [Fact]
    public void KeysAndCountLeaveOutWhatIsAgedOut()
    {
        var store = new BoundedStore<string, string>(10, Age);
        store.Set("a", "1", 0);
        store.Set("b", "2", 0);
        store.Set("c", "3", AgeNanos / 2);
        Assert.Equal(3L, store.Count(AgeNanos - 1));
        Assert.Equal(1L, store.Count(AgeNanos));
        Assert.Equal(["c"], store.Keys(AgeNanos));
        Assert.Equal(1L, store.Count(AgeNanos + 499));
        Assert.Equal(0L, store.Count(AgeNanos + 500));
        Assert.Empty(store.Keys(AgeNanos + 500));
    }

    [Fact]
    public void SizeOne()
    {
        var dropped = new List<(string Key, string Value, bool ForRoom)>();
        var store = new BoundedStore<string, string>(1, Age, (key, value, room) => dropped.Add((key, value, room)));
        Assert.Equal(1L, store.MaximumSize);
        store.Set("a", "1", 0);
        Assert.Equal(1L, store.Count(0));
        store.Set("a", "2", 0); // replaced
        Assert.Equal(1L, store.Count(0));
        Assert.Equal("2", store.Peek("a", 0));
        Assert.Empty(dropped);
        store.Set("b", "3", 0); // drops a for room
        Assert.Equal(1L, store.Count(0));
        Assert.Null(store.Peek("a", 0));
        Assert.Equal("3", store.Peek("b", 0));
        Assert.Equal([("a", "2", true)], dropped);
        Assert.Null(store.Peek("b", AgeNanos));
        Assert.Equal(0L, store.Count(AgeNanos));
        Assert.Equal([("a", "2", true), ("b", "3", false)], dropped);
    }

    [Fact]
    public void RandomOperationsMatchAListModel()
    {
        const long ageNanos = 500;
        const int maximumSize = 4;
        var random = new Random(6396);
        var dropped = new List<(string Key, string Value, bool ForRoom)>();
        var store = new BoundedStore<string, string>(
            maximumSize,
            TimeSpan.FromTicks(ageNanos / 100),
            (key, value, room) => dropped.Add((key, value, room)));
        var model = new List<Item>(); // most recently used first
        var modelDropped = new List<(string Key, string Value, bool ForRoom)>();
        long now = 0;
        for (int step = 0; step < 5_000; step++)
        {
            now += random.Next(1, 250);
            string key = "k" + random.Next(0, 7).ToString(System.Globalization.CultureInfo.InvariantCulture);
            string value = "v" + step.ToString(System.Globalization.CultureInfo.InvariantCulture);
            dropped.Clear();
            modelDropped.Clear();
            DropAged(model, now, ageNanos, modelDropped);
            switch (random.Next(0, 4))
            {
                case 0:
                    Assert.Equal(ModelGet(model, key), store.Get(key, now));
                    break;
                case 1:
                    Assert.Equal(ModelPeek(model, key), store.Peek(key, now));
                    break;
                case 2:
                    ModelSet(model, key, value, now, maximumSize, modelDropped);
                    store.Set(key, value, now);
                    break;
                default:
                    Assert.Equal((long)model.Count, store.Count(now));
                    break;
            }

            Assert.Equal(modelDropped, dropped);
            Assert.Equal((long)model.Count, store.Count(now));
            Assert.Equal(model.Select(item => item.Key).ToList(), store.Keys(now));
            for (int k = 0; k < 7; k++)
            {
                string probe = "k" + k.ToString(System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal(ModelPeek(model, probe), store.Peek(probe, now));
            }
        }
    }

    private static void DropAged(
        List<Item> model, long now, long ageNanos, List<(string Key, string Value, bool ForRoom)> dropped)
    {
        var aged = model.Where(item => now - item.SetAt >= ageNanos).OrderBy(item => item.SetAt).ToList();
        foreach (var item in aged)
        {
            dropped.Add((item.Key, item.Value, false));
            model.Remove(item);
        }
    }

    private static string? ModelGet(List<Item> model, string key)
    {
        int index = model.FindIndex(item => item.Key == key);
        if (index < 0)
        {
            return null;
        }

        Item item = model[index];
        model.RemoveAt(index);
        model.Insert(0, item);
        return item.Value;
    }

    private static string? ModelPeek(List<Item> model, string key)
    {
        return model.FirstOrDefault(item => item.Key == key)?.Value;
    }

    private static void ModelSet(
        List<Item> model,
        string key,
        string value,
        long now,
        int maximumSize,
        List<(string Key, string Value, bool ForRoom)> dropped)
    {
        int index = model.FindIndex(item => item.Key == key);
        if (index >= 0)
        {
            model.RemoveAt(index);
            model.Insert(0, new Item(key, value, now));
            return;
        }

        if (model.Count >= maximumSize)
        {
            Item victim = model[^1];
            model.RemoveAt(model.Count - 1);
            dropped.Add((victim.Key, victim.Value, true));
        }

        model.Insert(0, new Item(key, value, now));
    }

    private sealed record Item(string Key, string Value, long SetAt);

    [Fact]
    public void AnAgeThatHasNoCountOfNanosecondsIsRefused()
    {
        Assert.Throws<OverflowException>(() => new BoundedStore<string, string>(1, TimeSpan.MaxValue));
    }

    [Fact]
    public void AnAgeOfInfiniteMeansAnEntryNeverAges()
    {
        const long far = 1_000_000_000_000_000_000L;
        var dropped = new List<(string Key, string Value, bool ForRoom)>();
        var store = new BoundedStore<string, string>(
            2,
            Timeout.InfiniteTimeSpan,
            (key, value, room) => dropped.Add((key, value, room)));
        store.Set("a", "1", 0);
        store.Set("b", "2", 0);

        Assert.Equal("1", store.Peek("a", far));
        Assert.Equal("2", store.Get("b", far));
        Assert.Equal(2L, store.Count(far));
        Assert.Equal(["b", "a"], store.Keys(far));
        Assert.Empty(dropped);

        store.Set("c", "3", far);
        Assert.Null(store.Peek("a", far));
        Assert.Equal([("a", "1", true)], dropped);
    }

    [Fact]
    public void RemoveDropsTheKeyWithoutCallingDropped()
    {
        var dropped = new List<(string Key, string Value, bool ForRoom)>();
        var store = new BoundedStore<string, string>(3, Age, (key, value, room) => dropped.Add((key, value, room)));
        store.Set("a", "1", 0);
        store.Set("b", "2", 0);
        store.Set("c", "3", 0);

        Assert.True(store.Remove("b"));
        Assert.False(store.Remove("b"));
        Assert.False(store.Remove("missing"));
        Assert.Null(store.Peek("b", 0));
        Assert.Equal(["c", "a"], store.Keys(0));
        Assert.Equal(2L, store.Count(0));
        Assert.Empty(dropped);

        store.Set("d", "4", 0); // in the room b left
        Assert.Empty(dropped);
        store.Set("e", "5", 0); // full: drops a, the least recently used
        Assert.Equal(["e", "d", "c"], store.Keys(0));
        Assert.Equal([("a", "1", true)], dropped);
    }

    [Fact]
    public void ClearDropsEverythingWithoutCallingDropped()
    {
        var dropped = new List<(string Key, string Value, bool ForRoom)>();
        var store = new BoundedStore<string, string>(2, Age, (key, value, room) => dropped.Add((key, value, room)));
        store.Set("a", "1", 0);
        store.Set("b", "2", 0);

        store.Clear();
        Assert.Equal(0L, store.Count(0));
        Assert.Empty(store.Keys(0));
        Assert.Null(store.Peek("a", 0));
        Assert.Empty(dropped);

        store.Clear(); // nothing left to drop
        store.Set("c", "3", 0);
        store.Set("d", "4", 0);
        store.Set("e", "5", 0); // full again: drops c for room
        Assert.Null(store.Peek("c", 0));
        Assert.Equal("4", store.Peek("d", 0));
        Assert.Equal("5", store.Peek("e", 0));
        Assert.Equal([("c", "3", true)], dropped);
    }

    [Fact]
    public void RemoveUnlinksTheEntryFromBothLists()
    {
        var dropped = new List<(string Key, string Value, bool ForRoom)>();
        var store = new BoundedStore<string, string>(3, Age, (key, value, room) => dropped.Add((key, value, room)));
        store.Set("a", "1", 0);
        store.Set("b", "2", 0);
        store.Set("c", "3", 0);

        Assert.True(store.Remove("b"));
        Assert.Equal(["c", "a"], store.Keys(0));
        Assert.Equal(2L, store.Count(0));

        Assert.Null(store.Peek("a", AgeNanos));
        Assert.Equal(0L, store.Count(AgeNanos));
        Assert.Equal([("a", "1", false), ("c", "3", false)], dropped);
    }

    [Fact]
    public void ClearResetsBothLists()
    {
        var dropped = new List<(string Key, string Value, bool ForRoom)>();
        var store = new BoundedStore<string, string>(2, Age, (key, value, room) => dropped.Add((key, value, room)));
        store.Set("a", "1", 0);
        store.Set("b", "2", 0);
        store.Clear();
        Assert.Equal(0L, store.Count(AgeNanos));
        Assert.Empty(dropped);

        store.Set("c", "3", 0);
        store.Set("d", "4", 0);
        Assert.Equal(["d", "c"], store.Keys(0));
        Assert.Null(store.Peek("c", AgeNanos));
        Assert.Equal(0L, store.Count(AgeNanos));
        Assert.Equal([("c", "3", false), ("d", "4", false)], dropped);
    }
}
