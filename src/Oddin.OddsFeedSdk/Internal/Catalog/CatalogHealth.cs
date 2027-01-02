namespace Oddin.OddsFeedSdk.Internal.Catalog;

/// <summary>
/// What a catalog reports: how many reads it served stale, how long a value has been served stale,
/// and how its fetches fare.
/// </summary>
/// <param name="Name">the catalog's name</param>
/// <param name="ServedStale">how many reads were served a stale value</param>
/// <param name="StaleFor">how long the longest stale value held has been served stale, or zero</param>
/// <param name="FailedFetches">how many fetches failed</param>
/// <param name="Failing">how many keys whose last fetch failed, remembered for the refresh age, not only those backing off now</param>
/// <param name="EvictedForRoom">how many values the size bound dropped for room</param>
internal sealed record CatalogHealth(
    string Name,
    long ServedStale,
    TimeSpan StaleFor,
    long FailedFetches,
    long Failing,
    long EvictedForRoom);
