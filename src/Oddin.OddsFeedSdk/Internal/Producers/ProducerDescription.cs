namespace Oddin.OddsFeedSdk.Internal.Producers;

/// <summary>One producer of the producer list, as the API describes it.</summary>
internal sealed record ProducerDescription(
    long Id,
    string Name,
    string Description,
    string ApiUrl,
    bool Active,
    string Scopes,
    int StatefulRecoveryWindowInMinutes);
