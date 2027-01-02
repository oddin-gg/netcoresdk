using System.Globalization;
using System.Text;
using System.Xml;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Internal.Xml;
using Oddin.OddsFeedSdk.Tests.Internal.Dispatch;
using Oddin.OddsFeedSdk.Tests.Xml;
using Xunit;
using static Oddin.OddsFeedSdk.Internal.Entity.MatchFields;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>What the API's responses and the feed's live status write about a match, from the schema's fixtures.</summary>
public class MatchWritesTest
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly URN Match = new("od:match:198314");
    private static readonly int[] FivePeriods = [1, 2, 3, 4, 5];
    private static readonly int[] ThreePeriods = [1, 2, 3];
    private static readonly int[] UnorderedPeriods = [3, 1, 2];

    private readonly SplitClock _time = new();
    private readonly FeedClock _clock;
    private readonly EntityCache<URN> _matches;
    private readonly LiveState<URN> _live;

    public MatchWritesTest()
    {
        _clock = FeedClock.Of(_time);
        _matches = new EntityCache<URN>("match", 100, TimeSpan.FromHours(12), TimeSpan.FromMinutes(1), _clock);
        _live = new LiveState<URN>(100, _clock);
    }

    [Fact]
    public void ASummaryWritesTheMatchAndItsLiveStatusWithItsWinner()
    {
        var summary = Decode<matchSummaryEndpoint>("rest/match_summary/match_summary.xml");
        _matches.WriteAuthoritative(Match, MatchWrites.Summary(summary.sport_event!, En), _matches.Stamp(Match));
        var match = _matches.Get(Match)!;
        Assert.Equal("Team Alpha vs Team Beta", match.Get(Name, En));
        Assert.Equal(new URN("od:sport:23"), match.Get(SportId, null));
        Assert.Equal(new URN("od:tournament:1042"), match.Get(TournamentId, null));
        Assert.Equal(
            new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Utc),
            match.Get(Scheduled, null));
        Assert.Null(match.Get(ScheduledEnd, null));
        Assert.Equal(
            new[]
            {
                new CompetitorRef(new URN("od:competitor:47214"), "home"),
                new CompetitorRef(new URN("od:competitor:47215"), "away"),
            },
            match.Get(Competitors, null));
        Assert.Null(match.Get(LiveOdds, null));

        _live.RestWriteIfQuiet(Match, MatchWrites.Live(summary.sport_event_status!), () => false);
        var values = _live.Get(Match)!;
        Assert.Equal(EventStatus.Finished, values.Get(Status));
        Assert.Equal(1, values.Get(MatchStatusId));
        Assert.Equal(3.0, values.Get(HomeScore));
        Assert.Equal(2.0, values.Get(AwayScore));
        Assert.Equal(true, values.Get(ScoreboardAvailable));
        Assert.Null(values.Get(MatchFields.Scoreboard));
        Assert.Equal(new URN("od:competitor:47214"), values.Get(WinnerId));
        var periods = values.Get(PeriodScores)!;
        Assert.Equal(5, periods.Count);
        Assert.Equal("round", periods[0].Type);
        Assert.Equal(1, periods[0].PeriodNumber);
        Assert.Equal(1.0, periods[0].HomeScore);
    }

    [Fact]
    public void ARetractedWinnerGoesWithTheNextSummary()
    {
        var status = Decode<matchSummaryEndpoint>("rest/match_summary/match_summary.xml").sport_event_status!;
        _live.RestWriteIfQuiet(Match, MatchWrites.Live(status), () => false);
        status.winner_id = null;
        status.home_scoreSpecified = false;
        _live.RestWriteIfQuiet(Match, MatchWrites.Live(status), () => false);
        var values = _live.Get(Match)!;
        Assert.Null(values.Get(WinnerId));
        Assert.Equal(3.0, values.Get(HomeScore));
    }

    [Fact]
    public void AWinnerThatIsNotAUrnKeepsTheWinnerHeld()
    {
        var status = Decode<matchSummaryEndpoint>("rest/match_summary/match_summary.xml").sport_event_status!;
        _live.RestWriteIfQuiet(Match, MatchWrites.Live(status), () => false);
        status.winner_id = "not a urn";
        _live.RestWriteIfQuiet(Match, MatchWrites.Live(status), () => false);
        Assert.Equal(new URN("od:competitor:47214"), _live.Get(Match)!.Get(WinnerId));
    }

    [Fact]
    public void ALiveMessageWritesItsWinnerAndOneWithoutKeepsIt()
    {
        var closing = (Oddin.OddsFeedSdk.AMQP.Messages.odds_change)FeedDecoder.Decode(
            Encoding.UTF8.GetBytes(Fixture("feed/odds_change/odds_change_closed_with_winner.xml")));
        _live.FeedWriteIfNewer(
            Match, 1, 1, 0, _clock.MonoMillis(), MatchWrites.Live(closing.sport_event_status!));
        Assert.Equal(new URN("od:competitor:47214"), _live.Get(Match)!.Get(WinnerId));

        var without = new Oddin.OddsFeedSdk.AMQP.Messages.sportEventStatus { status = 4, statusSpecified = true };
        _live.FeedWriteIfNewer(Match, 1, 2, 0, _clock.MonoMillis(), MatchWrites.Live(without));
        without.winner_id = "not a urn";
        _live.FeedWriteIfNewer(Match, 1, 3, 0, _clock.MonoMillis(), MatchWrites.Live(without));
        Assert.Equal(new URN("od:competitor:47214"), _live.Get(Match)!.Get(WinnerId));
    }

    [Fact]
    public void ASummarysWinnerAloneIsWhatItFills()
    {
        var status = Decode<matchSummaryEndpoint>("rest/match_summary/match_summary.xml").sport_event_status!;
        var kickOff = new Oddin.OddsFeedSdk.AMQP.Messages.sportEventStatus { status = 1, statusSpecified = true };
        _live.FeedWriteIfNewer(Match, 1, 1, 0, _clock.MonoMillis(), MatchWrites.Live(kickOff));
        Assert.True(_live.RestFill(Match, MatchWrites.Winner(status), () => false));
        var values = _live.Get(Match)!;
        Assert.Equal(new URN("od:competitor:47214"), values.Get(WinnerId));
        Assert.Equal(EventStatus.Live, values.Get(Status));
        Assert.Null(values.Get(HomeScore));

        status.winner_id = null;
        Assert.False(_live.RestFill(Match, MatchWrites.Winner(status), () => false));
    }

    [Fact]
    public void PeriodScoresAreInPeriodOrderWhateverOrderTheyCameIn()
    {
        var summary = Decode<matchSummaryEndpoint>("rest/match_summary/match_summary.xml");
        summary.sport_event_status!.period_scores!.period_score.Reverse();
        _live.RestWriteIfQuiet(Match, MatchWrites.Live(summary.sport_event_status), () => false);
        Assert.Equal(
            FivePeriods,
            _live.Get(Match)!.Get(PeriodScores)!.Select(period => period.PeriodNumber));

        var message = new Oddin.OddsFeedSdk.AMQP.Messages.sportEventStatus();
        var periods = new Oddin.OddsFeedSdk.AMQP.Messages.periodscoresType();
        foreach (int number in UnorderedPeriods)
        {
            var period = new Oddin.OddsFeedSdk.AMQP.Messages.periodScoreType { type = "map", number = number };
            periods.period_score.Add(period);
        }

        message.period_scores = periods;
        var fromFeed = new LiveState<URN>(100, _clock);
        fromFeed.FeedWriteIfNewer(Match, 1, 1, 0, _clock.MonoMillis(), MatchWrites.Live(message));
        Assert.Equal(
            ThreePeriods,
            fromFeed.Get(Match)!.Get(PeriodScores)!.Select(period => period.PeriodNumber));
    }

    [Fact]
    public void ACricketSummaryAndLiveMessageCarryTheSameScoreboard()
    {
        var summary = Decode<matchSummaryEndpoint>("rest/match_summary/match_summary_cricket_scoreboard.xml");
        _live.RestWriteIfQuiet(Match, MatchWrites.Live(summary.sport_event_status!), () => false);
        var fromRest = _live.Get(Match)!.Get(MatchFields.Scoreboard)!;

        var message = (Oddin.OddsFeedSdk.AMQP.Messages.odds_change)FeedDecoder.Decode(
            Encoding.UTF8.GetBytes(Fixture("feed/odds_change/odds_change_cricket_scoreboard.xml")));
        var other = new LiveState<URN>(100, _clock);
        other.FeedWriteIfNewer(
            Match, 3, 1, 0, _clock.MonoMillis(), MatchWrites.Live(message.sport_event_status!));
        var fromFeed = other.Get(Match)!;
        var scoreboard = fromFeed.Get(MatchFields.Scoreboard)!;

        // the summary's fixture has the match clock too, the message's not
        Assert.Equal(fromRest with { Time = null, GameTime = null, ElapsedTime = null }, scoreboard);
        Assert.Equal(1800, fromRest.Time);
        Assert.Equal(1800, fromRest.GameTime);
        Assert.Equal(1800, fromRest.ElapsedTime);
        Assert.Null(scoreboard.Time);
        Assert.Equal(156, scoreboard.HomeRuns);
        Assert.Equal(6, scoreboard.AwayWicketsFallen);
        Assert.Equal(3, scoreboard.HomeBallsPlayed);
        Assert.Equal(18, scoreboard.AwayOversPlayed);
        Assert.Equal(true, scoreboard.HomeWonCoinToss);
        Assert.Equal(false, scoreboard.AwayBatting);
        Assert.Equal(1, scoreboard.Inning);
        Assert.Equal(EventStatus.Live, fromFeed.Get(Status));
        Assert.Equal(0, fromFeed.Get(MatchStatusId));
        var inning = fromFeed.Get(PeriodScores)![0];
        Assert.Equal(156, inning.HomeRuns);
        Assert.Equal(18, inning.AwayOversPlayed);
        Assert.Equal(true, inning.HomeWonCoinToss);
        Assert.Equal(inning, _live.Get(Match)!.Get(PeriodScores)![0]);
    }

    [Theory]
    [InlineData("clock_running=\"true\"", true)]
    [InlineData("clock_running=\"false\"", false)]
    [InlineData("", null)]
    public void ALiveMessageSaysWhetherTheClockRuns(string attribute, bool? expected)
    {
        var xml = Fixture("feed/odds_change/odds_change_ehockey_scoreboard.xml")
            .Replace("clock_running=\"false\"", attribute);
        var message = (Oddin.OddsFeedSdk.AMQP.Messages.odds_change)FeedDecoder.Decode(Encoding.UTF8.GetBytes(xml));
        _live.FeedWriteIfNewer(
            Match, 1, 1, 0, _clock.MonoMillis(), MatchWrites.Live(message.sport_event_status!));
        var scoreboard = _live.Get(Match)!.Get(MatchFields.Scoreboard)!;
        Assert.Equal(expected, scoreboard.ClockRunning);
        Assert.Equal(754, scoreboard.Time);
    }

    [Theory]
    [InlineData(" clock_running=\"true\"", true)]
    [InlineData(" clock_running=\"false\"", false)]
    [InlineData("", null)]
    public void ASummaryDoesTheSame(string attribute, bool? expected)
    {
        var xml = Fixture("rest/match_summary/match_summary_cricket_scoreboard.xml")
            .Replace("elapsed_time=\"1800\"", "elapsed_time=\"1800\"" + attribute);
        var summary = RestDecoder.Decode<matchSummaryEndpoint>(Encoding.UTF8.GetBytes(xml));
        _live.RestWriteIfQuiet(Match, MatchWrites.Live(summary.sport_event_status!), () => false);
        var scoreboard = _live.Get(Match)!.Get(MatchFields.Scoreboard)!;
        Assert.Equal(expected, scoreboard.ClockRunning);
        Assert.Equal(1800, scoreboard.ElapsedTime);
    }

    [Fact]
    public void ALiveMessageWithoutAScoreboardKeepsTheScoreboardWithTheClockUnknown()
    {
        var running = Fixture("feed/odds_change/odds_change_ehockey_scoreboard.xml")
            .Replace("clock_running=\"false\"", "clock_running=\"true\"");
        _live.FeedWriteIfNewer(Match, 1, 1, 0, _clock.MonoMillis(), MatchWrites.Live(FeedStatus(running)));
        var before = _live.Get(Match)!.Get(MatchFields.Scoreboard)!;
        Assert.Equal(true, before.ClockRunning);

        var over = new Oddin.OddsFeedSdk.AMQP.Messages.sportEventStatus
        {
            status = 4,
            statusSpecified = true,
            scoreboard_available = false,
            scoreboard_availableSpecified = true,
        };
        _live.FeedWriteIfNewer(Match, 1, 2, 0, _clock.MonoMillis(), MatchWrites.Live(over));

        var after = _live.Get(Match)!.Get(MatchFields.Scoreboard)!;
        Assert.Null(after.ClockRunning);
        Assert.Equal(1, after.HomeGoals);
        Assert.Equal(754, after.Time);
        Assert.Equal(before with { ClockRunning = null }, after);
    }

    [Fact]
    public void ASummaryWithoutAScoreboardKeepsTheScoreboardWithTheClockUnknown()
    {
        var xml = Fixture("rest/match_summary/match_summary_cricket_scoreboard.xml")
            .Replace("elapsed_time=\"1800\"", "elapsed_time=\"1800\" clock_running=\"true\"");
        var summary = RestDecoder.Decode<matchSummaryEndpoint>(Encoding.UTF8.GetBytes(xml));
        _live.RestWriteIfQuiet(Match, MatchWrites.Live(summary.sport_event_status!), () => false);
        var before = _live.Get(Match)!.Get(MatchFields.Scoreboard)!;
        Assert.Equal(true, before.ClockRunning);

        var over = new Oddin.OddsFeedSdk.API.Models.sportEventStatus { status = "closed" };
        _live.RestWriteIfQuiet(Match, MatchWrites.Live(over), () => false);

        var after = _live.Get(Match)!.Get(MatchFields.Scoreboard)!;
        Assert.Null(after.ClockRunning);
        Assert.Equal(156, after.HomeRuns);
        Assert.Equal(1800, after.ElapsedTime);
        Assert.Equal(before with { ClockRunning = null }, after);
    }

    [Fact]
    public void ALiveMessageWithAScoreboardSaysTheClockStopped()
    {
        var running = Fixture("feed/odds_change/odds_change_ehockey_scoreboard.xml")
            .Replace("clock_running=\"false\"", "clock_running=\"true\"");
        _live.FeedWriteIfNewer(Match, 1, 1, 0, _clock.MonoMillis(), MatchWrites.Live(FeedStatus(running)));
        var stopped = Fixture("feed/odds_change/odds_change_ehockey_scoreboard.xml");
        _live.FeedWriteIfNewer(Match, 1, 2, 0, _clock.MonoMillis(), MatchWrites.Live(FeedStatus(stopped)));
        Assert.Equal(false, _live.Get(Match)!.Get(MatchFields.Scoreboard)!.ClockRunning);
    }

    [Fact]
    public void AStatusWithoutAScoreboardLeavesNoScoreboardWhereThereWasNone()
    {
        var bare = new Oddin.OddsFeedSdk.AMQP.Messages.sportEventStatus();
        _live.FeedWriteIfNewer(Match, 1, 1, 0, _clock.MonoMillis(), MatchWrites.Live(bare));
        Assert.Null(_live.Get(Match)!.Get(MatchFields.Scoreboard));
    }

    [Fact]
    public void ALiveMessageWithoutScoresKeepsThose()
    {
        var message = new Oddin.OddsFeedSdk.AMQP.Messages.sportEventStatus { status = 1, statusSpecified = true };
        _live.RestWriteIfQuiet(
            Match,
            LiveWrite.Of().Put(HomeScore, 1.0).Put(AwayScore, 2.0).Put(ScoreboardAvailable, true),
            () => false);
        _live.FeedWriteIfNewer(Match, 1, 1, 0, _clock.MonoMillis(), MatchWrites.Live(message));
        var values = _live.Get(Match)!;
        Assert.Equal(EventStatus.Live, values.Get(Status));
        Assert.Equal(1.0, values.Get(HomeScore));
        Assert.Equal(2.0, values.Get(AwayScore));
        Assert.Equal(true, values.Get(ScoreboardAvailable));
        Assert.Null(values.Get(PeriodScores));
    }

    [Fact]
    public void ASummaryWithoutOptionalValuesKeepsThose()
    {
        _live.RestWriteIfQuiet(
            Match,
            LiveWrite.Of()
                .Put(MatchStatusId, 51)
                .Put(HomeScore, 1.0)
                .Put(AwayScore, 2.0)
                .Put(ScoreboardAvailable, true),
            () => false);
        var status = new Oddin.OddsFeedSdk.API.Models.sportEventStatus { status = "live" };
        _live.RestWriteIfQuiet(Match, MatchWrites.Live(status), () => false);
        var values = _live.Get(Match)!;
        Assert.Equal(EventStatus.Live, values.Get(Status));
        Assert.Equal(51, values.Get(MatchStatusId));
        Assert.Equal(1.0, values.Get(HomeScore));
        Assert.Equal(2.0, values.Get(AwayScore));
        Assert.Equal(true, values.Get(ScoreboardAvailable));
    }

    [Fact]
    public void PeriodScoresAndAScoreboardLeftOutAreKeptFromEitherSide()
    {
        var cricket = Decode<matchSummaryEndpoint>("rest/match_summary/match_summary_cricket_scoreboard.xml");
        _live.RestWriteIfQuiet(Match, MatchWrites.Live(cricket.sport_event_status!), () => false);
        var before = _live.Get(Match)!;

        var bare = new Oddin.OddsFeedSdk.API.Models.sportEventStatus { status = "live" };
        _live.RestWriteIfQuiet(Match, MatchWrites.Live(bare), () => false);
        var feedBare = new Oddin.OddsFeedSdk.AMQP.Messages.sportEventStatus();
        _live.FeedWriteIfNewer(Match, 1, 1, 0, _clock.MonoMillis(), MatchWrites.Live(feedBare));

        var after = _live.Get(Match)!;
        Assert.Equal(before.Get(PeriodScores)!.ToArray(), after.Get(PeriodScores)!.ToArray());
        Assert.NotEmpty(after.Get(PeriodScores)!);
        Assert.Equal(before.Get(MatchFields.Scoreboard), after.Get(MatchFields.Scoreboard));
        Assert.NotNull(after.Get(MatchFields.Scoreboard));
        Assert.Equal(EventStatus.Unknown, after.Get(Status));
    }

    [Fact]
    public void AFixtureWritesItsOwnFieldsAndFillsTheMatch()
    {
        var fixture = Decode<fixturesEndpoint>("rest/fixtures_fixture/fixtures_fixture.xml").fixture!;
        var fixtures = new EntityCache<URN>("fixture", 100, TimeSpan.FromHours(12), TimeSpan.FromMinutes(1), _clock);
        fixtures.WriteAuthoritative(Match, MatchWrites.Fixture(fixture, En), fixtures.Stamp(Match));
        var entry = fixtures.Get(Match)!;
        Assert.Equal(new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Utc), entry.Get(StartTime, null));
        Assert.Equal(
            new KeyValuePair<string, string>("sport_format", "esports"),
            Assert.Single(entry.Get(FixtureExtraInfo, null)!));
        var channels = entry.Get(TvChannels, null)!;
        Assert.Single(channels);
        Assert.Equal("Twitch EN", channels[0].Name);
        Assert.Equal("https://example.invalid/stream", channels[0].StreamUrl);
        Assert.Equal("en", channels[0].Language?.Name);
        Assert.Equal(new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Utc), channels[0].StartTime);

        fixture.tv_channels!.tv_channel[0].stream_url = null;
        fixtures.WriteAuthoritative(Match, MatchWrites.Fixture(fixture, En), fixtures.Stamp(Match));
        Assert.Null(fixtures.Get(Match)!.Get(TvChannels, null)![0].StreamUrl);

        _matches.Fill(Match, MatchWrites.Fill(FixtureOfMatch, fixture, En), _matches.Stamp(Match));
        var match = _matches.Get(Match)!;
        Assert.Equal("Team Alpha vs Team Beta", match.Get(Name, En));
        Assert.Equal(new DateTime(2026, 8, 26, 20, 0, 0, DateTimeKind.Utc), match.Get(ScheduledEnd, null));
        Assert.Equal("esports", match.Get(ExtraInfo, null)!["sport_format"]);
        Assert.False(match.IsAuthoritative(Name, En));
    }

    [Fact]
    public void AScheduleFillsEachMatchItLists()
    {
        var schedule = Decode<scheduleEndpoint>("rest/schedule/schedule.xml");
        var second = schedule.sport_event[1];
        Write fill = MatchWrites.Fill(Schedule, second, En);
        URN id = ApiValues.Urn(second.id)!;
        _matches.Fill(id, fill, _matches.Stamp(id));
        var match = _matches.Get(id)!;
        Assert.Equal("Team Gamma vs Team Delta", match.Get(Name, En));
        Assert.Equal("booked", match.Get(LiveOdds, null));
    }

    [Fact]
    public void AnIdThatIsNotAUrnIsLeftOutAndATimeWithAZoneKeepsIt()
    {
        Assert.Null(ApiValues.Urn("not an urn"));
        Assert.Null(ApiValues.Urn(null));
        var withZone = XmlConvert.ToDateTime("2026-08-26T18:00:00+02:00", XmlDateTimeSerializationMode.RoundtripKind);
        Assert.Equal(
            new DateTime(2026, 8, 26, 16, 0, 0, DateTimeKind.Utc),
            ApiValues.Time(withZone, true));
    }

    [Fact]
    public void AnIdThatIsNotAUrnIsLeftOutOfASummary()
    {
        var summary = Decode<matchSummaryEndpoint>("rest/match_summary/match_summary.xml");
        var sportEvent = summary.sport_event!;
        sportEvent.competitors!.competitor[0].id = "not a urn";
        sportEvent.tournament!.id = "not a urn";
        sportEvent.tournament.sport!.id = "not a urn";
        var write = MatchWrites.Summary(sportEvent, En);
        var competitors = (IReadOnlyList<CompetitorRef>)write.Values()[Competitors.Slot(null)];
        Assert.Equal(
            new CompetitorRef(new URN("od:competitor:47215"), "away"),
            Assert.Single(competitors));
        Assert.False(write.Values().ContainsKey(TournamentId.Slot(null)));
        Assert.False(write.Values().ContainsKey(SportId.Slot(null)));
    }

    [Fact]
    public void EveryTimeASummaryAndAFixtureWriteIsUtc()
    {
        var summary = Decode<matchSummaryEndpoint>("rest/match_summary/match_summary.xml");
        summary.sport_event!.scheduled_end = new DateTime(2026, 8, 26, 20, 0, 0, DateTimeKind.Unspecified);
        summary.sport_event.scheduled_endSpecified = true;
        var match = MatchWrites.Summary(summary.sport_event, En);
        AssertUtc(match, Scheduled, new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Utc));
        AssertUtc(match, ScheduledEnd, new DateTime(2026, 8, 26, 20, 0, 0, DateTimeKind.Utc));

        var fixture = Decode<fixturesEndpoint>("rest/fixtures_fixture/fixtures_fixture.xml").fixture!;
        var fixtureWrite = MatchWrites.Fixture(fixture, En);
        AssertUtc(fixtureWrite, StartTime, new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Utc));
        var channel = Assert.Single((IReadOnlyList<ITvChannel>)fixtureWrite.Values()[TvChannels.Slot(null)]);
        Assert.Equal(DateTimeKind.Utc, channel.StartTime!.Value.Kind);
        Assert.Equal(new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Utc), channel.StartTime.Value);
    }

    [Fact]
    public void ATimeWithAnOffsetIsConvertedToUtcInASummaryAndAFixture()
    {
        var offset = XmlConvert.ToDateTime("2026-08-26T18:00:00+02:00", XmlDateTimeSerializationMode.RoundtripKind);
        var expected = new DateTime(2026, 8, 26, 16, 0, 0, DateTimeKind.Utc);
        var summary = Decode<matchSummaryEndpoint>("rest/match_summary/match_summary.xml");
        summary.sport_event!.scheduled = offset;
        summary.sport_event.scheduledSpecified = true;
        var match = MatchWrites.Summary(summary.sport_event, En);
        AssertUtc(match, Scheduled, expected);

        var fixture = Decode<fixturesEndpoint>("rest/fixtures_fixture/fixtures_fixture.xml").fixture!;
        fixture.start_time = offset;
        fixture.start_timeSpecified = true;
        fixture.tv_channels!.tv_channel[0].start_time = offset;
        fixture.tv_channels.tv_channel[0].start_timeSpecified = true;
        var fixtureWrite = MatchWrites.Fixture(fixture, En);
        AssertUtc(fixtureWrite, StartTime, expected);
        var channel = Assert.Single((IReadOnlyList<ITvChannel>)fixtureWrite.Values()[TvChannels.Slot(null)]);
        Assert.Equal(DateTimeKind.Utc, channel.StartTime!.Value.Kind);
        Assert.Equal(expected, channel.StartTime.Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("not a culture")]
    public void ATvChannelLanguageThatIsNotACultureIsNull(string? language)
    {
        ITvChannel channel = new TvChannelData("Twitch", null, language, null);
        Assert.Null(channel.Language);
    }

    [Fact]
    public void ATvChannelLanguageIsItsCulture()
    {
        ITvChannel channel = new TvChannelData("Twitch", null, "en", null);
        Assert.Equal(CultureInfo.GetCultureInfo("en"), channel.Language);
    }

    [Fact]
    public void ATvChannelWithoutANameIsLeftOut()
    {
        var aFixture = new fixture { tv_channels = new tvChannels() };
        aFixture.tv_channels.tv_channel.Add(new tvChannel { name = null, language = "en" });
        aFixture.tv_channels.tv_channel.Add(new tvChannel { name = "Valid", language = "en" });
        var write = MatchWrites.Fixture(aFixture, En);
        var channels = (IReadOnlyList<ITvChannel>)write.Values()[TvChannels.Slot(null)];
        Assert.Equal("Valid", Assert.Single(channels).Name);
    }

    [Fact]
    public void APeriodScoreWithoutATypeIsLeftOutOfASummary()
    {
        var status = new Oddin.OddsFeedSdk.API.Models.sportEventStatus
        {
            status = "live",
            period_scores = new periodScores(),
        };
        status.period_scores.period_score.Add(new periodScore { type = null, number = 1 });
        status.period_scores.period_score.Add(
            new periodScore { type = "round", number = 2, home_score = 1, away_score = 0 });
        _live.RestWriteIfQuiet(Match, MatchWrites.Live(status), () => false);
        var period = Assert.Single(_live.Get(Match)!.Get(PeriodScores)!);
        Assert.Equal("round", period.Type);
        Assert.Equal(2, period.PeriodNumber);
    }

    [Fact]
    public void APeriodScoreWithoutATypeIsLeftOutOfALiveMessage()
    {
        var message = new Oddin.OddsFeedSdk.AMQP.Messages.sportEventStatus
        {
            status = 1,
            statusSpecified = true,
            period_scores = new Oddin.OddsFeedSdk.AMQP.Messages.periodscoresType(),
        };
        message.period_scores.period_score.Add(
            new Oddin.OddsFeedSdk.AMQP.Messages.periodScoreType { type = null, number = 1 });
        message.period_scores.period_score.Add(
            new Oddin.OddsFeedSdk.AMQP.Messages.periodScoreType
            {
                type = "round",
                number = 2,
                home_score = 1,
                away_score = 0,
            });
        _live.FeedWriteIfNewer(Match, 1, 1, 0, _clock.MonoMillis(), MatchWrites.Live(message));
        var period = Assert.Single(_live.Get(Match)!.Get(PeriodScores)!);
        Assert.Equal("round", period.Type);
        Assert.Equal(2, period.PeriodNumber);
    }

    [Fact]
    public void AnExtraInfoEntryWithoutAKeyOrValueIsLeftOut()
    {
        var summary = Decode<matchSummaryEndpoint>("rest/match_summary/match_summary.xml");
        summary.sport_event!.extra_info = new extraInfo();
        summary.sport_event.extra_info.info.Add(new info { key = "valid", value = "one" });
        summary.sport_event.extra_info.info.Add(new info { key = null, value = "no key" });
        summary.sport_event.extra_info.info.Add(new info { key = "no value", value = null });
        var write = MatchWrites.Summary(summary.sport_event, En);
        var info = (IReadOnlyDictionary<string, string>)write.Values()[ExtraInfo.Slot(null)];
        Assert.Equal(new KeyValuePair<string, string>("valid", "one"), Assert.Single(info));
    }

    [Fact]
    public void ALiveMessageThatSendsValuesOverwritesThoseHeld()
    {
        _live.RestWriteIfQuiet(
            Match,
            LiveWrite.Of()
                .Put(HomeScore, 9.0)
                .Put(AwayScore, 8.0)
                .Put(MatchStatusId, 51)
                .Put(ScoreboardAvailable, true),
            () => false);
        var closing = (Oddin.OddsFeedSdk.AMQP.Messages.odds_change)FeedDecoder.Decode(
            Encoding.UTF8.GetBytes(Fixture("feed/odds_change/odds_change_closed_with_winner.xml")));
        _live.FeedWriteIfNewer(
            Match, 1, 1, 0, _clock.MonoMillis(), MatchWrites.Live(closing.sport_event_status!));
        var values = _live.Get(Match)!;
        Assert.Equal(3.0, values.Get(HomeScore));
        Assert.Equal(2.0, values.Get(AwayScore));
        Assert.Equal(1, values.Get(MatchStatusId));
        Assert.Equal(false, values.Get(ScoreboardAvailable));
        Assert.Equal(EventStatus.Finished, values.Get(Status));
    }

    private static void AssertUtc(Write write, Field<DateTime?> field, DateTime expected)
    {
        var time = (DateTime?)write.Values()[field.Slot(null)];
        Assert.Equal(DateTimeKind.Utc, time!.Value.Kind);
        Assert.Equal(expected, time.Value);
    }

    private static T Decode<T>(string fixture)
        where T : class =>
        RestDecoder.Decode<T>(Encoding.UTF8.GetBytes(Fixture(fixture)));

    private static string Fixture(string path) =>
        File.ReadAllText(Path.Combine(XmlFixtures.Vendored(), "test", "fixtures", path));

    private static Oddin.OddsFeedSdk.AMQP.Messages.sportEventStatus FeedStatus(string xml) =>
        ((Oddin.OddsFeedSdk.AMQP.Messages.odds_change)FeedDecoder.Decode(Encoding.UTF8.GetBytes(xml))).sport_event_status!;
}
