using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Getters;
using static Oddin.OddsFeedSdk.Internal.Entity.ProfileFields;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>
/// A competitor as the client holds it: its id and locales, and every getter a read of its profile.
/// A getter of every locale - the names, the countries - loads them side by side, and has a value
/// for each locale whose profile has one.
/// </summary>
internal class CompetitorView : ICompetitor, IAsyncCompetitor
{
    private readonly Entities _entities;
    private readonly URN _id;
    private readonly IReadOnlyList<CultureInfo> _locales;

    internal CompetitorView(Entities entities, URN id, IReadOnlyList<CultureInfo> locales)
    {
        _entities = entities;
        _id = id;
        _locales = locales;
    }

    public URN Id => _id;

    [Obsolete("Do not use this field, it will be removed in future.")]
    public URN? RefId => null;

    public IReadOnlyDictionary<CultureInfo, string> Names => Blocking.Wait(NamesCoreAsync(CancellationToken.None));

    public Task<IReadOnlyDictionary<CultureInfo, string>> GetNamesAsync(CancellationToken cancellationToken = default) =>
        NamesCoreAsync(cancellationToken).AsTask();

    public IReadOnlyDictionary<CultureInfo, string> Countries =>
        Blocking.Wait(CountriesCoreAsync(CancellationToken.None));

    public Task<IReadOnlyDictionary<CultureInfo, string>> GetCountriesAsync(
        CancellationToken cancellationToken = default) =>
        CountriesCoreAsync(cancellationToken).AsTask();

    public IReadOnlyDictionary<CultureInfo, string> Abbreviations =>
        Blocking.Wait(AbbreviationsCoreAsync(CancellationToken.None));

    public Task<IReadOnlyDictionary<CultureInfo, string>> GetAbbreviationsAsync(
        CancellationToken cancellationToken = default) =>
        AbbreviationsCoreAsync(cancellationToken).AsTask();

    public bool? IsVirtual => Blocking.Wait(VirtualCoreAsync(CancellationToken.None));

    public Task<bool?> GetIsVirtualAsync(CancellationToken cancellationToken = default) =>
        VirtualCoreAsync(cancellationToken).AsTask();

    public string? CountryCode => Blocking.Wait(CountryCodeCoreAsync(CancellationToken.None));

    public Task<string?> GetCountryCodeAsync(CancellationToken cancellationToken = default) =>
        CountryCodeCoreAsync(cancellationToken).AsTask();

    public string? Underage => Blocking.Wait(UnderageCoreAsync(CancellationToken.None));

    public Task<string?> GetUnderageAsync(CancellationToken cancellationToken = default) =>
        UnderageCoreAsync(cancellationToken).AsTask();

    public string? IconPath => Blocking.Wait(IconPathCoreAsync(CancellationToken.None));

    public Task<string?> GetIconPathAsync(CancellationToken cancellationToken = default) =>
        IconPathCoreAsync(cancellationToken).AsTask();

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

    public string? GetCountry(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return Blocking.Wait(CountryCoreAsync(culture, CancellationToken.None));
    }

    public Task<string?> GetCountryAsync(CultureInfo culture, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return CountryCoreAsync(culture, cancellationToken).AsTask();
    }

    public string? GetAbbreviation(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return Blocking.Wait(AbbreviationCoreAsync(culture, CancellationToken.None));
    }

    public Task<string?> GetAbbreviationAsync(CultureInfo culture, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return AbbreviationCoreAsync(culture, cancellationToken).AsTask();
    }

    /// <summary>
    /// Every player the profile lists, in its order, as 0.0.x listed them, at once: their profiles
    /// start loading in every locale of the competitor in the background, and one that does not load
    /// is still listed. A profile listing none has none: unlike 0.0.x, an empty list is not loaded again
    /// on every call.
    /// </summary>
    public IEnumerable<IPlayer> GetPlayers() => Blocking.Wait(PlayersCoreAsync(CancellationToken.None));

    public Task<IEnumerable<IPlayer>> GetPlayersAsync(CancellationToken cancellationToken = default) =>
        PlayersCoreAsync(cancellationToken).AsTask();

    public IEnumerable<ISport>? GetSports() => Blocking.Wait(SportsCoreAsync(CancellationToken.None));

    public Task<IEnumerable<ISport>?> GetSportsAsync(CancellationToken cancellationToken = default) =>
        SportsCoreAsync(cancellationToken).AsTask();

    [Obsolete(
        "GetSportAsync() is deprecated, please use GetSports() instead. Method GetSportAsync() will be removed in the future.")]
    public Task<ISport?> GetSportAsync() => SportCoreAsync(CancellationToken.None).AsTask();

    public override string ToString() => "competitor " + _id;

    private async ValueTask<IReadOnlyDictionary<CultureInfo, string>> NamesCoreAsync(CancellationToken cancellation)
    {
        IReadOnlyDictionary<CultureInfo, string>? names = await _entities.Strategy
            .ReadAsync(
                async () => await _entities.PerLocaleAsync(_locales, ProfileAsync, CompetitorName, cancellation)
                    .ConfigureAwait(false),
                "competitor",
                _id)
            .ConfigureAwait(false);
        return names ?? new Dictionary<CultureInfo, string>();
    }

    private async ValueTask<IReadOnlyDictionary<CultureInfo, string>> CountriesCoreAsync(
        CancellationToken cancellation)
    {
        IReadOnlyDictionary<CultureInfo, string>? countries = await _entities.Strategy
            .ReadAsync(
                async () => await _entities.PerLocaleAsync(_locales, ProfileAsync, Country, cancellation)
                    .ConfigureAwait(false),
                "competitor",
                _id)
            .ConfigureAwait(false);
        return countries ?? new Dictionary<CultureInfo, string>();
    }

    private async ValueTask<IReadOnlyDictionary<CultureInfo, string>> AbbreviationsCoreAsync(
        CancellationToken cancellation)
    {
        IReadOnlyDictionary<CultureInfo, string>? abbreviations = await _entities.Strategy
            .ReadAsync(
                async () => await _entities.PerLocaleAsync(_locales, ProfileAsync, CompetitorAbbreviation, cancellation)
                    .ConfigureAwait(false),
                "competitor",
                _id)
            .ConfigureAwait(false);
        return abbreviations ?? new Dictionary<CultureInfo, string>();
    }

    private async ValueTask<bool?> VirtualCoreAsync(CancellationToken cancellation)
    {
        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        return shared?.Get(Virtual, null);
    }

    private async ValueTask<string?> CountryCodeCoreAsync(CancellationToken cancellation)
    {
        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        return shared?.Get(ProfileFields.CountryCode, null);
    }

    private async ValueTask<string?> UnderageCoreAsync(CancellationToken cancellation)
    {
        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        int? underage = shared?.Get(ProfileFields.Underage, null);
        return underage?.ToString(CultureInfo.InvariantCulture);
    }

    private async ValueTask<string?> IconPathCoreAsync(CancellationToken cancellation)
    {
        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        return shared?.Get(ProfileFields.IconPath, null);
    }

    private async ValueTask<string?> NameCoreAsync(CultureInfo locale, CancellationToken cancellation)
    {
        Entry? entry = await ReadProfileAsync(locale, cancellation).ConfigureAwait(false);
        return entry?.Get(CompetitorName, locale);
    }

    private async ValueTask<string?> CountryCoreAsync(CultureInfo locale, CancellationToken cancellation)
    {
        Entry? entry = await ReadProfileAsync(locale, cancellation).ConfigureAwait(false);
        return entry?.Get(Country, locale);
    }

    private async ValueTask<string?> AbbreviationCoreAsync(CultureInfo locale, CancellationToken cancellation)
    {
        Entry? entry = await ReadProfileAsync(locale, cancellation).ConfigureAwait(false);
        return entry?.Get(CompetitorAbbreviation, locale);
    }

    private async ValueTask<IEnumerable<IPlayer>> PlayersCoreAsync(CancellationToken cancellation)
    {
        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        if (shared is null)
        {
            return new List<IPlayer>();
        }

        IReadOnlyList<URN> ids = shared.Get(Players, null) ?? [];
        _entities.WarmEach(
            ids,
            _locales,
            (player, locale) => _entities.Profiles.PlayerWarm(player, locale),
            (player, locale, deadline, token) =>
                _entities.Profiles.PlayerAsync(player, locale, deadline, token).AsTask());
        var list = new List<IPlayer>(ids.Count);
        foreach (URN player in ids)
        {
            list.Add(new PlayerView(_entities, player, _locales));
        }

        return list;
    }

    private async ValueTask<IEnumerable<ISport>?> SportsCoreAsync(CancellationToken cancellation)
    {
        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        if (shared is null)
        {
            return null;
        }

        IReadOnlyList<URN>? ids = shared.Get(CompetitorSports, null);
        if (ids is null || ids.Count == 0)
        {
            return null;
        }

        var sports = new List<ISport>(ids.Count);
        foreach (URN id in ids)
        {
            sports.Add(new SportView(_entities, id, _locales));
        }

        return sports;
    }

    private async ValueTask<ISport?> SportCoreAsync(CancellationToken cancellation)
    {
        IEnumerable<ISport>? sports = await SportsCoreAsync(cancellation).ConfigureAwait(false);
        return sports?.FirstOrDefault();
    }

    private ValueTask<Entry?> ReadProfileAsync(CultureInfo locale, CancellationToken cancellation) =>
        _entities.Strategy.ReadAsync(
            async () => await ProfileAsync(locale, cancellation).ConfigureAwait(false),
            "competitor",
            _id);

    private async ValueTask<Entry> ProfileAsync(CultureInfo locale, CancellationToken cancellation)
    {
        Entry entry = await _entities.Profiles.CompetitorAsync(_id, locale, cancellation: cancellation)
            .ConfigureAwait(false);
        return Entities.Found(entry, CompetitorProfile, locale, this);
    }

    /// <summary>The profile in every locale of the competitor, for its shared fields.</summary>
    private async ValueTask<Entry> SharedAsync(CancellationToken cancellation)
    {
        IReadOnlyList<Entry> entries = await _entities.EachAsync(_locales, ProfileAsync, cancellation)
            .ConfigureAwait(false);
        return Entities.Newest(entries[0], _entities.Profiles.CachedCompetitor(_id));
    }

    private ValueTask<Entry?> SharedOrNullAsync(CancellationToken cancellation) =>
        _entities.Strategy.ReadAsync(
            async () => await SharedAsync(cancellation).ConfigureAwait(false),
            "competitor",
            _id);
}
