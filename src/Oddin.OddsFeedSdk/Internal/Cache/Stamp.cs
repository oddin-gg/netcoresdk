namespace Oddin.OddsFeedSdk.Internal.Cache;

/// <summary>
/// The state of an entry when a fetch started.
/// </summary>
/// <param name="Present">whether there was an entry</param>
/// <param name="Generation">its generation then</param>
/// <param name="LastInvalidation">the generation of the key's last invalidation then, 0 for none</param>
/// <param name="StartedAt">the newest generation given out then: any invalidation after it is news</param>
/// <param name="Fetch">its place in the order the cache's fetches started in</param>
/// <param name="Abandoned">whether the fetch's loader has given up on it</param>
internal sealed record Stamp(
    bool Present,
    long Generation,
    long LastInvalidation,
    long StartedAt,
    long Fetch,
    Func<bool> Abandoned);
