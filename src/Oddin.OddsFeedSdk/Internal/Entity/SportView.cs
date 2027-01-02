using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Getters;
using static Oddin.OddsFeedSdk.Internal.Entity.ProfileFields;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>
/// A sport as the client holds it: its names and icon from the sport list of each locale, and its
/// tournaments from its own tournament list. The tournaments load nothing until read: a sport can
/// have hundreds.
/// </summary>
internal sealed class SportView : ISport, IAsyncSport
{
    private readonly Entities _entities;
    private readonly URN _id;
    private readonly IReadOnlyList<CultureInfo> _locales;

    /// <summary>
    /// Whether only the sport list's word counts: a sport asked for by id is one the list names, where
    /// a tournament's or a competitor's sport may be one only they named.
    /// </summary>
    private readonly bool _listedOnly;

    internal SportView(Entities entities, URN id, IReadOnlyList<CultureInfo> locales, bool listedOnly = false)
    {
        _entities = entities;
        _id = id;
        _locales = locales;
        _listedOnly = listedOnly;
    }

    public URN Id => _id;

    [Obsolete("Do not use this field, it will be removed in future.")]
    public URN? RefId => null;

    public IReadOnlyDictionary<CultureInfo, string> Names => Blocking.Wait(NamesCoreAsync(CancellationToken.None));

    public Task<IReadOnlyDictionary<CultureInfo, string>> GetNamesAsync(CancellationToken cancellationToken = default) =>
        NamesCoreAsync(cancellationToken).AsTask();

    public string? GetName(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return Blocking.Wait(NameCoreAsync(culture, CancellationToken.None));
    }

    public Task<string?> GetNameAsync(CultureInfo culture, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return NameCoreAsync(culture, cancellationToken).AsTask();
    }

    public IEnumerable<ITournament>? Tournaments => Blocking.Wait(TournamentsCoreAsync(CancellationToken.None));

    public Task<IEnumerable<ITournament>?> GetTournamentsAsync(CancellationToken cancellationToken = default) =>
        TournamentsCoreAsync(cancellationToken).AsTask();

    public string? IconPath => Blocking.Wait(IconPathCoreAsync(CancellationToken.None));

    public Task<string?> GetIconPathAsync(CancellationToken cancellationToken = default) =>
        IconPathCoreAsync(cancellationToken).AsTask();

    internal ValueTask<string?> AbbreviationAsync(CultureInfo culture, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return AbbreviationCoreAsync(culture, cancellation);
    }

    /// <summary>The ids of the tournaments of that list, in its order; no tournament is built or loaded.</summary>
    internal async ValueTask<IReadOnlyList<URN>?> TournamentIdsAsync(CancellationToken cancellation = default)
    {
        IReadOnlyList<URN>? ids = await _entities.Strategy
            .ReadAsync(
                async () => await TournamentIdsRawAsync(cancellation).ConfigureAwait(false),
                "sport",
                _id)
            .ConfigureAwait(false);
        return ids is null ? null : new List<URN>(ids);
    }

    public override string ToString() => "sport " + _id;

    private async ValueTask<IReadOnlyDictionary<CultureInfo, string>> NamesCoreAsync(CancellationToken cancellation)
    {
        IReadOnlyDictionary<CultureInfo, string>? names = await _entities.Strategy
            .ReadAsync(
                async () => await _entities.PerLocaleAsync(_locales, ListedAsync, SportName, cancellation)
                    .ConfigureAwait(false),
                "sport",
                _id)
            .ConfigureAwait(false);
        return names ?? new Dictionary<CultureInfo, string>();
    }

    private async ValueTask<string?> NameCoreAsync(CultureInfo locale, CancellationToken cancellation)
    {
        Entry? entry = await ReadListedAsync(locale, cancellation).ConfigureAwait(false);
        return entry?.Get(SportName, locale);
    }

    private async ValueTask<string?> AbbreviationCoreAsync(CultureInfo locale, CancellationToken cancellation)
    {
        Entry? entry = await ReadListedAsync(locale, cancellation).ConfigureAwait(false);
        return entry?.Get(SportAbbreviation, locale);
    }

    private async ValueTask<string?> IconPathCoreAsync(CancellationToken cancellation)
    {
        CultureInfo locale = _locales[0];
        Entry? entry = await ReadListedAsync(locale, cancellation).ConfigureAwait(false);
        return entry?.Get(SportIconPath, null);
    }

    /// <summary>
    /// The tournaments of its list in the first locale of the sport: the list says nothing in another
    /// locale that a tournament does not load itself.
    /// </summary>
    private async ValueTask<IEnumerable<ITournament>?> TournamentsCoreAsync(CancellationToken cancellation)
    {
        IReadOnlyList<URN>? ids = await _entities.Strategy
            .ReadAsync(
                async () => await TournamentIdsRawAsync(cancellation).ConfigureAwait(false),
                "sport",
                _id)
            .ConfigureAwait(false);
        if (ids is null)
        {
            return null;
        }

        var tournaments = new List<ITournament>(ids.Count);
        foreach (URN tournament in ids)
        {
            tournaments.Add(new TournamentView(_entities, tournament, _id, _locales));
        }

        return tournaments;
    }

    private async ValueTask<IReadOnlyList<URN>> TournamentIdsRawAsync(CancellationToken cancellation)
    {
        CultureInfo locale = _locales[0];
        Entry entry = await _entities.Profiles.SportTournamentsAsync(_id, locale, cancellation: cancellation)
            .ConfigureAwait(false);
        Entities.Found(entry, SportTournamentList, locale, this);
        return entry.Get(SportTournaments, null) ?? [];
    }

    private ValueTask<Entry?> ReadListedAsync(CultureInfo locale, CancellationToken cancellation) =>
        _entities.Strategy.ReadAsync(
            async () => await ListedAsync(locale, cancellation).ConfigureAwait(false),
            "sport",
            _id);

    /// <summary>
    /// The sport as the list in <paramref name="locale"/> describes it; one the list does not name is
    /// not found, unless a tournament or a profile has named it there and only the list's word counts.
    /// </summary>
    private async ValueTask<Entry> ListedAsync(CultureInfo locale, CancellationToken cancellation)
    {
        Entry sport = await _entities.Profiles.SportAsync(_id, locale, cancellation: cancellation).ConfigureAwait(false);
        if (!sport.IsLoaded(SportList, locale) && (_listedOnly || sport.Get(SportName, locale) is null))
        {
            throw new ItemNotFoundException(ToString(), Quoted.Short(ToString()) + " not found in " + locale);
        }

        return sport;
    }
}
