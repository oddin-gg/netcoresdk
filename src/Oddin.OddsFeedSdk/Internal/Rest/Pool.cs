namespace Oddin.OddsFeedSdk.Internal.Rest;

/// <summary>
/// Which permits an API call waits for. Each pool has its own, so a burst of entity loads cannot
/// hold up a recovery request or the market descriptions, and a burst of event recoveries cannot
/// hold up a producer's.
/// </summary>
internal enum Pool
{
    /// <summary>
    /// A producer's recovery requests, and the producer list and whoami that recovery depends on: 2
    /// at once, one for each of the API's two producers, so a slow recovery of one does not keep
    /// the other's from being sent.
    /// </summary>
    Producer,

    /// <summary>The recovery requests of single events, many of which can be waiting at once: 2 at once.</summary>
    Recovery,

    /// <summary>Market descriptions, void reasons, match status descriptions and sports: 2 at once.</summary>
    Catalog,

    /// <summary>Everything else - entities, schedules, fixture changes, replay: the REST concurrency limit.</summary>
    Data,
}
