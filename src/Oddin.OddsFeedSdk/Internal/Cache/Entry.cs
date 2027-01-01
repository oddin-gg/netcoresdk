using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Oddin.OddsFeedSdk.Internal.Cache;

/// <summary>
/// One cached entity at one moment: its values, which of them an authoritative endpoint wrote (or
/// cleared), when each authoritative endpoint was last fetched in each locale, and its generation.
/// Immutable; a write makes a new one.
///
/// <para>An invalidated entry keeps its place with a new generation and nothing else - a tombstone - so
/// a fetch that started before the invalidation can tell and throw its result away.</para>
/// </summary>
internal sealed class Entry
{
    private readonly long _generation;
    private readonly Dictionary<Slot, object> _values;
    private readonly HashSet<Slot> _authoritative;
    private readonly Dictionary<Loaded, long> _loaded;
    private readonly long _changedAt;

    /// <summary>
    /// Per authoritative endpoint, the fetch - by the order fetches started in - that last wrote its
    /// shared fields; none for an endpoint not written yet.
    /// </summary>
    private readonly Dictionary<Endpoint, long> _sharedFrom;

    /// <summary>
    /// Per shared field, the fetch that last wrote or cleared it. A fetch that left the field out
    /// and did not clear it has no say on it, so an older fetch that sent it still writes it.
    /// </summary>
    private readonly Dictionary<Slot, long> _slotFrom;

    private Entry(
        long generation,
        Dictionary<Slot, object> values,
        HashSet<Slot> authoritative,
        Dictionary<Loaded, long> loaded,
        long changedAt,
        Dictionary<Endpoint, long> sharedFrom,
        Dictionary<Slot, long> slotFrom)
    {
        _generation = generation;
        _values = values;
        _authoritative = authoritative;
        _loaded = loaded;
        _changedAt = changedAt;
        _sharedFrom = sharedFrom;
        _slotFrom = slotFrom;
    }

    /// <summary>An entry with nothing in it yet, of a generation no other entry of its cache has had.</summary>
    internal static Entry Empty(long generation)
    {
        return new Entry(
            generation,
            new Dictionary<Slot, object>(),
            new HashSet<Slot>(),
            new Dictionary<Loaded, long>(),
            0,
            new Dictionary<Endpoint, long>(),
            new Dictionary<Slot, long>());
    }

    /// <summary>The fetch that last wrote the endpoint's shared fields, by the order fetches started in; 0 for none.</summary>
    internal long SharedFrom(Endpoint endpoint) => _sharedFrom.GetValueOrDefault(endpoint, 0L);

    private static readonly Entry NoneEntry = Empty(0);

    /// <summary>What a reader gets for a key its cache holds nothing of: no values, nothing loaded.</summary>
    internal static Entry None => NoneEntry;

    /// <summary>When it last changed, on the cache's ticker: what its age counts from.</summary>
    internal long ChangedAt => _changedAt;

    internal long Generation => _generation;

    /// <summary>The field's value in <paramref name="locale"/>, or null; a shared field ignores the locale.</summary>
    internal T? Get<T>(Field<T> field, CultureInfo? locale)
    {
        // a slot holds only what a Write put for its field
        return _values.TryGetValue(field.Slot(locale), out var value) ? (T)value : default;
    }

    /// <summary>Whether <paramref name="endpoint"/> was ever fetched in <paramref name="locale"/> for this entry.</summary>
    internal bool IsLoaded(Endpoint endpoint, CultureInfo locale)
    {
        return _loaded.ContainsKey(new Loaded(endpoint, locale));
    }

    /// <summary>
    /// Whether <paramref name="endpoint"/> was fetched in <paramref name="locale"/> within <paramref name="age"/> of
    /// <paramref name="nowNanos"/>, both on the cache's ticker: the feed's monotonic clock, so a step of the
    /// wall clock changes no entry's age. Each authoritative endpoint of an entity has its own: a match's
    /// fixture fetched says nothing about its summary.
    /// </summary>
    internal bool IsFresh(Endpoint endpoint, CultureInfo locale, long nowNanos, TimeSpan age)
    {
        return _loaded.TryGetValue(new Loaded(endpoint, locale), out long at)
               && nowNanos - at <= checked(age.Ticks * 100L);
    }

    /// <summary>Whether an authoritative endpoint wrote or cleared this field in <paramref name="locale"/>.</summary>
    internal bool IsAuthoritative(Field field, CultureInfo? locale)
    {
        return _authoritative.Contains(field.Slot(locale));
    }

    /// <summary>
    /// An authoritative response: it replaces every field it is authoritative for in its locale, and
    /// its shared fields in any locale, and marks them. A field it does not carry is cleared and
    /// marked only when the endpoint always sends it when it exists - a localized one in its locale,
    /// a shared one in any - since only then does its absence say it is gone; one the endpoint may
    /// leave out is kept as it is. What it carries of fields another endpoint owns it writes by the
    /// fill rule: only where absent and unmarked.
    ///
    /// <para>Two locales of one entity can be fetched at once: a response from a fetch that started
    /// before the one that last wrote or cleared a shared field writes its locale's fields, but leaves
    /// that newer shared one alone. A shared field the newer fetch left out, and did not clear, is
    /// the older one's to write, as if the two had answered in the order they started. Another
    /// endpoint's response is not in that race.</para>
    /// </summary>
    /// <param name="write">the authoritative response</param>
    /// <param name="now">the time of the write on the cache's ticker</param>
    /// <param name="fetch">the fetch's place in the order fetches of this cache started in</param>
    internal Entry Authoritative(Write write, long now, long fetch)
    {
        CultureInfo? locale = write.Locale();
        if (locale is null)
        {
            throw new ArgumentException("an authoritative response from " + write.Endpoint() + " has a locale");
        }

        var nextValues = new Dictionary<Slot, object>(_values);
        var nextAuthoritative = new HashSet<Slot>(_authoritative);
        var owned = new HashSet<Slot>();
        var nextSlotFrom = new Dictionary<Slot, long>(_slotFrom);
        // each field has one authoritative endpoint: only its own other responses race over it
        foreach (var field in write.Endpoint().AuthoritativeFor)
        {
            Slot slot = field.Slot(locale);
            owned.Add(slot);
            bool shared = !field.IsLocalized;
            if (shared && fetch < _slotFrom.GetValueOrDefault(slot, 0L))
            {
                continue;
            }

            object? value = write.Values().GetValueOrDefault(slot);
            if (value is not null)
            {
                nextValues[slot] = value;
                nextAuthoritative.Add(slot);
            }
            else if (write.Endpoint().AlwaysSent.Contains(field) && !write.Unsaid().Contains(field))
            {
                nextValues.Remove(slot);
                nextAuthoritative.Add(slot);
            }
            else
            {
                continue;
            }

            if (shared)
            {
                nextSlotFrom[slot] = fetch;
            }
        }

        foreach (var carried in write.Values())
        {
            Slot slot = carried.Key;
            if (!owned.Contains(slot) && !nextValues.ContainsKey(slot) && !nextAuthoritative.Contains(slot))
            {
                nextValues[slot] = carried.Value;
            }
        }

        var nextLoaded = new Dictionary<Loaded, long>(_loaded);
        nextLoaded[new Loaded(write.Endpoint(), locale)] = now;
        var nextShared = new Dictionary<Endpoint, long>(_sharedFrom);
        nextShared[write.Endpoint()] =
            nextShared.TryGetValue(write.Endpoint(), out long previous) ? Math.Max(previous, fetch) : fetch;
        return new Entry(_generation, nextValues, nextAuthoritative, nextLoaded, now, nextShared, nextSlotFrom);
    }

    /// <summary>
    /// A response from another endpoint: it adds what is absent and was never written or cleared by
    /// the authoritative endpoint, and nothing else. It marks no locale as loaded.
    /// </summary>
    internal Entry Fill(Write write, long now)
    {
        var nextValues = new Dictionary<Slot, object>(_values);
        bool changed = false;
        foreach (var value in write.Values())
        {
            if (!nextValues.ContainsKey(value.Key) && !_authoritative.Contains(value.Key))
            {
                nextValues[value.Key] = value.Value;
                changed = true;
            }
        }

        return changed
            ? new Entry(_generation, nextValues, _authoritative, _loaded, now, _sharedFrom, _slotFrom)
            : this;
    }

    /// <summary>The tombstone of this entry: nothing kept but a new generation.</summary>
    [SuppressMessage(
        "Performance",
        "CA1822:Mark members as static",
        Justification = "It is the entry's invalidation; the cache calls it on the entry it holds.")]
    internal Entry Invalidated(long generation, long now)
    {
        return new Entry(
            generation,
            new Dictionary<Slot, object>(),
            new HashSet<Slot>(),
            new Dictionary<Loaded, long>(),
            now,
            new Dictionary<Endpoint, long>(),
            new Dictionary<Slot, long>());
    }

    /// <summary>An endpoint fetched in a locale.</summary>
    private readonly record struct Loaded(Endpoint Endpoint, CultureInfo Locale);
}
