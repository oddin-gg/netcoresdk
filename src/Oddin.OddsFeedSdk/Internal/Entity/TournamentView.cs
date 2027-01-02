using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Getters;
using static Oddin.OddsFeedSdk.Internal.Entity.ProfileFields;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>
/// A tournament as the client holds it: every getter a read of its info. Its sport is the one it was
/// built with, as in 0.0.x, or its info's when it was built without one.
/// </summary>
internal sealed class TournamentView : ITournament, IAsyncTournament
{
    private readonly Entities _entities;
    private readonly URN _id;
    private readonly URN? _sportId;
    private readonly IReadOnlyList<CultureInfo> _locales;

    internal TournamentView(Entities entities, URN id, URN? sportId, IReadOnlyList<CultureInfo> locales)
    {
        _entities = entities;
        _id = id;
        _sportId = sportId;
        _locales = locales;
    }

    public URN Id => _id;

    [Obsolete("Do not use this field, it will be removed in future.")]
    public URN? RefId => null;

    public string? IconPath => Blocking.Wait(IconPathCoreAsync(CancellationToken.None));

    public Task<string?> GetIconPathAsync(CancellationToken cancellationToken = default) =>
        IconPathCoreAsync(cancellationToken).AsTask();

    public IEnumerable<ICompetitor>? GetCompetitors() => Blocking.Wait(CompetitorsCoreAsync(CancellationToken.None));

    public Task<IEnumerable<ICompetitor>?> GetCompetitorsAsync(CancellationToken cancellationToken = default) =>
        CompetitorsCoreAsync(cancellationToken).AsTask();

    public DateTime? GetEndDate() => Blocking.Wait(EndDateCoreAsync(CancellationToken.None));

    public Task<DateTime?> GetEndDateAsync(CancellationToken cancellationToken = default) =>
        EndDateCoreAsync(cancellationToken).AsTask();

    public DateTime? GetStartDate() => Blocking.Wait(StartDateCoreAsync(CancellationToken.None));

    public Task<DateTime?> GetStartDateAsync(CancellationToken cancellationToken = default) =>
        StartDateCoreAsync(cancellationToken).AsTask();

    public int? RiskTier() => Blocking.Wait(RiskTierCoreAsync(CancellationToken.None));

    public Task<int?> GetRiskTierAsync(CancellationToken cancellationToken = default) =>
        RiskTierCoreAsync(cancellationToken).AsTask();

    Task<string?> ISportEvent.GetNameAsync(CultureInfo culture) => NameTask(culture, CancellationToken.None);

    public Task<string?> GetNameAsync(CultureInfo culture, CancellationToken cancellationToken = default) =>
        NameTask(culture, cancellationToken);

    Task<URN?> ISportEvent.GetSportIdAsync() => SportIdCoreAsync(CancellationToken.None).AsTask();

    public Task<URN?> GetSportIdAsync(CancellationToken cancellationToken = default) =>
        SportIdCoreAsync(cancellationToken).AsTask();

    Task<ISport?> ISportEvent.GetSportAsync() => SportCoreAsync(CancellationToken.None).AsTask();

    public Task<ISport?> GetSportAsync(CancellationToken cancellationToken = default) =>
        SportCoreAsync(cancellationToken).AsTask();

    Task<DateTime?> ISportEvent.GetScheduledTimeAsync() => ScheduledTimeCoreAsync(CancellationToken.None).AsTask();

    public Task<DateTime?> GetScheduledTimeAsync(CancellationToken cancellationToken = default) =>
        ScheduledTimeCoreAsync(cancellationToken).AsTask();

    Task<DateTime?> ISportEvent.GetScheduledEndTimeAsync() =>
        ScheduledEndTimeCoreAsync(CancellationToken.None).AsTask();

    public Task<DateTime?> GetScheduledEndTimeAsync(CancellationToken cancellationToken = default) =>
        ScheduledEndTimeCoreAsync(cancellationToken).AsTask();

    /// <summary>The ids of its info's competitors, in its order; no competitor is loaded or queued for loading.</summary>
    internal async ValueTask<IReadOnlyList<URN>?> CompetitorIdsAsync(CancellationToken cancellation = default)
    {
        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        if (shared is null)
        {
            return null;
        }

        IReadOnlyList<URN> ids = shared.Get(TournamentCompetitors, null) ?? [];
        return new List<URN>(ids);
    }

    internal ValueTask<string?> AbbreviationAsync(CultureInfo culture, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return AbbreviationCoreAsync(culture, cancellation);
    }

    public override string ToString() => "tournament " + _id;

    private Task<string?> NameTask(CultureInfo culture, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return NameCoreAsync(culture, cancellationToken).AsTask();
    }

    private async ValueTask<string?> NameCoreAsync(CultureInfo locale, CancellationToken cancellation)
    {
        Entry? entry = await ReadInfoAsync(locale, cancellation).ConfigureAwait(false);
        return entry?.Get(TournamentName, locale);
    }

    private async ValueTask<string?> AbbreviationCoreAsync(CultureInfo locale, CancellationToken cancellation)
    {
        Entry? entry = await ReadInfoAsync(locale, cancellation).ConfigureAwait(false);
        return entry?.Get(TournamentAbbreviation, locale);
    }

    private async ValueTask<URN?> SportIdCoreAsync(CancellationToken cancellation)
    {
        if (_sportId is not null)
        {
            return _sportId;
        }

        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        return shared?.Get(TournamentSportId, null);
    }

    /// <summary>Loads nothing when the tournament was built with its sport: the sport's getters do.</summary>
    private async ValueTask<ISport?> SportCoreAsync(CancellationToken cancellation)
    {
        URN? sport = await SportIdCoreAsync(cancellation).ConfigureAwait(false);
        return sport is null ? null : new SportView(_entities, sport, _locales);
    }

    private async ValueTask<DateTime?> ScheduledTimeCoreAsync(CancellationToken cancellation)
    {
        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        return shared?.Get(TournamentScheduled, null);
    }

    private async ValueTask<DateTime?> ScheduledEndTimeCoreAsync(CancellationToken cancellation)
    {
        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        return shared?.Get(TournamentScheduledEnd, null);
    }

    private async ValueTask<DateTime?> StartDateCoreAsync(CancellationToken cancellation)
    {
        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        return shared?.Get(StartDate, null);
    }

    private async ValueTask<DateTime?> EndDateCoreAsync(CancellationToken cancellation)
    {
        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        return shared?.Get(EndDate, null);
    }

    private async ValueTask<int?> RiskTierCoreAsync(CancellationToken cancellation)
    {
        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        return shared?.Get(ProfileFields.RiskTier, null);
    }

    private async ValueTask<string?> IconPathCoreAsync(CancellationToken cancellation)
    {
        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        return shared?.Get(TournamentIconPath, null);
    }

    /// <summary>
    /// Every competitor its info lists, in its order, as 0.0.x listed them, at once: their profiles
    /// start loading in every locale of the tournament in the background, and one that does not load
    /// is still listed. An info listing none has none.
    /// </summary>
    private async ValueTask<IEnumerable<ICompetitor>?> CompetitorsCoreAsync(CancellationToken cancellation)
    {
        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        if (shared is null)
        {
            return null;
        }

        IReadOnlyList<URN> ids = shared.Get(TournamentCompetitors, null) ?? [];
        _entities.WarmEach(
            ids,
            _locales,
            (competitor, locale) => _entities.Profiles.CompetitorWarm(competitor, locale),
            (competitor, locale, deadline, token) =>
                _entities.Profiles.CompetitorAsync(competitor, locale, deadline, token).AsTask());
        var list = new List<ICompetitor>(ids.Count);
        foreach (URN competitor in ids)
        {
            list.Add(new CompetitorView(_entities, competitor, _locales));
        }

        return list;
    }

    private ValueTask<Entry?> ReadInfoAsync(CultureInfo locale, CancellationToken cancellation) =>
        _entities.Strategy.ReadAsync(
            async () => await InfoAsync(locale, cancellation).ConfigureAwait(false),
            "tournament",
            _id);

    private async ValueTask<Entry> InfoAsync(CultureInfo locale, CancellationToken cancellation)
    {
        Entry entry = await _entities.Profiles.TournamentAsync(_id, locale, cancellation: cancellation)
            .ConfigureAwait(false);
        return Entities.Found(entry, TournamentInfo, locale, this);
    }

    /// <summary>The info in every locale of the tournament, for its shared fields.</summary>
    private async ValueTask<Entry> SharedAsync(CancellationToken cancellation)
    {
        IReadOnlyList<Entry> entries = await _entities.EachAsync(_locales, InfoAsync, cancellation)
            .ConfigureAwait(false);
        return Entities.Newest(entries[0], _entities.Profiles.CachedTournament(_id));
    }

    private ValueTask<Entry?> SharedOrNullAsync(CancellationToken cancellation) =>
        _entities.Strategy.ReadAsync(
            async () => await SharedAsync(cancellation).ConfigureAwait(false),
            "tournament",
            _id);
}
