using System.Globalization;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Tests.Internal.Dispatch;
using Xunit;
using FeedClock = Oddin.OddsFeedSdk.Internal.Clock.FeedClock;

namespace Oddin.OddsFeedSdk.Tests.Internal.Cache;

/// <summary>The write rule, generations and bounds, on a competitor-like entity.</summary>
public class EntityCacheTest
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");
    private static readonly CultureInfo Italian = CultureInfo.GetCultureInfo("it");
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr");

    private static readonly Field<string> Name = Field<string>.Localized("name");
    private static readonly Field<string> Country = Field<string>.Localized("country");
    private static readonly Field<string> FullName = Field<string>.Localized("full name");
    private static readonly Field<string> Abbreviation = Field<string>.Shared("abbreviation");
    private static readonly Field<string> Icon = Field<string>.Shared("icon path");
    private static readonly Field<List<string>> Players = Field<List<string>>.Shared("players");

    private static readonly TimeSpan LongestFetch = TimeSpan.FromMinutes(1);

    /// <summary>Authoritative for everything but the icon; sends all of it when it exists, but the full name.</summary>
    private static readonly Endpoint ProfileEndpoint = new(
        "competitor profile",
        [Name, Country, FullName, Abbreviation, Players],
        [Name, Country, Abbreviation, Players]);

    /// <summary>Authoritative for the icon only; it also carries names.</summary>
    private static readonly Endpoint Icons = new("icons", [Icon], []);

    private static readonly Endpoint Schedule = new("schedule", [], []);
    private static readonly Endpoint NameOnly = new("name only", [Name], []);

    private readonly SplitClock _time = new();
    private readonly FeedClock _clock;
    private readonly EntityCache<string> _cache;

    public EntityCacheTest()
    {
        _clock = FeedClock.Of(_time);
        _cache = new EntityCache<string>("competitor", 100, TimeSpan.FromHours(24), LongestFetch, _clock);
    }

    [Fact]
    public void AnAuthoritativeResponseReplacesItsFieldsAndMarksTheLocaleLoaded()
    {
        Profile("c1", En, "Team One", "CZ", "T1", ["p1", "p2"]);
        var entry = Entry("c1");
        Assert.Equal("Team One", entry.Get(Name, En));
        Assert.Equal("CZ", entry.Get(Country, En));
        Assert.Equal("T1", entry.Get(Abbreviation, null));
        Assert.Equal(["p1", "p2"], entry.Get(Players, null));
        Assert.True(entry.IsLoaded(ProfileEndpoint, En));
        Assert.False(entry.IsLoaded(ProfileEndpoint, De));
        Assert.True(_cache.IsFresh("c1", ProfileEndpoint, En));
        Assert.False(_cache.IsFresh("c1", ProfileEndpoint, De));

        Profile("c1", En, "Team One Renamed", "CZ", "T1", ["p1"]);
        Assert.Equal("Team One Renamed", Entry("c1").Get(Name, En));
        Assert.Equal(["p1"], Entry("c1").Get(Players, null));
    }

    [Fact]
    public void AFieldTheAuthoritativeResponseOmitsIsClearedAndStaysMarked()
    {
        Profile("c1", En, "Team One", "CZ", "T1", ["p1"]);
        // the retracted country: a localized field the profile omits is gone
        Profile("c1", En, "Team One", null, "T1", ["p1"]);
        var entry = Entry("c1");
        Assert.Null(entry.Get(Country, En));
        Assert.True(entry.IsAuthoritative(Country, En));

        // and nothing another endpoint carries brings it back
        Fill("c1", Write.From(Schedule, En).Put(Country, "SK"));
        Assert.Null(Entry("c1").Get(Country, En));
    }

    [Fact]
    public void ALocalizedFieldTheEndpointMayLeaveOutIsKeptWhenItDoes()
    {
        _cache.WriteAuthoritative(
            "c1", Write.From(ProfileEndpoint, En).Put(Name, "Team One").Put(FullName, "Team One FC"), _cache.Stamp("c1"));
        _cache.WriteAuthoritative("c1", Write.From(ProfileEndpoint, En).Put(Name, "Team One"), _cache.Stamp("c1"));
        Assert.True(Entry("c1").IsAuthoritative(FullName, En));
        Assert.Equal("Team One FC", Entry("c1").Get(FullName, En)); // left out, not gone

        _cache.WriteAuthoritative("c1", Write.From(ProfileEndpoint, De).Put(Name, "Mannschaft Eins"), _cache.Stamp("c1"));
        Assert.False(Entry("c1").IsAuthoritative(FullName, De)); // nothing said of it in German
        Fill("c1", Write.From(Schedule, De).Put(FullName, "Mannschaft Eins FC"));
        Assert.Equal("Mannschaft Eins FC", Entry("c1").Get(FullName, De)); // so a fill may add it
    }

    [Fact]
    public void AnOlderFetchOfAnotherLocaleWritesItsLocaleButLeavesTheNewerSharedFields()
    {
        var english = _cache.Stamp("c1");
        var german = _cache.Stamp("c1");
        _cache.WriteAuthoritative(
            "c1",
            Write.From(ProfileEndpoint, De)
                .Put(Name, "Mannschaft")
                .Put(Abbreviation, "NEW")
                .Put(Players, ["p9"]),
            german);
        Assert.False(_cache.IsNewest("c1", ProfileEndpoint, english)); // a later fetch wrote since
        Assert.True(_cache.IsNewest("c1", ProfileEndpoint, german));
        _cache.WriteAuthoritative("c1", Write.From(ProfileEndpoint, En).Put(Name, "Team").Put(Abbreviation, "OLD"), english);
        var entry = Entry("c1");
        Assert.Equal("Team", entry.Get(Name, En)); // its own locale
        Assert.Equal("NEW", entry.Get(Abbreviation, null)); // the later fetch's
        Assert.Equal(["p9"], entry.Get(Players, null)); // always sent, and left out by the older fetch, but not its to clear
        Assert.True(_cache.IsFresh("c1", ProfileEndpoint, En));
    }

    [Fact]
    public void AnOlderFetchWritesASharedFieldTheNewerOneLeftOutAndDidNotClear()
    {
        var loose = new Endpoint("profile, loosely", [Name, Icon], [Name]);
        var english = _cache.Stamp("c1");
        var german = _cache.Stamp("c1");
        _cache.WriteAuthoritative("c1", Write.From(loose, De).Put(Name, "Mannschaft"), german);
        _cache.WriteAuthoritative("c1", Write.From(loose, En).Put(Name, "Team").Put(Icon, "old.png"), english);
        Assert.Equal("old.png", Entry("c1").Get(Icon, null)); // the newer fetch said nothing of it: as if they had answered in the order they started

        var french = _cache.Stamp("c1");
        var italian = _cache.Stamp("c1");
        _cache.WriteAuthoritative("c1", Write.From(loose, Italian).Put(Name, "Squadra").Put(Icon, "new.png"), italian);
        _cache.WriteAuthoritative("c1", Write.From(loose, French).Put(Name, "Equipe").Put(Icon, "older.png"), french);
        Assert.Equal("new.png", Entry("c1").Get(Icon, null)); // the newer fetch's
        Assert.Equal("Equipe", Entry("c1").Get(Name, French)); // its own locale
    }

    [Fact]
    public void AnOlderFetchDoesNotWriteBackASharedFieldTheNewerOneClearedByLeavingItOut()
    {
        Profile("c1", En, "Team", "CZ", "T1", ["p1"]);
        var english = _cache.Stamp("c1");
        var german = _cache.Stamp("c1");
        // always sent when it exists: the newer fetch leaving the abbreviation out says it is gone
        _cache.WriteAuthoritative(
            "c1",
            Write.From(ProfileEndpoint, De)
                .Put(Name, "Mannschaft")
                .Put(Country, "CZ")
                .Put(Players, ["p1"]),
            german);
        Assert.Null(Entry("c1").Get(Abbreviation, null)); // cleared by the newer fetch
        _cache.WriteAuthoritative(
            "c1",
            Write.From(ProfileEndpoint, En)
                .Put(Name, "Team")
                .Put(Country, "CZ")
                .Put(Abbreviation, "T1")
                .Put(Players, ["p1"]),
            english);
        var entry = Entry("c1");
        Assert.Null(entry.Get(Abbreviation, null)); // left cleared: the older fetch, answered last, does not write it back
        Assert.True(entry.IsAuthoritative(Abbreviation, null));
        Assert.Equal("Team", entry.Get(Name, En)); // its own locale
    }

    [Fact]
    public void ResponsesOfTwoEndpointsOfOneEntityDoNotHoldEachOtherBack()
    {
        var icons = _cache.Stamp("c1");
        var profile = _cache.Stamp("c1");
        Profile("c1", En, "Team One", "CZ", "T1", ["p1"]);
        Assert.True(_cache.WriteAuthoritative("c1", Write.From(Icons, En).Put(Icon, "icon.png"), icons));
        Assert.Equal("icon.png", Entry("c1").Get(Icon, null)); // the icons' own shared field, though a later profile fetch wrote first
        Assert.True(_cache.IsNewest("c1", Icons, icons));
        Assert.False(_cache.IsNewest("c1", ProfileEndpoint, icons)); // the profile's was written by a later fetch
        Assert.True(profile.Fetch > icons.Fetch);
    }

    [Fact]
    public void AFieldTheResponseSaysNothingOfIsKeptThoughItsEndpointAlwaysSendsIt()
    {
        Profile("c1", En, "Team One", "CZ", "T1", ["p1"]);
        _cache.WriteAuthoritative(
            "c1",
            Write.From(ProfileEndpoint, En)
                .Put(Name, "Team One")
                .Put(Country, "CZ")
                .Put(Players, ["p1"])
                .Unsaid(Abbreviation),
            Stamp("c1"));
        Assert.Equal("T1", Entry("c1").Get(Abbreviation, null));
    }

    [Fact]
    public void ASharedFieldIsClearedByOmissionOnlyWhenTheEndpointAlwaysSendsIt()
    {
        var alwaysSendsNothing = new Endpoint("profile, loosely", [Name, Abbreviation], []);
        _cache.WriteAuthoritative(
            "c1", Write.From(alwaysSendsNothing, En).Put(Name, "Team").Put(Abbreviation, "T"), _cache.Stamp("c1"));
        _cache.WriteAuthoritative("c1", Write.From(alwaysSendsNothing, De).Put(Name, "Mannschaft"), _cache.Stamp("c1"));
        Assert.Equal("T", Entry("c1").Get(Abbreviation, null)); // not always sent: kept

        Profile("c1", De, "Mannschaft", "CZ", null, []);
        Assert.Null(Entry("c1").Get(Abbreviation, null)); // always sent: gone
    }

    [Fact]
    public void SharedFieldsAreWrittenByAnAuthoritativeResponseInAnyLocale()
    {
        Profile("c1", En, "Team One", "CZ", "T1", ["p1"]);
        Profile("c1", De, "Mannschaft Eins", "CZ", "T-1", ["p1", "p9"]);
        var entry = Entry("c1");
        Assert.Equal("Team One", entry.Get(Name, En));
        Assert.Equal("Mannschaft Eins", entry.Get(Name, De));
        Assert.Equal("T-1", entry.Get(Abbreviation, null)); // last writer wins
        Assert.Equal(["p1", "p9"], entry.Get(Players, null));
    }

    [Fact]
    public void AnotherEndpointOnlyFillsWhatIsAbsentAndNeverMarksALocaleLoaded()
    {
        Fill("c1", Write.From(Schedule, En).Put(Name, "From A Schedule").Put(Icon, "icon.png"));
        var filled = Entry("c1");
        Assert.Equal("From A Schedule", filled.Get(Name, En));
        Assert.False(filled.IsLoaded(ProfileEndpoint, En)); // a fill marks nothing loaded
        Assert.False(_cache.IsFresh("c1", ProfileEndpoint, En));

        Profile("c1", En, "Team One", "CZ", "T1", []);
        Fill("c1", Write.From(Schedule, En).Put(Name, "Stale Schedule Name").Put(Country, "SK"));
        var entry = Entry("c1");
        Assert.Equal("Team One", entry.Get(Name, En)); // written by the profile
        Assert.Equal("CZ", entry.Get(Country, En));
        Assert.Equal("icon.png", entry.Get(Icon, null)); // the profile is not authoritative for it

        // a fill in another locale adds that locale's name
        Fill("c1", Write.From(Schedule, De).Put(Name, "Mannschaft"));
        Assert.Equal("Mannschaft", Entry("c1").Get(Name, De));
        Assert.False(Entry("c1").IsLoaded(ProfileEndpoint, De));

        // its own authoritative endpoint replaces what a fill put, and a fill no longer can
        _cache.WriteAuthoritative("c1", Write.From(Icons, En).Put(Icon, "new.png"), _cache.Stamp("c1"));
        Fill("c1", Write.From(Schedule, En).Put(Icon, "old.png"));
        Assert.Equal("new.png", Entry("c1").Get(Icon, null));
    }

    [Fact]
    public void AFetchThatStartedBeforeAnInvalidationIsThrownAway()
    {
        Profile("c1", En, "Team One", "CZ", "T1", []);
        var started = _cache.Stamp("c1");
        _cache.Invalidate("c1");

        var tombstone = Entry("c1");
        Assert.NotEqual(started.Generation, tombstone.Generation);
        Assert.Null(tombstone.Get(Name, En));
        Assert.False(tombstone.IsLoaded(ProfileEndpoint, En));

        Assert.False(_cache.WriteAuthoritative("c1", ProfileWrite(En, "Old Name"), started));
        Assert.Null(Entry("c1").Get(Name, En));
        Assert.Equal(1L, _cache.Discarded); // the stale fetch, counted

        // the caller reads again and fetches afresh
        Assert.True(_cache.WriteAuthoritative("c1", ProfileWrite(En, "New Name"), _cache.Stamp("c1")));
        Assert.Equal("New Name", Entry("c1").Get(Name, En));
        Assert.Equal(1L, _cache.Discarded); // a write is no discard
    }

    [Fact]
    public void AFillOfAnInvalidatedEntryOrOfAnAbandonedFetchIsCountedAsDiscarded()
    {
        var started = _cache.Stamp("c1");
        _cache.Invalidate("c1");
        Assert.False(_cache.Fill("c1", Write.From(Schedule, En).Put(Name, "Old"), started));
        Assert.Equal(1L, _cache.Discarded);

        Assert.False(_cache.Fill("c2", Write.From(Schedule, En).Put(Name, "Given Up"), _cache.Stamp("c2", () => true)));
        Assert.False(_cache.WriteAuthoritative("c2", ProfileWrite(En, "Given Up"), _cache.Stamp("c2", () => true)));
        Assert.Equal(3L, _cache.Discarded);

        Assert.True(_cache.Fill("c2", Write.From(Schedule, En).Put(Name, "Fine"), _cache.Stamp("c2")));
        Assert.Equal(3L, _cache.Discarded); // a fill is no discard
    }

    [Fact]
    public void AFetchThatStartedOnNothingIsThrownAwayWhenTheEntryWasInvalidatedMeanwhile()
    {
        var started = _cache.Stamp("c1");
        Assert.False(started.Present);
        _cache.Invalidate("c1");
        Assert.False(_cache.WriteAuthoritative("c1", ProfileWrite(En, "Old"), started));

        var dropped = _cache.Stamp("c2");
        Profile("c2", En, "Written Meanwhile", "CZ", "T", []);
        Assert.True(_cache.WriteAuthoritative("c2", ProfileWrite(En, "Also Fine"), dropped)); // another write created it: same generation, applies
    }

    [Fact]
    public void AnInvalidationCountsForAFetchThatStartedOnNoEntry()
    {
        var onNothing = _cache.Stamp("c1");
        _cache.Invalidate("c1");
        Assert.Null(_cache.Get("c1")); // no tombstone for a key without an entry
        Assert.Equal(0L, _cache.Size);
        Assert.False(_cache.WriteAuthoritative("c1", ProfileWrite(En, "Before The Change"), onNothing));

        var onOther = _cache.Stamp("c3");
        _cache.Invalidate("c4");
        Assert.True(_cache.WriteAuthoritative("c3", ProfileWrite(En, "Unrelated"), onOther)); // another key's invalidation says nothing about this one
    }

    [Fact]
    public void AnInvalidationTheSizeBoundForgotStillStopsAFetchThatStartedOnNoEntry()
    {
        var small = new EntityCache<string>("competitor", 10, TimeSpan.FromHours(24), LongestFetch, _clock);
        var onNothing = small.Stamp("c1");
        small.Invalidate("c1");
        for (int i = 0; i < 10_000 && small.RemembersInvalidation("c1"); i++)
        {
            small.Invalidate("other " + i.ToString(CultureInfo.InvariantCulture));
        }

        Assert.False(small.RemembersInvalidation("c1")); // evicted for room while a fetch could still run
        Assert.True(small.ForgottenForRoom > 0); // and counted
        Assert.False(small.WriteAuthoritative("c1", ProfileWrite(En, "Before The Change"), onNothing));
        Assert.True(small.WriteAuthoritative("c1", ProfileWrite(En, "After"), small.Stamp("c1"))); // a fetch that started after it writes
    }

    [Fact]
    public void UnrelatedInvalidationsTwiceAsManyAsTheEntriesDoNotStopAnotherKeysFetch()
    {
        var small = new EntityCache<string>("competitor", 10, TimeSpan.FromHours(24), LongestFetch, _clock);
        var onNothing = small.Stamp("c1");
        for (int i = 0; i < 20; i++)
        {
            small.Invalidate("other " + i.ToString(CultureInfo.InvariantCulture));
        }

        Assert.Equal(0L, small.ForgottenForRoom);
        Assert.True(small.WriteAuthoritative("c1", ProfileWrite(En, "Team One"), onNothing));
    }

    [Fact]
    public void AnInvalidationIsRememberedForTheLongestFetchAndStillStopsAnOlderOne()
    {
        var onNothing = _cache.Stamp("c1");
        _cache.Invalidate("c1");
        _time.Advance(LongestFetch + TimeSpan.FromSeconds(1));
        Assert.False(_cache.RemembersInvalidation("c1")); // forgotten after the longest fetch
        Assert.Equal(0L, _cache.ForgottenForRoom); // aged out, not for room
        Assert.False(_cache.WriteAuthoritative("c1", ProfileWrite(En, "Before The Change"), onNothing)); // a fetch older than any fetch runs gives way all the same
        Assert.True(_cache.WriteAuthoritative("c1", ProfileWrite(En, "After"), _cache.Stamp("c1")));
    }

    [Fact]
    public void AFetchWhoseInvalidationAgesOutUnderItStillWrites()
    {
        _cache.Invalidate("c1");
        _time.Advance(LongestFetch - TimeSpan.FromSeconds(1));
        var afterIt = _cache.Stamp("c1");
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.False(_cache.RemembersInvalidation("c1"));
        Assert.True(_cache.WriteAuthoritative("c1", ProfileWrite(En, "Team One"), afterIt)); // nothing happened to the key since the fetch started
    }

    [Fact]
    public void AnEntryDroppedAndMadeAgainIsNotTheOneTheFetchStartedWith()
    {
        Profile("c2", En, "Two", "CZ", "T2", []);
        var onEntry = _cache.Stamp("c2");
        _cache.Invalidate("c2");
        _time.Advance(TimeSpan.FromHours(25));
        Assert.Null(_cache.Get("c2")); // the tombstone expired
        Fill("c2", Write.From(Schedule, En).Put(Country, "SK"));
        Assert.False(_cache.WriteAuthoritative("c2", ProfileWrite(En, "Before The Change"), onEntry));
    }

    [Fact]
    public void EachAuthoritativeEndpointIsFreshOnItsOwn()
    {
        _cache.WriteAuthoritative("c1", Write.From(Icons, En).Put(Icon, "icon.png"), _cache.Stamp("c1"));
        Assert.True(_cache.IsFresh("c1", Icons, En));
        Assert.False(_cache.IsFresh("c1", ProfileEndpoint, En)); // the profile was never fetched
    }

    [Fact]
    public void AFetchWhoseEntryWasDroppedMeanwhileIsThrownAway()
    {
        Profile("c1", En, "One", "CZ", "T1", []);
        var started = _cache.Stamp("c1");
        _time.Advance(TimeSpan.FromHours(25));
        Assert.Null(_cache.Get("c1")); // expired
        Assert.False(_cache.WriteAuthoritative("c1", ProfileWrite(En, "One Again"), started));
    }

    [Fact]
    public void EachLocaleIsFreshForTheAgeOfItsOwnFetch()
    {
        var matches = new EntityCache<string>("match", 100, TimeSpan.FromHours(12), LongestFetch, _clock);
        matches.WriteAuthoritative("m1", ProfileWrite(En, "Match"), matches.Stamp("m1"));
        _time.Advance(TimeSpan.FromHours(11));
        matches.WriteAuthoritative("m1", ProfileWrite(De, "Spiel"), matches.Stamp("m1"));
        _time.Advance(TimeSpan.FromHours(2));
        Assert.False(matches.IsFresh("m1", NameOnly, En)); // fetched 13 hours ago
        Assert.True(matches.IsFresh("m1", NameOnly, De)); // fetched 2 hours ago
        var entry = matches.Get("m1");
        Assert.NotNull(entry);
        Assert.Equal("Match", entry.Get(Name, En)); // still held until refetched
    }

    [Fact]
    public void AnEntryIsDroppedItsAgeAfterItsLastWriteAndTheCacheIsBounded()
    {
        Profile("c1", En, "Team One", "CZ", "T1", []);
        _time.Advance(TimeSpan.FromHours(24) + TimeSpan.FromSeconds(1));
        Assert.Null(_cache.Get("c1"));

        var bounded = new EntityCache<string>("competitor", 3, TimeSpan.FromHours(24), LongestFetch, _clock);
        for (int i = 0; i < 10; i++)
        {
            string key = "c" + i.ToString(CultureInfo.InvariantCulture);
            bounded.Fill(
                key,
                Write.From(Schedule, En).Put(Name, "Team " + i.ToString(CultureInfo.InvariantCulture)),
                bounded.Stamp(key));
        }

        Assert.Equal(3L, bounded.Size);
    }

    [Fact]
    public void AWriteThatChangesNothingDoesNotKeepAnEntryAlive()
    {
        Profile("c1", En, "Team One", "CZ", "T1", []);
        _time.Advance(TimeSpan.FromHours(20));
        // a schedule that carries only what the profile wrote adds nothing, and so is no write
        Fill("c1", Write.From(Schedule, En).Put(Name, "Team One"));
        _time.Advance(TimeSpan.FromHours(5));
        Assert.Null(_cache.Get("c1")); // 24 hours after its last change
        Fill("c9", Write.From(Schedule, En));
        Assert.Null(_cache.Get("c9")); // a fill of nothing leaves nothing
    }

    [Fact]
    public void ClearLeavesATombstoneForEveryEntry()
    {
        Profile("c1", En, "One", "CZ", "T1", []);
        Profile("c2", En, "Two", "CZ", "T2", []);
        var started = _cache.Stamp("c1");
        _cache.Clear();
        Assert.Null(Entry("c1").Get(Name, En));
        Assert.Null(Entry("c2").Get(Name, En));
        Assert.False(_cache.WriteAuthoritative("c1", ProfileWrite(En, "One"), started));
    }

    [Fact]
    public void ASideLoadThatStartedBeforeAnInvalidationFillsNothing()
    {
        Profile("c1", En, "Team One", "CZ", "T1", []);
        var onEntry = _cache.Stamp("c1");
        var onNothing = _cache.Stamp("c2");
        _cache.Invalidate("c1");
        _cache.Invalidate("c2");
        Assert.False(_cache.Fill("c1", Write.From(Schedule, En).Put(Name, "Team One"), onEntry));
        Assert.Null(Entry("c1").Get(Name, En)); // the tombstone stays empty
        Assert.False(_cache.Fill("c2", Write.From(Schedule, En).Put(Name, "Team Two"), onNothing));
        Assert.Null(_cache.Get("c2"));
        Assert.True(Fill("c1", Write.From(Schedule, En).Put(Name, "Team One")));
        Assert.Equal("Team One", Entry("c1").Get(Name, En));
    }

    [Fact]
    public void AnAuthoritativeResponseDoesNotBringBackAFieldItsOwnerCleared()
    {
        Profile("c1", En, "Team One", "CZ", "T1", []);
        Profile("c1", En, "Team One", null, "T1", []);
        _cache.WriteAuthoritative(
            "c1", Write.From(Icons, En).Put(Icon, "icon.png").Put(Country, "SK"), _cache.Stamp("c1"));
        Assert.Null(Entry("c1").Get(Country, En)); // retracted by the profile
        Assert.True(Entry("c1").IsAuthoritative(Country, En));
        Assert.Equal("icon.png", Entry("c1").Get(Icon, null));
    }

    [Fact]
    public void ClearStopsAFetchThatStartedOnNoEntry()
    {
        var onNothing = _cache.Stamp("c5");
        _cache.Clear();
        Assert.False(_cache.WriteAuthoritative("c5", ProfileWrite(En, "Before The Clear"), onNothing));
        Assert.True(_cache.WriteAuthoritative("c5", ProfileWrite(En, "After"), _cache.Stamp("c5")));
    }

    [Fact]
    public void AnInvalidationWaitsForAWriteThatIsMakingTheEntry()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var signalled = new ManualResetEventSlim(false);
        Thread? invalidation = null;
        Exception? invalidationFailure = null;
        Exception? writeFailure = null;
        bool written = false;
        _cache.InsideWrite = () =>
        {
            invalidation = new Thread(() =>
            {
                try
                {
                    signalled.Set();
                    _cache.Invalidate("c8");
                }
                catch (Exception exception)
                {
                    invalidationFailure = exception;
                }
            })
            { IsBackground = true };
            invalidation.Start();
            signalled.Wait(cancellation);
            Assert.True(_cache.Gate.IsHeldByCurrentThread);
            bool entered = true;
            var third = new Thread(() =>
            {
                entered = _cache.Gate.TryEnter();
                if (entered)
                {
                    _cache.Gate.Exit();
                }
            })
            { IsBackground = true };
            third.Start();
            third.Join();
            Assert.False(entered);
            Assert.True(invalidation.IsAlive); // it waits for the entry being made
        };
        var onNothing = _cache.Stamp("c8");
        var write = new Thread(() =>
        {
            try
            {
                written = _cache.WriteAuthoritative("c8", ProfileWrite(En, "Before"), onNothing);
            }
            catch (Exception exception)
            {
                writeFailure = exception;
            }
        })
        { IsBackground = true };
        write.Start();
        write.Join();
        Assert.Null(writeFailure);
        Assert.NotNull(invalidation);
        invalidation!.Join();
        Assert.Null(invalidationFailure);
        Assert.True(written);
        Assert.Null(Entry("c8").Get(Name, En)); // the write came first, and the invalidation emptied it
    }

    [Fact]
    public void ClearWaitsForAWriteUnderWaySoItCannotMakeAnEntryAfterTheClear()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var signalled = new ManualResetEventSlim(false);
        Thread? clear = null;
        Exception? clearFailure = null;
        Exception? writeFailure = null;
        bool written = false;
        _cache.InsideWrite = () =>
        {
            clear = new Thread(() =>
            {
                try
                {
                    signalled.Set();
                    _cache.Clear();
                }
                catch (Exception exception)
                {
                    clearFailure = exception;
                }
            })
            { IsBackground = true };
            clear.Start();
            signalled.Wait(cancellation);
            Assert.True(_cache.Gate.IsHeldByCurrentThread);
            bool entered = true;
            var third = new Thread(() =>
            {
                entered = _cache.Gate.TryEnter();
                if (entered)
                {
                    _cache.Gate.Exit();
                }
            })
            { IsBackground = true };
            third.Start();
            third.Join();
            Assert.False(entered);
            Assert.True(clear.IsAlive); // it waits for the entry being made
        };
        var onNothing = _cache.Stamp("c6");
        var write = new Thread(() =>
        {
            try
            {
                written = _cache.WriteAuthoritative("c6", ProfileWrite(En, "Before"), onNothing);
            }
            catch (Exception exception)
            {
                writeFailure = exception;
            }
        })
        { IsBackground = true };
        write.Start();
        write.Join();
        Assert.Null(writeFailure);
        Assert.NotNull(clear);
        clear!.Join();
        Assert.Null(clearFailure);
        Assert.True(written);
        Assert.Null(Entry("c6").Get(Name, En)); // the write came first, and the clear emptied it
    }

    [Fact]
    public void AnAuthoritativeResponseFillsWhatItCarriesOfFieldsAnotherEndpointOwns()
    {
        Assert.True(_cache.WriteAuthoritative(
            "c1", Write.From(Icons, En).Put(Icon, "icon.png").Put(Name, "Team"), _cache.Stamp("c1")));
        Assert.Equal("Team", Entry("c1").Get(Name, En)); // filled
        Assert.False(Entry("c1").IsAuthoritative(Name, En));

        Profile("c1", En, "Team One", "CZ", "T1", []);
        _cache.WriteAuthoritative(
            "c1", Write.From(Icons, En).Put(Icon, "new.png").Put(Name, "Team"), _cache.Stamp("c1"));
        Assert.Equal("Team One", Entry("c1").Get(Name, En)); // the profile's name is not overwritten
        Assert.Equal("new.png", Entry("c1").Get(Icon, null));
    }

    [Fact]
    public void ALocalizedFieldNeedsItsLocale()
    {
        Assert.Throws<ArgumentException>(() => Write.From(Schedule, null).Put(Name, "x"));
        Assert.Throws<ArgumentException>(() =>
            _cache.WriteAuthoritative("c1", Write.From(ProfileEndpoint, null), _cache.Stamp("c1")));
        Assert.Throws<ArgumentException>(() => new Endpoint("odd", [Name], [Icon]));
    }

    [Theory]
    [InlineData(30L)]
    [InlineData(-30L)]
    public void AStepOfTheWallClockMakesNoEntryStaleOrGone(long minutes)
    {
        var split = new SplitClock();
        var aging = new EntityCache<string>("competitor", 100, TimeSpan.FromMinutes(20), LongestFetch, FeedClock.Of(split));
        aging.WriteAuthoritative("c1", Write.From(ProfileEndpoint, En).Put(Name, "Team One"), aging.Stamp("c1"));

        split.StepWall(TimeSpan.FromMinutes(minutes));
        Assert.True(aging.IsFresh("c1", ProfileEndpoint, En));
        var entry = aging.Get("c1");
        Assert.NotNull(entry);
        Assert.Equal("Team One", entry.Get(Name, En));
    }

    [Theory]
    [InlineData(30L)]
    [InlineData(0L)]
    [InlineData(-30L)]
    public void AnEntryAgesByTheMonotonicClockWhateverTheWallClockSays(long minutes)
    {
        var split = new SplitClock();
        var aging = new EntityCache<string>("competitor", 100, TimeSpan.FromMinutes(20), LongestFetch, FeedClock.Of(split));
        aging.WriteAuthoritative("c1", Write.From(ProfileEndpoint, En).Put(Name, "Team One"), aging.Stamp("c1"));

        split.AdvanceMono(TimeSpan.FromMinutes(21));
        split.StepWall(TimeSpan.FromMinutes(minutes));
        Assert.False(aging.IsFresh("c1", ProfileEndpoint, En));
        Assert.Null(aging.Get("c1")); // dropped after its age
    }

    [Fact]
    public void AnInvalidationIsRememberedForTheLongestFetchOnTheMonotonicClock()
    {
        var split = new SplitClock();
        var aging = new EntityCache<string>("competitor", 100, TimeSpan.FromHours(24), LongestFetch, FeedClock.Of(split));
        aging.Invalidate("c1");

        split.StepWall(TimeSpan.FromMinutes(30));
        Assert.True(aging.RemembersInvalidation("c1")); // no fetch has run for 30 minutes of the wall clock, and none for a second of the real one

        split.AdvanceMono(LongestFetch + TimeSpan.FromSeconds(1));
        split.StepWall(TimeSpan.FromMinutes(-30));
        Assert.False(aging.RemembersInvalidation("c1")); // longer than any fetch runs
    }

    private void Profile(
        string key,
        CultureInfo locale,
        string name,
        string? country,
        string? abbreviation,
        List<string> players)
    {
        Write write = Write.From(ProfileEndpoint, locale)
            .Put(Name, name)
            .Put(Country, country)
            .Put(Abbreviation, abbreviation)
            .Put(Players, players);
        Assert.True(_cache.WriteAuthoritative(key, write, _cache.Stamp(key)));
    }

    private static Write ProfileWrite(CultureInfo locale, string name)
    {
        return Write.From(new Endpoint("name only", [Name], []), locale)
            .Put(Name, name);
    }

    /// <summary>A fill from a side-load that started just now.</summary>
    private bool Fill(string key, Write write)
    {
        return _cache.Fill(key, write, _cache.Stamp(key));
    }

    private Stamp Stamp(string key)
    {
        return _cache.Stamp(key);
    }

    private Entry Entry(string key)
    {
        var entry = _cache.Get(key);
        Assert.NotNull(entry);
        return entry;
    }
}
