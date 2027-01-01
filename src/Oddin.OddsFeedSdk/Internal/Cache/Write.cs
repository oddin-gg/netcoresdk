using System.Globalization;

namespace Oddin.OddsFeedSdk.Internal.Cache;

/// <summary>
/// What one response or message says about one entity: the endpoint it came from, the locale it was
/// fetched in, and the values it carries. A field it does not put is a field it does not carry.
/// </summary>
internal sealed class Write
{
    private readonly Endpoint _endpoint;
    private readonly CultureInfo? _locale;
    private readonly Dictionary<Slot, object> _values = new();
    private readonly HashSet<Field> _unsaid = new();

    private Write(Endpoint endpoint, CultureInfo? locale)
    {
        _endpoint = endpoint;
        _locale = locale;
    }

    /// <summary>From <paramref name="endpoint"/>, fetched in <paramref name="locale"/>; null for a source without one.</summary>
    internal static Write From(Endpoint endpoint, CultureInfo? locale) => new(endpoint, locale);

    /// <summary>The field carries this value; a null value is the same as not putting it.</summary>
    internal Write Put<T>(Field<T> field, T? value)
    {
        if (value is not null)
        {
            _values[field.Slot(_locale)] = value;
        }

        return this;
    }

    /// <summary>
    /// The response says nothing of the field, though its endpoint always sends it: a part of the
    /// response that was missing, so the field is kept rather than cleared.
    /// </summary>
    internal Write Unsaid(Field field)
    {
        _unsaid.Add(field);
        return this;
    }

    internal HashSet<Field> Unsaid() => _unsaid;

    internal Endpoint Endpoint() => _endpoint;

    internal CultureInfo? Locale() => _locale;

    internal Dictionary<Slot, object> Values() => _values;
}
