namespace Oddin.OddsFeedSdk.Internal.Cache;

/// <summary>
/// What one live message or match summary says about an entity's live state: the values it carries,
/// and the fields it clears. A field it neither puts nor clears is kept as it is - within a feed
/// message a missing optional score means "keep what you have", never "reset". A field it amends is
/// kept with a part of it changed.
/// </summary>
internal sealed class LiveWrite
{
    private readonly Dictionary<Field, object> _values = new();
    private readonly HashSet<Field> _cleared = new();
    private readonly Dictionary<Field, Func<object, object>> _amended = new();

    private LiveWrite()
    {
    }

    internal static LiveWrite Of() => new();

    /// <summary>The field carries this value; a null value is the same as not putting it.</summary>
    internal LiveWrite Put<T>(Field<T> field, T? value)
    {
        Shared(field);
        if (value is not null)
        {
            _values[field] = value;
            _cleared.Remove(field);
        }

        return this;
    }

    /// <summary>The field has no value any more, such as a match clock once the match is over.</summary>
    internal LiveWrite Clear(Field field)
    {
        Shared(field);
        _values.Remove(field);
        _cleared.Add(field);
        return this;
    }

    /// <summary>
    /// The field keeps the value it holds, changed by <paramref name="change"/>; it stays without one if it holds
    /// none. A value this write puts, or a clear of it, takes the place of the change. The change
    /// returns a value, never null: that is <see cref="Clear"/>.
    /// </summary>
    internal LiveWrite Amend<T>(Field<T> field, Func<T, T> change)
    {
        Shared(field);
        _amended[field] = value => change((T)value)!;
        return this;
    }

    /// <summary>The values once this write is applied to <paramref name="before"/>.</summary>
    internal Dictionary<Field, object> ApplyTo(Dictionary<Field, object> before)
    {
        var after = new Dictionary<Field, object>(before);
        foreach (Field field in _cleared)
        {
            after.Remove(field);
        }

        foreach (var (field, change) in _amended)
        {
            if (after.TryGetValue(field, out object? value))
            {
                after[field] = change(value);
            }
        }

        foreach (var (field, value) in _values)
        {
            after[field] = value;
        }

        return after;
    }

    /// <summary>
    /// The values once this write fills <paramref name="before"/>: only the fields it has none for,
    /// clearing nothing; and whether it added anything.
    /// </summary>
    internal (Dictionary<Field, object> Values, bool Added) Fill(Dictionary<Field, object> before)
    {
        var after = new Dictionary<Field, object>(before);
        bool added = false;
        foreach (var (field, value) in _values)
        {
            if (!after.ContainsKey(field))
            {
                after[field] = value;
                added = true;
            }
        }

        return (after, added);
    }

    private static void Shared(Field field)
    {
        if (field.IsLocalized)
        {
            throw new ArgumentException(field + " has a value per locale; live state has none");
        }
    }
}
