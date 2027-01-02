using Oddin.OddsFeedSdk.API.Models;

namespace Oddin.OddsFeedSdk.Internal.Producers;

/// <summary>One producer of the producer list, as the API describes it.</summary>
internal sealed record ProducerDescription(
    long Id,
    string Name,
    string Description,
    string ApiUrl,
    bool Active,
    string Scopes,
    int StatefulRecoveryWindowInMinutes)
{
    /// <summary>
    /// The producer list's model as it was decoded; a missing text stays null, so that the check of
    /// the producer list still sees it.
    /// </summary>
    internal static ProducerDescription From(producer producer) =>
        new(
            producer.id,
            producer.name!,
            producer.description!,
            producer.api_url!,
            producer.active,
            producer.scope!,
            producer.stateful_recovery_window_in_minutes);
}
