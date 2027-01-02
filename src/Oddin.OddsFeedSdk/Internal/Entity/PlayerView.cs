using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Getters;
using static Oddin.OddsFeedSdk.Internal.Entity.ProfileFields;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>
/// A player as the client holds it: every getter a read of its profile. The sport id is per locale
/// in the API but the same in each, so every locale whose profile is loaded has it.
/// </summary>
internal sealed class PlayerView : IPlayer, IAsyncPlayer
{
    private readonly Entities _entities;
    private readonly URN _id;
    private readonly IReadOnlyList<CultureInfo> _locales;

    internal PlayerView(Entities entities, URN id, IReadOnlyList<CultureInfo> locales)
    {
        _entities = entities;
        _id = id;
        _locales = locales;
    }

    public URN Id => _id;

    public IReadOnlyDictionary<CultureInfo, string> Names => Blocking.Wait(NamesCoreAsync(CancellationToken.None));

    public Task<IReadOnlyDictionary<CultureInfo, string>> GetNamesAsync(CancellationToken cancellationToken = default) =>
        NamesCoreAsync(cancellationToken).AsTask();

    public IReadOnlyDictionary<CultureInfo, string?> FullNames =>
        Blocking.Wait(FullNamesCoreAsync(CancellationToken.None));

    public Task<IReadOnlyDictionary<CultureInfo, string?>> GetFullNamesAsync(
        CancellationToken cancellationToken = default) =>
        FullNamesCoreAsync(cancellationToken).AsTask();

    public IReadOnlyDictionary<CultureInfo, string> SportIDs => Blocking.Wait(SportIdsCoreAsync(CancellationToken.None));

    public Task<IReadOnlyDictionary<CultureInfo, string>> GetSportIDsAsync(
        CancellationToken cancellationToken = default) =>
        SportIdsCoreAsync(cancellationToken).AsTask();

    public UnderageStatus Underage => Blocking.Wait(UnderageCoreAsync(CancellationToken.None));

    public Task<UnderageStatus> GetUnderageAsync(CancellationToken cancellationToken = default) =>
        UnderageCoreAsync(cancellationToken).AsTask();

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

    public string? GetFullName(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return Blocking.Wait(FullNameCoreAsync(culture, CancellationToken.None));
    }

    public Task<string?> GetFullNameAsync(CultureInfo culture, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return FullNameCoreAsync(culture, cancellationToken).AsTask();
    }

    public string? GetSportID(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return Blocking.Wait(SportIdCoreAsync(culture, CancellationToken.None));
    }

    public Task<string?> GetSportIDAsync(CultureInfo culture, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return SportIdCoreAsync(culture, cancellationToken).AsTask();
    }

    public override string ToString() => "player " + _id;

    private async ValueTask<IReadOnlyDictionary<CultureInfo, string>> NamesCoreAsync(CancellationToken cancellation)
    {
        IReadOnlyDictionary<CultureInfo, string>? names = await _entities.Strategy
            .ReadAsync(
                async () => await _entities.PerLocaleAsync(_locales, ProfileAsync, PlayerName, cancellation)
                    .ConfigureAwait(false),
                "player",
                _id)
            .ConfigureAwait(false);
        return names ?? new Dictionary<CultureInfo, string>();
    }

    private async ValueTask<IReadOnlyDictionary<CultureInfo, string?>> FullNamesCoreAsync(
        CancellationToken cancellation)
    {
        IReadOnlyList<Entry>? entries = await _entities.Strategy
            .ReadAsync(
                async () => await _entities.EachAsync(_locales, ProfileAsync, cancellation).ConfigureAwait(false),
                "player",
                _id)
            .ConfigureAwait(false);
        var values = new Dictionary<CultureInfo, string?>(_locales.Count);
        if (entries is null)
        {
            return values;
        }

        for (var i = 0; i < _locales.Count; i++)
        {
            CultureInfo locale = _locales[i];
            values[locale] = entries[i].Get(FullName, locale);
        }

        return values;
    }

    private async ValueTask<IReadOnlyDictionary<CultureInfo, string>> SportIdsCoreAsync(CancellationToken cancellation)
    {
        IReadOnlyDictionary<CultureInfo, string>? sportIds = await _entities.Strategy
            .ReadAsync(
                async () => await _entities.PerLocaleAsync(_locales, ProfileAsync, PlayerSport, cancellation)
                    .ConfigureAwait(false),
                "player",
                _id)
            .ConfigureAwait(false);
        return sportIds ?? new Dictionary<CultureInfo, string>();
    }

    private async ValueTask<UnderageStatus> UnderageCoreAsync(CancellationToken cancellation)
    {
        Entry? shared = await SharedOrNullAsync(cancellation).ConfigureAwait(false);
        return shared is null ? UnderageStatus.Unknown : EnumLookup.UnderageOf(shared.Get(PlayerUnderage, null));
    }

    private async ValueTask<string?> NameCoreAsync(CultureInfo locale, CancellationToken cancellation)
    {
        Entry? entry = await ReadProfileAsync(locale, cancellation).ConfigureAwait(false);
        return entry?.Get(PlayerName, locale);
    }

    private async ValueTask<string?> FullNameCoreAsync(CultureInfo locale, CancellationToken cancellation)
    {
        Entry? entry = await ReadProfileAsync(locale, cancellation).ConfigureAwait(false);
        return entry?.Get(FullName, locale);
    }

    private async ValueTask<string?> SportIdCoreAsync(CultureInfo locale, CancellationToken cancellation)
    {
        Entry? entry = await ReadProfileAsync(locale, cancellation).ConfigureAwait(false);
        return entry?.Get(PlayerSport, null);
    }

    private ValueTask<Entry?> ReadProfileAsync(CultureInfo locale, CancellationToken cancellation) =>
        _entities.Strategy.ReadAsync(
            async () => await ProfileAsync(locale, cancellation).ConfigureAwait(false),
            "player",
            _id);

    private async ValueTask<Entry> ProfileAsync(CultureInfo locale, CancellationToken cancellation)
    {
        Entry entry = await _entities.Profiles.PlayerAsync(_id, locale, cancellation: cancellation).ConfigureAwait(false);
        return Entities.Found(entry, PlayerProfile, locale, this);
    }

    /// <summary>
    /// The player once its profile is loaded in every locale of the player, for its shared fields:
    /// the cache's entry as it is now, which every one of those loads has written to, rather than
    /// what one of them saw when it finished. The loaded one, if the player was invalidated since.
    /// </summary>
    private async ValueTask<Entry> SharedAsync(CancellationToken cancellation)
    {
        IReadOnlyList<Entry> entries = await _entities.EachAsync(_locales, ProfileAsync, cancellation)
            .ConfigureAwait(false);
        Entry loaded = entries[0];
        Entry? now = _entities.Profiles.CachedPlayer(_id);
        return now is not null && now.Generation == loaded.Generation ? now : loaded;
    }

    private ValueTask<Entry?> SharedOrNullAsync(CancellationToken cancellation) =>
        _entities.Strategy.ReadAsync(
            async () => await SharedAsync(cancellation).ConfigureAwait(false),
            "player",
            _id);
}
