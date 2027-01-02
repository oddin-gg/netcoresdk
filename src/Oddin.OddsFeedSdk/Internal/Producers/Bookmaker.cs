using System.Globalization;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Rest;

namespace Oddin.OddsFeedSdk.Internal.Producers;

/// <summary>
/// Who the access token belongs to, from whoami. A time without a zone is read in the machine's zone,
/// as 0.0.x read it.
/// </summary>
internal sealed record Bookmaker(DateTime ExpireAt, int BookmakerId, string VirtualHost)
{
    /// <summary>How soon an expiry is worth a warning, as 0.0.x warned.</summary>
    private static readonly TimeSpan ExpiresSoonWindow = TimeSpan.FromDays(7);

    /// <summary>
    /// The details whoami sent; throws when an attribute the feed needs is missing, or the id is not a
    /// number.
    /// </summary>
    internal static Bookmaker From(bookmakerDetail whoami)
    {
        ArgumentNullException.ThrowIfNull(whoami);
        // The schema marks expire_at required, so the generated class has no flag for it: a missing
        // attribute decodes to default(DateTime), the same as an explicit 0001-01-01T00:00:00.
        if (whoami.expire_at == default)
            throw Missing("expire_at");
        string bookmakerId = Required(whoami.bookmaker_id, "bookmaker_id");
        string virtualHost = Required(whoami.virtual_host, "virtual_host");
        int? id = ApiClient.BookmakerIdOrProblem(bookmakerId, out string? problem);
        if (id is null)
            throw new CommunicationException("Failed to init odds feed: " + problem);
        return new Bookmaker(whoami.expire_at, id.Value, virtualHost);
    }

    private static string Required(string? value, string attribute) =>
        value ?? throw Missing(attribute);

    private static CommunicationException Missing(string attribute) =>
        new("Failed to init odds feed: whoami answered without " + attribute);

    /// <summary>
    /// The name the feed's broker connection goes by, 0.0.x's <c>of-sdk-&lt;bookmaker&gt;-&lt;node&gt;</c>,
    /// the node -1 when none is set.
    /// </summary>
    internal string ConnectionName(int? nodeId) =>
        "of-sdk-"
        + BookmakerId.ToString(CultureInfo.InvariantCulture)
        + "-"
        + (nodeId ?? -1).ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Whether the access token expires within seven days of <paramref name="now"/>: 0.0.x warned then, so
    /// a client has notice before the broker refuses it. An expiry at the end of the calendar, a token
    /// that never expires, is read in every zone.
    /// </summary>
    internal bool ExpiresSoon(DateTimeOffset now) =>
        ExpireAt.ToUniversalTime() < now.UtcDateTime.Add(ExpiresSoonWindow);
}
