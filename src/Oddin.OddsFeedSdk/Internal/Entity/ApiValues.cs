using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>The API's values as the entity caches keep them.</summary>
internal static class ApiValues
{
    /// <summary>An entity's id, or null when it is not a URN: left out, rather than failing the response.</summary>
    internal static URN? Urn(string? id)
    {
        if (id is null)
        {
            return null;
        }

        return URN.TryParseUrn(id, out var prefix, out var type, out long value)
            ? new URN(prefix, type, value)
            : null;
    }

    /// <summary>
    /// A time or a date the API sends without a zone is UTC, as 0.0.x read it; one with an offset is
    /// converted. The result is always in UTC.
    /// </summary>
    internal static DateTime? Time(DateTime value, bool specified)
    {
        if (!specified)
        {
            return null;
        }

        return value.Kind switch
        {
            DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => value,
        };
    }
}
