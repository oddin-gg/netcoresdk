using System.Globalization;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Tests.Internal.Dispatch;
using Xunit;
using FeedClock = Oddin.OddsFeedSdk.Internal.Clock.FeedClock;

namespace Oddin.OddsFeedSdk.Tests.Internal.Cache;

/// <summary>The stamps a fetch starts with, its generation, and what a clear or a forgotten invalidation says to it.</summary>
public class EntityCacheStampTest
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly Field<string> Name = Field<string>.Localized("name");
    private static readonly Endpoint NameOnly = new("name only", [Name], []);
    private static readonly TimeSpan LongestFetch = TimeSpan.FromMinutes(1);

    private readonly SplitClock _time = new();
    private readonly FeedClock _clock;
    private readonly EntityCache<string> _cache;

    public EntityCacheStampTest()
    {
        _clock = FeedClock.Of(_time);
        _cache = new EntityCache<string>("competitor", 100, TimeSpan.FromHours(24), LongestFetch, _clock);
    }

    [Fact]
    public void StampRecordsTheEntryAndTheInvalidationsAtItsStart()
    {
        var onNothing = _cache.Stamp("c1");
        Assert.False(onNothing.Present);
        Assert.Equal(0L, onNothing.Generation);
        Assert.Equal(0L, onNothing.LastInvalidation);
        Assert.Equal(0L, onNothing.StartedAt);
        Assert.False(onNothing.Abandoned());

        Assert.True(_cache.WriteAuthoritative("c1", ProfileWrite("One"), _cache.Stamp("c1")));
        var onEntry = _cache.Stamp("c1");
        Assert.True(onEntry.Present);
        var entry = _cache.Get("c1");
        Assert.NotNull(entry);
        Assert.Equal(entry.Generation, onEntry.Generation);
        Assert.True(onEntry.Fetch > onNothing.Fetch);

        _cache.Invalidate("c1");
        var afterInvalidation = _cache.Stamp("c1");
        Assert.True(afterInvalidation.Present); // the tombstone
        Assert.NotEqual(onEntry.Generation, afterInvalidation.Generation);
        Assert.Equal(_cache.InvalidationOf("c1"), afterInvalidation.LastInvalidation);
        Assert.Equal(afterInvalidation.LastInvalidation, afterInvalidation.StartedAt);
    }

    [Fact]
    public void StampCarriesTheAbandonedCheck()
    {
        bool abandoned = false;
        var stamp = _cache.Stamp("c1", () => abandoned);
        Assert.False(stamp.Abandoned());
        abandoned = true;
        Assert.True(stamp.Abandoned());
    }

    [Fact]
    public void StampForManyGivesWayToAnInvalidationOfTheKeySince()
    {
        var many = _cache.StampForMany(() => false);
        Assert.False(many.Present);
        Assert.Equal(0L, many.Generation);
        Assert.Equal(many.StartedAt, many.LastInvalidation);
        Assert.False(_cache.ClearedSince(many));

        _cache.Invalidate("c1");
        Assert.False(_cache.WriteAuthoritative("c1", ProfileWrite("Before"), many));
        Assert.True(_cache.WriteAuthoritative("c2", ProfileWrite("Other"), many)); // another key's invalidation says nothing about c2

        var after = _cache.StampForMany(() => false);
        Assert.True(after.Fetch > many.Fetch);
        Assert.True(_cache.WriteAuthoritative("c1", ProfileWrite("After"), after));
    }

    [Fact]
    public void ClearedSinceIsTrueAfterAClearAndAfterAForgottenInvalidation()
    {
        var before = _cache.StampForMany(() => false);
        _cache.Clear();
        Assert.True(_cache.ClearedSince(before));

        var afterClear = _cache.StampForMany(() => false);
        Assert.False(_cache.ClearedSince(afterClear));
        _cache.Invalidate("c1");
        Assert.False(_cache.ClearedSince(afterClear)); // remembered, not forgotten
        _time.Advance(LongestFetch + TimeSpan.FromSeconds(1));
        Assert.True(_cache.ClearedSince(afterClear)); // aged out, so forgotten
    }

    [Fact]
    public void InvalidationOfIsTheGenerationOfTheLastInvalidation()
    {
        Assert.Equal(0L, _cache.InvalidationOf("c1"));
        _cache.Invalidate("c1");
        long first = _cache.InvalidationOf("c1");
        Assert.True(first > 0);
        _cache.Invalidate("c1");
        long second = _cache.InvalidationOf("c1");
        Assert.True(second > first);
        _time.Advance(LongestFetch + TimeSpan.FromSeconds(1));
        Assert.Equal(0L, _cache.InvalidationOf("c1"));
    }

    private static Write ProfileWrite(string name)
    {
        return Write.From(NameOnly, En).Put(Name, name);
    }
}
