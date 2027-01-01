using System.Globalization;

namespace Oddin.OddsFeedSdk.Internal.Cache;

/// <summary>A field in a locale, or a shared field.</summary>
internal readonly record struct Slot(Field Field, CultureInfo? Locale);
