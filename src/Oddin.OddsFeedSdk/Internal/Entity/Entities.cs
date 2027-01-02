using System.Collections.Concurrent;
using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Getters;
using Oddin.OddsFeedSdk.Internal.Loader;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>
/// Builds the public entities over the caches, and holds what they share: the caches, the exception
/// strategy, and the fan-out their getters load in.
///
/// <para>An entity built here loads nothing until one of its getters is called, and every getter reads
/// the caches anew, so it sees what was loaded or written since. A getter given a locale loads that
/// locale; any other loads every locale of the entity, side by side. A getter of a tournament's
/// competitors, or of a competitor's players, lists every member its entity names, as 0.0.x did, and
/// returns at once: their profiles start loading in the background, and a reader of a member joins
/// its load; a member whose profile does not load is still listed, and its own getters fail as the
/// strategy says. The getters run on the caller's thread, and wait there.</para>
///
/// <para>A getter that cannot load what it reads follows the exception strategy: THROW throws an
/// ItemNotFoundException, as 0.0.x threw for an entity it could not load, with the API's failure as
/// its cause; CATCH logs it and returns null - a collection as a whole, never a part of it, except a
/// match's competitors, which are none, as 0.0.x had them. Returned collections are the caller's
/// own: a new mutable one on every call. A getter of several locales reads each on its own, as the
/// API answers them, so a clear of the entity meanwhile leaves each value as it was when its locale
/// was read.</para>
///
/// <para>Safe for concurrent use.</para>
/// </summary>
internal sealed class Entities
{
    private readonly FanOut _fanOut;

    /// <summary>The members a list queued for a warm-up, until their load ends: queued once at a time.</summary>
    private readonly ConcurrentDictionary<InLocale, byte> _warming = new();

    internal Entities(
        MatchCaches matches,
        ProfileCaches profiles,
        IMatchStatusDescriptions statuses,
        Strategy strategy,
        int fanOutLimit)
    {
        ArgumentNullException.ThrowIfNull(matches);
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(statuses);
        ArgumentNullException.ThrowIfNull(strategy);
        Matches = matches;
        Profiles = profiles;
        Statuses = statuses;
        Strategy = strategy;
        _fanOut = new FanOut(fanOutLimit);
    }

    internal MatchCaches Matches { get; }

    internal ProfileCaches Profiles { get; }

    internal IMatchStatusDescriptions Statuses { get; }

    internal Strategy Strategy { get; }

    /// <summary>The match, in <paramref name="locales"/>: the first is the one a getter without a locale reads.</summary>
    internal IMatch Match(URN id, IReadOnlyList<CultureInfo> locales) => Match(id, null, locales);

    /// <summary>
    /// The match, with the sport a message named it with: its sport id is then read from there, as
    /// 0.0.x read it, rather than loaded.
    /// </summary>
    internal IMatch Match(URN id, URN? sportId, IReadOnlyList<CultureInfo> locales) =>
        new MatchView(this, id, sportId, Distinct(locales));

    internal ICompetitor Competitor(URN id, IReadOnlyList<CultureInfo> locales) =>
        new CompetitorView(this, id, Distinct(locales));

    internal IPlayer Player(URN id, IReadOnlyList<CultureInfo> locales) =>
        new PlayerView(this, id, Distinct(locales));

    /// <summary>The tournament; its sport is read from its info when <paramref name="sportId"/> is null.</summary>
    internal ITournament Tournament(URN id, URN? sportId, IReadOnlyList<CultureInfo> locales) =>
        new TournamentView(this, id, sportId, Distinct(locales));

    /// <summary>
    /// The event a message names: a match or a tournament, with the sport its routing key gave. A
    /// tournament needs one; any other type is refused.
    /// </summary>
    /// <exception cref="ArgumentNullException">When <paramref name="id"/> is null.</exception>
    /// <exception cref="ArgumentException">When it names a tournament without a sport, or another type.</exception>
    internal ISportEvent Event(URN id, URN? sportId, IReadOnlyList<CultureInfo> locales)
    {
        ArgumentNullException.ThrowIfNull(id);
        return id.Type switch
        {
            URN.TypeMatch => Match(id, sportId, locales),
            URN.TypeTournament => sportId is null
                ? throw new ArgumentException($"tournament message {Quoted.Short(id.ToString())} without sport in routing key", nameof(sportId))
                : Tournament(id, sportId, locales),
            _ => throw new ArgumentException($"Unsupported SportEvent type: {Quoted.Short(id.Type)}", nameof(id)),
        };
    }

    internal ISport Sport(URN id, IReadOnlyList<CultureInfo> locales) =>
        new SportView(this, id, Distinct(locales));

    /// <summary>
    /// The sport as the sport list names it: one the list does not have is not found, though a
    /// tournament or a competitor named it, as the client asks for a sport by id.
    /// </summary>
    internal ISport ListedSport(URN id, IReadOnlyList<CultureInfo> locales) =>
        new SportView(this, id, Distinct(locales), listedOnly: true);

    /// <summary>What <paramref name="load"/> returns for each item, loaded side by side; the first failure fails all.</summary>
    internal ValueTask<IReadOnlyList<TR>> EachAsync<T, TR>(
        IReadOnlyList<T> items,
        Func<T, CancellationToken, ValueTask<TR>> load,
        CancellationToken cancellation = default) =>
        _fanOut.EachAsync(items, load, cancellation);

    /// <summary>
    /// Starts loading each of <paramref name="members"/> in each of <paramref name="locales"/> in the
    /// background, and waits for none of them: what a list of members does so that its reader finds
    /// them loaded, or joins their loads, rather than loading one after another. Best effort: a member
    /// that is fresh, whose load is under way, or that a list queued already, is not queued again. They
    /// run on the side-loads a summary's competitors and a message's preload leave idle, and a full
    /// queue of them drops the rest, so a long list never crowds those out. A load that fails fails
    /// nothing, and the member's own getters load it when they are called.
    /// </summary>
    /// <param name="members">the members to warm</param>
    /// <param name="locales">the locales to warm them in</param>
    /// <param name="warm">whether the member needs no load in the locale</param>
    /// <param name="load">the member's load in the locale, within the side-load's deadline</param>
    internal void WarmEach<T>(
        IReadOnlyList<T> members,
        IReadOnlyList<CultureInfo> locales,
        Func<T, CultureInfo, bool> warm,
        Func<T, CultureInfo, Deadline, CancellationToken, Task> load)
        where T : notnull
    {
        foreach (T member in members)
        {
            foreach (CultureInfo locale in locales)
            {
                var key = new InLocale(member, locale);
                if (warm(member, locale) || !_warming.TryAdd(key, 0))
                {
                    continue;
                }

                bool queued = Matches.WarmUp(async (deadline, cancellation) =>
                {
                    try
                    {
                        await load(member, locale, deadline, cancellation).ConfigureAwait(false);
                    }
                    finally
                    {
                        _warming.TryRemove(key, out _);
                    }
                });
                if (!queued)
                {
                    _warming.TryRemove(key, out _);
                }
            }
        }
    }

    /// <summary>A localized field in each of <paramref name="locales"/> that has it, in their order; a new map.</summary>
    internal async ValueTask<IReadOnlyDictionary<CultureInfo, T>> PerLocaleAsync<T>(
        IReadOnlyList<CultureInfo> locales,
        Func<CultureInfo, CancellationToken, ValueTask<Entry>> load,
        Field<T> field,
        CancellationToken cancellation = default)
        where T : class
    {
        IReadOnlyList<Entry> entries = await EachAsync(locales, load, cancellation).ConfigureAwait(false);
        var values = new Dictionary<CultureInfo, T>(locales.Count);
        for (var i = 0; i < locales.Count; i++)
        {
            CultureInfo locale = locales[i];
            T? value = entries[i].Get(field, field.IsLocalized ? locale : null);
            if (value is not null)
            {
                values[locale] = value;
            }
        }

        return values;
    }

    /// <summary>
    /// The entity once its profile is loaded in every locale of the entity, for its shared fields:
    /// the cache's entry as it is now, which every one of those loads has written to, rather than
    /// what one of them saw when it finished. The loaded one, if the entity was invalidated since.
    /// </summary>
    internal static Entry Newest(Entry loaded, Entry? now) =>
        now is not null && now.Generation == loaded.Generation ? now : loaded;

    /// <summary>
    /// The entry, if <paramref name="endpoint"/> described the entity in <paramref name="locale"/>: an
    /// entry it did not is an entity the API does not know, or one invalidated again while it loaded.
    /// </summary>
    /// <exception cref="ItemNotFoundException">When it did not.</exception>
    internal static Entry Found(Entry entry, Endpoint endpoint, CultureInfo locale, object entity)
    {
        if (!entry.IsLoaded(endpoint, locale))
        {
            string id = entity.ToString() ?? string.Empty;
            throw new ItemNotFoundException(id, Quoted.Short(id) + " not found in " + locale);
        }

        return entry;
    }

    private static List<CultureInfo> Distinct(IReadOnlyList<CultureInfo> locales)
    {
        ArgumentNullException.ThrowIfNull(locales);
        if (locales.Count == 0)
        {
            throw new ArgumentException("an entity is read in one locale at least", nameof(locales));
        }

        var seen = new HashSet<CultureInfo>();
        var distinct = new List<CultureInfo>(locales.Count);
        foreach (CultureInfo locale in locales)
        {
            ArgumentNullException.ThrowIfNull(locale);
            if (seen.Add(locale))
            {
                distinct.Add(locale);
            }
        }

        return distinct;
    }

    /// <summary>A member in one locale: one warm-up load.</summary>
    private sealed record InLocale(object Member, CultureInfo Locale);
}
