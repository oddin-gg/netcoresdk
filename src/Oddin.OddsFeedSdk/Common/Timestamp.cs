namespace Oddin.OddsFeedSdk.Common;

/// <summary>Conversions between epoch milliseconds and <see cref="DateTime"/>.</summary>
public static class Timestamp
{
    /// <summary>Converts a date and time to milliseconds since the Unix epoch.</summary>
    public static long ToEpochTimeMilliseconds(this DateTime dateTime) =>
        new DateTimeOffset(dateTime).ToUnixTimeMilliseconds();

    /// <summary>Converts milliseconds since the Unix epoch to a UTC date and time.</summary>
    public static DateTime FromEpochTimeMilliseconds(this long timestamp) =>
        DateTimeOffset.FromUnixTimeMilliseconds(timestamp).UtcDateTime;

    /// <summary>The current time in milliseconds since the Unix epoch.</summary>
    public static long Now()
    {
#pragma warning disable RS0030 // The SDK itself does not call this; a client that needs the current time gets it from TimeProvider.System.
        return TimeProvider.System.GetUtcNow().ToUnixTimeMilliseconds();
#pragma warning restore RS0030
    }

    /// <summary>Converts seconds to milliseconds.</summary>
    public static long FromSeconds(int seconds) => seconds * 1000L;

    /// <summary>Converts minutes to milliseconds.</summary>
    public static long FromMinutes(int minutes) => minutes * 60 * 1000L;
}
