using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Getters;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>
/// A match as the client holds it: its id and locales, and every getter a read of the caches. The
/// live getters read the match's live state, through <see cref="Status"/>; the rest its summary.
/// </summary>
internal sealed class MatchView : IMatch, IAsyncMatch
{
    /// <summary>The <c>extra_info</c> key the sport format is sent under.</summary>
    internal const string SportFormatKey = "sport_format";

    private const string Home = "home";
    private const string Away = "away";

    private static readonly SportFormat[] Formats = [SportFormat.Classic, SportFormat.Race, SportFormat.Unknown];

    private readonly Entities _entities;
    private readonly URN _id;
    private readonly URN? _sportId;
    private readonly IReadOnlyList<CultureInfo> _locales;

    internal MatchView(Entities entities, URN id, URN? sportId, IReadOnlyList<CultureInfo> locales)
    {
        _entities = entities;
        _id = id;
        _sportId = sportId;
        _locales = locales;
    }

    public URN Id => _id;

    [Obsolete("Do not use this field, it will be removed in future.")]
    public URN? RefId => null;

    public URN? SportId => Blocking.Wait(SportIdCoreAsync(CancellationToken.None));

    public Task<URN?> GetSportIdAsync(CancellationToken cancellationToken = default) =>
        SportIdCoreAsync(cancellationToken).AsTask();

    Task<URN?> ISportEvent.GetSportIdAsync() => SportIdCoreAsync(CancellationToken.None).AsTask();

    /// <summary>A match the summary sends without <c>liveodds</c> has them available, as 0.0.x read it.</summary>
    public LiveOddsAvailability? LiveOddsAvailability =>
        Blocking.Wait(LiveOddsAvailabilityCoreAsync(CancellationToken.None));

    public Task<LiveOddsAvailability?> GetLiveOddsAvailabilityAsync(CancellationToken cancellationToken = default) =>
        LiveOddsAvailabilityCoreAsync(cancellationToken).AsTask();

    /// <summary>Loads nothing: its getters do, as in 0.0.x.</summary>
    public IMatchStatus Status => new MatchStatusView(_entities, _id, _locales);

    /// <summary>
    /// Every competitor the summary lists, in its order, as 0.0.x listed them, at once: their profiles
    /// start loading in every locale of the match in the background, and one that does not load is
    /// still listed. A match that cannot be loaded has none under <c>CATCH</c>, as in 0.0.x.
    /// </summary>
    public IEnumerable<ITeamCompetitor> Competitors => Blocking.Wait(CompetitorsCoreAsync(CancellationToken.None));

    public Task<IEnumerable<ITeamCompetitor>> GetCompetitorsAsync(CancellationToken cancellationToken = default) =>
        CompetitorsCoreAsync(cancellationToken).AsTask();

    public ITeamCompetitor? HomeCompetitor => Blocking.Wait(HomeCompetitorCoreAsync(CancellationToken.None));

    public Task<ITeamCompetitor?> GetHomeCompetitorAsync(CancellationToken cancellationToken = default) =>
        HomeCompetitorCoreAsync(cancellationToken).AsTask();

    public ITeamCompetitor? AwayCompetitor => Blocking.Wait(AwayCompetitorCoreAsync(CancellationToken.None));

    public Task<ITeamCompetitor?> GetAwayCompetitorAsync(CancellationToken cancellationToken = default) =>
        AwayCompetitorCoreAsync(cancellationToken).AsTask();

    public ITournament? Tournament => Blocking.Wait(TournamentCoreAsync(CancellationToken.None));

    public Task<ITournament?> GetTournamentAsync(CancellationToken cancellationToken = default) =>
        TournamentCoreAsync(cancellationToken).AsTask();

    /// <summary>Loads nothing: its getters do, as in 0.0.x.</summary>
    public IFixture Fixture => new FixtureView(_entities, _id);

    public SportFormat? SportFormat => Blocking.Wait(SportFormatCoreAsync(CancellationToken.None));

    public Task<SportFormat?> GetSportFormatAsync(CancellationToken cancellationToken = default) =>
        SportFormatCoreAsync(cancellationToken).AsTask();

    public IDictionary<string, string>? ExtraInfo => Blocking.Wait(ExtraInfoCoreAsync(CancellationToken.None));

    public Task<IDictionary<string, string>?> GetExtraInfoAsync(CancellationToken cancellationToken = default) =>
        ExtraInfoCoreAsync(cancellationToken).AsTask();

    Task<string?> ISportEvent.GetNameAsync(CultureInfo culture) => NameTask(culture, CancellationToken.None);

    public Task<string?> GetNameAsync(CultureInfo culture, CancellationToken cancellationToken = default) =>
        NameTask(culture, cancellationToken);

    Task<ISport?> ISportEvent.GetSportAsync() => SportCoreAsync(CancellationToken.None).AsTask();

    public Task<ISport?> GetSportAsync(CancellationToken cancellationToken = default) =>
        SportCoreAsync(cancellationToken).AsTask();

    Task<DateTime?> ISportEvent.GetScheduledTimeAsync() =>
        ScheduledTimeCoreAsync(CancellationToken.None).AsTask();

    public Task<DateTime?> GetScheduledTimeAsync(CancellationToken cancellationToken = default) =>
        ScheduledTimeCoreAsync(cancellationToken).AsTask();

    Task<DateTime?> ISportEvent.GetScheduledEndTimeAsync() =>
        ScheduledEndTimeCoreAsync(CancellationToken.None).AsTask();

    public Task<DateTime?> GetScheduledEndTimeAsync(CancellationToken cancellationToken = default) =>
        ScheduledEndTimeCoreAsync(cancellationToken).AsTask();

    public override string ToString() => "match " + _id;

    /// <summary>
    /// The format the extra info names: classic when it names none, as 0.0.x read it, and unknown for
    /// a value the enum does not have, such as <c>esports</c>.
    /// </summary>
    internal static SportFormat SportFormatOf(IReadOnlyDictionary<string, string>? extraInfo)
    {
        string? value = extraInfo?.GetValueOrDefault(SportFormatKey);
        if (value is null)
        {
            return SportFormat.Classic;
        }

        foreach (SportFormat format in Formats)
        {
            if (format.Value == value)
            {
                return format;
            }
        }

        return SportFormat.Unknown;
    }

    /// <summary>
    /// The competitor the summary qualifies as <c>qualifier</c>, of a match of two, one home and one
    /// away - whatever their order, and whatever the sport format but a race, which has neither. 0.0.x
    /// took the first and the second of a classic match, and failed for any other format, which left
    /// every esports match without them.
    /// </summary>
    private TeamCompetitorView? Side(Entry match, string qualifier)
    {
        if (SportFormatOf(match.Get(MatchFields.ExtraInfo, null)).IsRace())
        {
            return null;
        }

        IReadOnlyList<MatchFields.CompetitorRef> refs = Refs(match);
        MatchFields.CompetitorRef? home = null;
        MatchFields.CompetitorRef? away = null;
        foreach (MatchFields.CompetitorRef reference in refs)
        {
            if (reference.Qualifier == Home)
            {
                home = reference;
            }
            else if (reference.Qualifier == Away)
            {
                away = reference;
            }
        }

        if (refs.Count != 2 || home is null || away is null)
        {
            return null;
        }

        MatchFields.CompetitorRef side = qualifier == Home ? home : away;
        return new TeamCompetitorView(_entities, side.Id, side.Qualifier, _locales);
    }

    private static IReadOnlyList<MatchFields.CompetitorRef> Refs(Entry match) =>
        match.Get(MatchFields.Competitors, null) ?? [];

    private Task<string?> NameTask(CultureInfo culture, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return NameCoreAsync(culture, cancellationToken).AsTask();
    }

    private async ValueTask<string?> NameCoreAsync(CultureInfo locale, CancellationToken cancellation)
    {
        Entry? entry = await ReadSummaryAsync(locale, cancellation).ConfigureAwait(false);
        return entry?.Get(MatchFields.Name, locale);
    }

    private async ValueTask<URN?> SportIdCoreAsync(CancellationToken cancellation)
    {
        if (_sportId is not null)
        {
            return _sportId;
        }

        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        return shared?.Get(MatchFields.SportId, null);
    }

    private async ValueTask<DateTime?> ScheduledTimeCoreAsync(CancellationToken cancellation)
    {
        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        return shared?.Get(MatchFields.Scheduled, null);
    }

    private async ValueTask<DateTime?> ScheduledEndTimeCoreAsync(CancellationToken cancellation)
    {
        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        return shared?.Get(MatchFields.ScheduledEnd, null);
    }

    private async ValueTask<LiveOddsAvailability?> LiveOddsAvailabilityCoreAsync(CancellationToken cancellation)
    {
        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        return shared is null ? null : EnumLookup.LiveOddsAvailabilityOfApi(shared.Get(MatchFields.LiveOdds, null));
    }

    private async ValueTask<IEnumerable<ITeamCompetitor>> CompetitorsCoreAsync(CancellationToken cancellation)
    {
        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        if (shared is null)
        {
            return new List<ITeamCompetitor>();
        }

        IReadOnlyList<MatchFields.CompetitorRef> refs = Refs(shared);
        IReadOnlyList<URN> ids = refs.Select(reference => reference.Id).ToList();
        _entities.WarmEach(
            ids,
            _locales,
            (competitor, locale) => _entities.Profiles.CompetitorWarm(competitor, locale),
            (competitor, locale, deadline, token) =>
                _entities.Profiles.CompetitorAsync(competitor, locale, deadline, token).AsTask());
        var competitors = new List<ITeamCompetitor>(refs.Count);
        foreach (MatchFields.CompetitorRef reference in refs)
        {
            competitors.Add(new TeamCompetitorView(_entities, reference.Id, reference.Qualifier, _locales));
        }

        return competitors;
    }

    private async ValueTask<ITournament?> TournamentCoreAsync(CancellationToken cancellation)
    {
        Entry? match = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        if (match is null)
        {
            return null;
        }

        URN? tournament = match.Get(MatchFields.TournamentId, null);
        if (tournament is null)
        {
            return null;
        }

        return _entities.Tournament(tournament, _sportId ?? match.Get(MatchFields.SportId, null), _locales);
    }

    private async ValueTask<ITeamCompetitor?> HomeCompetitorCoreAsync(CancellationToken cancellation)
    {
        Entry? match = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        return match is null ? null : Side(match, Home);
    }

    private async ValueTask<ITeamCompetitor?> AwayCompetitorCoreAsync(CancellationToken cancellation)
    {
        Entry? match = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        return match is null ? null : Side(match, Away);
    }

    /// <summary>Loads nothing when the match has no sport: the sport's getters do.</summary>
    private async ValueTask<ISport?> SportCoreAsync(CancellationToken cancellation)
    {
        URN? sport = await SportIdCoreAsync(cancellation).ConfigureAwait(false);
        return sport is null ? null : new SportView(_entities, sport, _locales);
    }

    private async ValueTask<SportFormat?> SportFormatCoreAsync(CancellationToken cancellation)
    {
        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        return shared is null ? null : SportFormatOf(shared.Get(MatchFields.ExtraInfo, null));
    }

    private async ValueTask<IDictionary<string, string>?> ExtraInfoCoreAsync(CancellationToken cancellation)
    {
        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        if (shared is null)
        {
            return new Dictionary<string, string>();
        }

        IReadOnlyDictionary<string, string>? info = shared.Get(MatchFields.ExtraInfo, null);
        return info is null ? null : new Dictionary<string, string>(info);
    }

    /// <summary>The summary in <paramref name="locale"/>.</summary>
    private async ValueTask<Entry> SummaryAsync(CultureInfo locale, CancellationToken cancellation)
    {
        Entry entry = await _entities.Matches.MatchAsync(_id, locale, cancellation: cancellation).ConfigureAwait(false);
        return Entities.Found(entry, MatchFields.Summary, locale, this);
    }

    /// <summary>The summary in every locale of the match, for its shared fields.</summary>
    private async ValueTask<Entry> SharedAsync(CancellationToken cancellation)
    {
        IReadOnlyList<Entry> entries = await _entities.EachAsync(_locales, SummaryAsync, cancellation)
            .ConfigureAwait(false);
        return Entities.Newest(entries[0], _entities.Matches.CachedMatch(_id));
    }

    private ValueTask<Entry?> ReadSummaryAsync(CultureInfo locale, CancellationToken cancellation) =>
        _entities.Strategy.ReadAsync(
            async () => await SummaryAsync(locale, cancellation).ConfigureAwait(false),
            "match",
            _id);

    private ValueTask<Entry?> SharedOrNullAsync(CancellationToken cancellation) =>
        _entities.Strategy.ReadAsync(
            async () => await SharedAsync(cancellation).ConfigureAwait(false),
            "match",
            _id);
}
