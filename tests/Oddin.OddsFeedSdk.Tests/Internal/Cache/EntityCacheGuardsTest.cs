using System.Globalization;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Tests.Internal.Dispatch;
using Xunit;
using EntityWrite = Oddin.OddsFeedSdk.Internal.Cache.Write;
using FeedClock = Oddin.OddsFeedSdk.Internal.Clock.FeedClock;

namespace Oddin.OddsFeedSdk.Tests.Internal.Cache;

/// <summary>Each way a stamp goes out of date, one at a time, and what counts as a use of an entry.</summary>
public class EntityCacheGuardsTest
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly Field<string> Name = Field<string>.Localized("name");
    private static readonly Field<string> Icon = Field<string>.Shared("icon path");
    private static readonly Endpoint Profile = new("profile", [Name], [Name]);
    private static readonly Endpoint Schedule = new("schedule", [], []);
    private static readonly TimeSpan Age = TimeSpan.FromHours(1);

    private readonly SplitClock _time = new();
    private readonly EntityCache<string> _cache;

    public EntityCacheGuardsTest()
    {
        _cache = NewCache(100);
    }

    [Fact]
    public void AFreshStampOfAKeyWithNoEntryIsTheNewest()
    {
        Assert.True(_cache.IsNewest("c1", Profile, _cache.Stamp("c1")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStampFromBeforeAnInvalidationIsNotTheNewest(bool onAnEntry)
    {
        var stamp = StampOf("c1", onAnEntry);
        Assert.True(_cache.IsNewest("c1", Profile, stamp));
        _cache.Invalidate("c1");
        Assert.False(_cache.IsNewest("c1", Profile, stamp));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStampFromBeforeAClearIsNotTheNewest(bool onAnEntry)
    {
        var stamp = StampOf("c1", onAnEntry);
        _cache.Clear();
        Assert.False(_cache.IsNewest("c1", Profile, stamp));
    }

    [Fact]
    public void AStampOfAnEntryThatAgedOutIsNotTheNewest()
    {
        var stamp = StampOf("c1", onAnEntry: true);
        _time.Advance(Age);
        Assert.False(_cache.IsNewest("c1", Profile, stamp));
    }

    [Fact]
    public void AnAbandonedStampIsNotTheNewest()
    {
        bool abandoned = false;
        var stamp = _cache.Stamp("c1", () => abandoned);
        Assert.True(_cache.IsNewest("c1", Profile, stamp));
        abandoned = true;
        Assert.False(_cache.IsNewest("c1", Profile, stamp));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReadingAnEntryKeepsItWhenTheCacheIsFull(bool byGet)
    {
        var cache = NewCache(2);
        Write(cache, "a", "A");
        Write(cache, "b", "B");
        if (byGet)
        {
            Assert.NotNull(cache.Get("a"));
        }
        else
        {
            Assert.True(cache.IsFresh("a", Profile, En));
        }

        Write(cache, "c", "C");
        Assert.NotNull(cache.Get("a"));
        Assert.Null(cache.Get("b"));
    }

    [Fact]
    public void AnEntryDroppedForRoomAndMadeAgainIsNotTheOneTheFetchStartedOn()
    {
        var cache = NewCache(1);
        Write(cache, "a", "First");
        var stamp = cache.Stamp("a");
        Write(cache, "b", "B");
        Write(cache, "a", "Again");

        Assert.False(cache.WriteAuthoritative("a", ProfileWrite("Late"), stamp));
        Assert.Equal("Again", cache.Get("a")?.Get(Name, En));
    }

    [Fact]
    public void AFilledValueIsReplacedByNoOtherFillAndNoOtherEndpointsResponse()
    {
        Assert.True(_cache.Fill("c1", EntityWrite.From(Schedule, En).Put(Icon, "first.png"), _cache.Stamp("c1")));
        Assert.True(_cache.Fill("c1", EntityWrite.From(Schedule, En).Put(Icon, "second.png"), _cache.Stamp("c1")));
        Assert.Equal("first.png", _cache.Get("c1")?.Get(Icon, null));

        Assert.True(_cache.WriteAuthoritative("c1", ProfileWrite("One").Put(Icon, "third.png"), _cache.Stamp("c1")));
        var entry = _cache.Get("c1");
        Assert.NotNull(entry);
        Assert.Equal("first.png", entry.Get(Icon, null));
        Assert.False(entry.IsAuthoritative(Icon, null));
    }

    [Fact]
    public void AnAbandonedFetchOfManyWritesNothingMore()
    {
        bool abandoned = false;
        var many = _cache.StampForMany(() => abandoned);
        Assert.True(_cache.WriteAuthoritative("c1", ProfileWrite("One"), many));
        abandoned = true;
        Assert.False(_cache.WriteAuthoritative("c2", ProfileWrite("Two"), many));
        Assert.False(_cache.Fill("c3", ProfileWrite("Three"), many));
        Assert.Null(_cache.Get("c2"));
        Assert.Null(_cache.Get("c3"));
    }

    private EntityCache<string> NewCache(long size) =>
        new("competitor", size, Age, TimeSpan.FromMinutes(1), FeedClock.Of(_time));

    private Stamp StampOf(string key, bool onAnEntry)
    {
        if (onAnEntry)
        {
            Write(_cache, key, "One");
        }

        var stamp = _cache.Stamp(key);
        Assert.Equal(onAnEntry, stamp.Present);
        return stamp;
    }

    private static void Write(EntityCache<string> cache, string key, string name) =>
        Assert.True(cache.WriteAuthoritative(key, ProfileWrite(name), cache.Stamp(key)));

    private static EntityWrite ProfileWrite(string name) => EntityWrite.From(Profile, En).Put(Name, name);
}
