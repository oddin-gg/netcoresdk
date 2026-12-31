using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Internal.Messages;

/// <summary>
/// What the mapper asks of the rest of the SDK: the producer, the event, and the names of markets and
/// outcomes. Mapping itself asks for no name and makes no network call.
/// </summary>
internal interface IMessageDependencies
{
    IProducer Producer(int id);

    /// <summary>
    /// The event with this id. No <paramref name="cultures"/> means the default culture of the configuration.
    /// </summary>
    ISportEvent Event(URN id, URN? sport, IEnumerable<CultureInfo> cultures);

    string? MarketName(
        int marketId,
        IReadOnlyDictionary<string, string> specifiers,
        ISportEvent sportEvent,
        CultureInfo culture);

    string? OutcomeName(
        int marketId,
        IReadOnlyDictionary<string, string> specifiers,
        ISportEvent sportEvent,
        string? outcomeId,
        CultureInfo culture);
}
