using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>The public enums for the values of the REST API and the feed.</summary>
internal static class EnumLookup
{
    /// <summary>The status with this REST name, or <see cref="EventStatus.Unknown"/>.</summary>
    internal static EventStatus EventStatusOfApi(string? name) => name switch
    {
        "not_started" => EventStatus.NotStarted,
        "live" => EventStatus.Live,
        "suspended" => EventStatus.Suspended,
        "ended" => EventStatus.Ended,
        "closed" => EventStatus.Finished,
        "cancelled" => EventStatus.Cancelled,
        "abandoned" => EventStatus.Abandoned,
        "delayed" => EventStatus.Delayed,
        "unknown" => EventStatus.Unknown,
        "postponed" => EventStatus.Postponed,
        "interrupted" => EventStatus.Interrupted,
        _ => EventStatus.Unknown,
    };

    /// <summary>
    /// The status for the number the feed sends. The feed numbers differ from the API ids (the feed's 9
    /// is <see cref="EventStatus.Abandoned"/>), so this maps by number; anything else is
    /// <see cref="EventStatus.Unknown"/>.
    /// </summary>
    internal static EventStatus EventStatusOfFeed(int status) => status switch
    {
        0 => EventStatus.NotStarted,
        1 => EventStatus.Live,
        2 => EventStatus.Suspended,
        3 => EventStatus.Ended,
        4 => EventStatus.Finished,
        5 => EventStatus.Cancelled,
        6 => EventStatus.Delayed,
        7 => EventStatus.Interrupted,
        8 => EventStatus.Postponed,
        9 => EventStatus.Abandoned,
        _ => EventStatus.Unknown,
    };

    /// <summary>Anything but <c>not_available</c>, including no value, counts as available.</summary>
    internal static LiveOddsAvailability LiveOddsAvailabilityOfApi(string? value) =>
        value == "not_available" ? LiveOddsAvailability.NOT_AVAILABLE : LiveOddsAvailability.AVAILABLE;

    /// <summary>The status for the number the API sent: <see cref="UnderageStatus.Unknown"/> for no value and any other number.</summary>
    internal static UnderageStatus UnderageOf(int? value) => value switch
    {
        0 => UnderageStatus.No,
        1 => UnderageStatus.Yes,
        _ => UnderageStatus.Unknown,
    };
}
