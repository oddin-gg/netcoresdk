using System.Globalization;
using System.Net.Http.Headers;

namespace Oddin.OddsFeedSdk.Internal.Rest;

/// <summary>Reads the <c>Retry-After</c> header in the form the API sends and in both standard ones.</summary>
internal static class RetryAfter
{
    /// <summary>
    /// The largest number read as seconds to wait: a year. A larger one is the Unix time in seconds
    /// from which the request may be repeated. Unix times are above 1.7 billion and a year has 31.5
    /// million seconds, so the two cannot meet.
    /// </summary>
    internal const long LongestWaitSeconds = 365 * 24 * 60 * 60;

    private static readonly long LastUnixTime = DateTimeOffset.MaxValue.ToUnixTimeSeconds();
    private static readonly string[] HttpDates = ["ddd, d MMM yyyy HH:mm:ss 'GMT'", "ddd, d MMM yyyy HH:mm:ss zzz"];

    /// <summary>The wait the first <c>Retry-After</c> of <paramref name="headers"/> asks for at <paramref name="now"/>.</summary>
    internal static TimeSpan? Read(HttpResponseHeaders? headers, DateTimeOffset now) =>
        headers is not null && headers.TryGetValues("Retry-After", out var values) ? Read(values.First(), now) : null;

    /// <summary>
    /// The wait <paramref name="value"/> asks for at <paramref name="now"/>: zero for a time that is
    /// not ahead, null for a negative number and for what is not readable.
    /// </summary>
    internal static TimeSpan? Read(string value, DateTimeOffset now)
    {
        value = value.Trim();
        if (long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
        {
            return number switch
            {
                < 0 => null,
                <= LongestWaitSeconds => TimeSpan.FromSeconds(number),
                _ => number > LastUnixTime ? TimeSpan.MaxValue : Until(DateTimeOffset.FromUnixTimeSeconds(number), now),
            };
        }

        return DateTimeOffset.TryParseExact(
            value, HttpDates, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? Until(at, now)
            : null;
    }

    private static TimeSpan Until(DateTimeOffset at, DateTimeOffset now) => at > now ? at - now : TimeSpan.Zero;
}
