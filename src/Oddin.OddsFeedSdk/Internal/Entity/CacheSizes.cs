using Oddin.OddsFeedSdk.Configuration.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>
/// How many entries the caches a client can size hold each, as 0.0.x's four options set them. The
/// live state of matches follows the match cache: it holds one record per match, read with it.
/// Tournaments and sports, which no option sizes, keep their fixed bound.
///
/// <para>A size under one is one. A read takes what it loaded from the cache, and a cache of none drops
/// it before the read does: the entity would read as not found, as on 0.0.x, whose options took any
/// size.</para>
/// </summary>
internal sealed record CacheSizes
{
    internal CacheSizes(long matches, long fixtures, long competitors, long players)
    {
        Matches = Math.Max(1, matches);
        Fixtures = Math.Max(1, fixtures);
        Competitors = Math.Max(1, competitors);
        Players = Math.Max(1, players);
    }

    /// <summary>0.0.x's defaults, for a test or a benchmark that has no configuration.</summary>
    internal static readonly CacheSizes Defaults = new(
        FeedOptionDefaults.MaxMatchCacheSize,
        FeedOptionDefaults.MaxFixtureCacheSize,
        FeedOptionDefaults.MaxCompetitorCacheSize,
        FeedOptionDefaults.MaxPlayerCacheSize);

    internal long Matches { get; }

    internal long Fixtures { get; }

    internal long Competitors { get; }

    internal long Players { get; }

    /// <summary>What the configuration sets.</summary>
    internal static CacheSizes From(FeedOptions options) =>
        new(
            options.MaxMatchCacheSize,
            options.MaxFixtureCacheSize,
            options.MaxCompetitorCacheSize,
            options.MaxPlayerCacheSize);
}
