using System.Globalization;

namespace Oddin.OddsFeedSdk.Internal.Cache;

/// <summary>
/// One field of a cached entity: its name, and whether it has a value per locale. Fields are
/// compared by identity, so each entity declares its own as constants.
/// </summary>
internal abstract class Field
{
    private readonly string _name;
    private readonly bool _localized;

    private protected Field(string name, bool localized)
    {
        _name = name;
        _localized = localized;
    }

    internal string Name => _name;

    internal bool IsLocalized => _localized;

    /// <summary>Where this field's value for <paramref name="locale"/> is kept; a shared field ignores the locale.</summary>
    internal Slot Slot(CultureInfo? locale)
    {
        if (_localized && locale is null)
        {
            throw new ArgumentException(_name + " has a value per locale; which one?");
        }

        return new Slot(this, _localized ? locale : null);
    }

    public override string ToString() => _name;
}

/// <summary>
/// One field of a cached entity, typed by the type of its value.
/// </summary>
/// <typeparam name="T">the type of its value</typeparam>
internal sealed class Field<T> : Field
{
    private Field(string name, bool localized)
        : base(name, localized)
    {
    }

    /// <summary>A field with a value per locale, such as a name.</summary>
    internal static Field<T> Localized(string name)
    {
        RefuseNonNullableDefault(name);
        return new Field<T>(name, true);
    }

    /// <summary>A field with one value whatever the locale, such as a start time.</summary>
    internal static Field<T> Shared(string name)
    {
        RefuseNonNullableDefault(name);
        return new Field<T>(name, false);
    }

    /// <summary>An absent value reads as null, so a type whose default is not null cannot be a field.</summary>
    private static void RefuseNonNullableDefault(string name)
    {
        if (default(T) is not null)
        {
            throw new ArgumentException(
                name + " holds a " + typeof(T).Name + " whose default is not null; declare it nullable, as Field<DateTime?>");
        }
    }
}
