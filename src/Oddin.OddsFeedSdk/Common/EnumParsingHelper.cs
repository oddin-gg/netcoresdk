using System.Globalization;

namespace Oddin.OddsFeedSdk.Common;

/// <summary>Parses enum values from integers.</summary>
public static class EnumParsingHelper
{
    /// <summary>Returns the member of <typeparamref name="TEnum"/> with the given value.</summary>
    /// <exception cref="ArgumentException">
    /// When <typeparamref name="TEnum"/> is not an enum, is not based on <see cref="int"/>, or has no member with the value.
    /// </exception>
    public static TEnum GetEnumFromInt<TEnum>(int value)
        where TEnum : Enum
    {
        var enumType = typeof(TEnum);
        if (enumType.IsEnum == false)
        {
            throw new ArgumentException(
                string.Create(
                    CultureInfo.CurrentCulture,
                    $"{nameof(EnumParsingHelper)} cannot parse {value} to {enumType.Name}, because {enumType.Name} is not an enum!"));
        }

        if (Enum.IsDefined(enumType, value) == false)
        {
            throw new ArgumentException(
                string.Create(
                    CultureInfo.CurrentCulture,
                    $"{nameof(EnumParsingHelper)} cannot parse {value} to {enumType.Name}, because {value} is not a member of {enumType.Name}!"));
        }

        return (TEnum)(object)value;
    }
}
