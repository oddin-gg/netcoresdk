using System.Globalization;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.Internal.Rest;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>
/// The match and fixture caches, the live state of matches, and the loaders that fill them from the
/// API.
/// </summary>
internal sealed class MatchCaches : IMessageCaches
{
    /// <summary>How long a match or a fixture is fresh, as in 0.0.x.</summary>
    internal static readonly TimeSpan Age = TimeSpan.FromHours(12);

    internal MatchCaches(
        ApiClient client,
        ProfileCaches profiles,
        SideLoads sideLoads,
        CacheSizes sizes,
        CultureInfo defaultLocale,
        TimeSpan timeout,
        FeedClock clock,
        ILoggerFactory loggers,
        Takeover? takeover = null) => throw new NotImplementedException();

    internal ValueTask<Entry> MatchAsync(
        URN id,
        CultureInfo locale,
        Deadline? within = null,
        CancellationToken cancellation = default) => throw new NotImplementedException();

    internal ValueTask<Entry> FixtureAsync(URN id, CancellationToken cancellation = default) =>
        throw new NotImplementedException();

    internal ValueTask<LiveState<URN>.LiveValues?> LiveAsync(URN id, CancellationToken cancellation = default) =>
        throw new NotImplementedException();

    public void OddsChange(
        URN matchId,
        long producerId,
        long generatedAt,
        long ageMillis,
        long receivedAt,
        bool mayTakeOver,
        Oddin.OddsFeedSdk.AMQP.Messages.sportEventStatus status) => throw new NotImplementedException();

    public void Replayed(
        URN matchId,
        long producerId,
        long generatedAt,
        long receivedAt,
        Oddin.OddsFeedSdk.AMQP.Messages.sportEventStatus status) => throw new NotImplementedException();

    public void MatchFixtureChange(URN matchId) => throw new NotImplementedException();

    public void TournamentFixtureChange(URN tournamentId) => throw new NotImplementedException();

    internal void Clear(URN id) => throw new NotImplementedException();

    internal void Clear() => throw new NotImplementedException();

    internal Task<IReadOnlyList<URN>> ScheduleAsync(
        Func<CancellationToken, Task<scheduleEndpoint>> fetch,
        CultureInfo locale,
        CancellationToken cancellation = default) => throw new NotImplementedException();

    internal void Preload(URN id, IReadOnlyList<CultureInfo> locales) => throw new NotImplementedException();

    internal bool WarmUp(SideLoad load) => throw new NotImplementedException();

    internal CultureInfo DefaultLocale => throw new NotImplementedException();

    internal long DiscardedFetches => throw new NotImplementedException();

    internal long InvalidationsForgotten => throw new NotImplementedException();

    internal long LiveStatesDropped => throw new NotImplementedException();

    internal Entry? CachedMatch(URN id) => throw new NotImplementedException();

    internal Entry? CachedFixture(URN id) => throw new NotImplementedException();

    internal LiveState<URN>.LiveValues? CachedLive(URN id) => throw new NotImplementedException();

    internal IReadOnlyList<long> Bounds => throw new NotImplementedException();

    internal int Preloading => throw new NotImplementedException();

    internal void PreloadsFailedSoFar(long failed) => throw new NotImplementedException();
}
