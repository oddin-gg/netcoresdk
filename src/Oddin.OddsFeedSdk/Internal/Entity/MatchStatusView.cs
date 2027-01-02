using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Getters;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>
/// A match's status as the client holds it. The getters read the match's live state - the feed's
/// while it is live, the summary's once it is quiet - each anew, so a getter inside a callback sees
/// what the message wrote.
///
/// <para>What the feed and the summary never sent reads as 0.0.x read it: no scores are 0, no period
/// scores an empty list, no scoreboard availability false.</para>
/// </summary>
internal sealed class MatchStatusView : IMatchStatus, IAsyncMatchStatus
{
    private readonly Entities _entities;
    private readonly URN _id;
    private readonly IReadOnlyList<CultureInfo> _locales;

    internal MatchStatusView(Entities entities, URN id, IReadOnlyList<CultureInfo> locales)
    {
        _entities = entities;
        _id = id;
        _locales = locales;
    }

    public IEnumerable<IPeriodScore>? PeriodScores => Blocking.Wait(PeriodScoresCoreAsync(CancellationToken.None));

    public Task<IEnumerable<IPeriodScore>?> GetPeriodScoresAsync(CancellationToken cancellationToken = default) =>
        PeriodScoresCoreAsync(cancellationToken).AsTask();

    public int? MatchStatusId => Blocking.Wait(MatchStatusIdCoreAsync(CancellationToken.None));

    public Task<int?> GetMatchStatusIdAsync(CancellationToken cancellationToken = default) =>
        MatchStatusIdCoreAsync(cancellationToken).AsTask();

    /// <summary>The match status, described in every locale of the match.</summary>
    public ILocalizedNamedValue? MatchStatus => Blocking.Wait(MatchStatusCoreAsync(_locales, CancellationToken.None));

    public Task<ILocalizedNamedValue?> GetMatchStatusAsync(CancellationToken cancellationToken = default) =>
        MatchStatusCoreAsync(_locales, cancellationToken).AsTask();

    public ILocalizedNamedValue? GetMatchStatus(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return Blocking.Wait(MatchStatusCoreAsync([culture], CancellationToken.None));
    }

    public Task<ILocalizedNamedValue?> GetMatchStatusAsync(
        CultureInfo culture,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return MatchStatusCoreAsync([culture], cancellationToken).AsTask();
    }

    public double? HomeScore => Blocking.Wait(HomeScoreCoreAsync(CancellationToken.None));

    public Task<double?> GetHomeScoreAsync(CancellationToken cancellationToken = default) =>
        HomeScoreCoreAsync(cancellationToken).AsTask();

    public double? AwayScore => Blocking.Wait(AwayScoreCoreAsync(CancellationToken.None));

    public Task<double?> GetAwayScoreAsync(CancellationToken cancellationToken = default) =>
        AwayScoreCoreAsync(cancellationToken).AsTask();

    /// <summary>False under <c>CATCH</c> when the status cannot be loaded, as in 0.0.x.</summary>
    public bool IsScoreboardAvailable => Blocking.Wait(IsScoreboardAvailableCoreAsync(CancellationToken.None));

    public Task<bool> GetIsScoreboardAvailableAsync(CancellationToken cancellationToken = default) =>
        IsScoreboardAvailableCoreAsync(cancellationToken).AsTask();

    public IScoreboard? Scoreboard => Blocking.Wait(ScoreboardCoreAsync(CancellationToken.None));

    public Task<IScoreboard?> GetScoreboardAsync(CancellationToken cancellationToken = default) =>
        ScoreboardCoreAsync(cancellationToken).AsTask();

    /// <summary>
    /// The feed's as soon as a message carries it, so a settlement right after the match closed
    /// reads it; the summary's once the feed is quiet, which is how a retracted winner goes.
    /// </summary>
    public URN? WinnerId => Blocking.Wait(WinnerIdCoreAsync(CancellationToken.None));

    public Task<URN?> GetWinnerIdAsync(CancellationToken cancellationToken = default) =>
        WinnerIdCoreAsync(cancellationToken).AsTask();

    public EventStatus Status => Blocking.Wait(StatusCoreAsync(CancellationToken.None));

    public Task<EventStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        StatusCoreAsync(cancellationToken).AsTask();

    /// <summary>Always empty, as in 0.0.x: nothing sends properties.</summary>
    public IReadOnlyDictionary<string, object> Properties =>
        Blocking.Wait(PropertiesCoreAsync(CancellationToken.None));

    public Task<IReadOnlyDictionary<string, object>> GetPropertiesAsync(CancellationToken cancellationToken = default) =>
        PropertiesCoreAsync(cancellationToken).AsTask();

    public override string ToString() => "status of match " + _id;

    private async ValueTask<IEnumerable<IPeriodScore>?> PeriodScoresCoreAsync(CancellationToken cancellation)
    {
        LiveState<URN>.LiveValues? live = await ReadLiveAsync(cancellation).ConfigureAwait(false);
        if (live is null)
        {
            return null;
        }

        IReadOnlyList<IPeriodScore>? periods = live.Get(MatchFields.PeriodScores);
        return periods is null ? new List<IPeriodScore>() : new List<IPeriodScore>(periods);
    }

    private async ValueTask<int?> MatchStatusIdCoreAsync(CancellationToken cancellation)
    {
        LiveState<URN>.LiveValues? live = await ReadLiveAsync(cancellation).ConfigureAwait(false);
        return live?.Get(MatchFields.MatchStatusId);
    }

    private async ValueTask<double?> HomeScoreCoreAsync(CancellationToken cancellation)
    {
        LiveState<URN>.LiveValues? live = await ReadLiveAsync(cancellation).ConfigureAwait(false);
        return live is null ? null : live.Get(MatchFields.HomeScore) ?? 0.0;
    }

    private async ValueTask<double?> AwayScoreCoreAsync(CancellationToken cancellation)
    {
        LiveState<URN>.LiveValues? live = await ReadLiveAsync(cancellation).ConfigureAwait(false);
        return live is null ? null : live.Get(MatchFields.AwayScore) ?? 0.0;
    }

    private async ValueTask<bool> IsScoreboardAvailableCoreAsync(CancellationToken cancellation)
    {
        LiveState<URN>.LiveValues? live = await ReadLiveAsync(cancellation).ConfigureAwait(false);
        return live is not null && live.Get(MatchFields.ScoreboardAvailable) == true;
    }

    private async ValueTask<IScoreboard?> ScoreboardCoreAsync(CancellationToken cancellation)
    {
        LiveState<URN>.LiveValues? live = await ReadLiveAsync(cancellation).ConfigureAwait(false);
        return live?.Get(MatchFields.Scoreboard);
    }

    private async ValueTask<URN?> WinnerIdCoreAsync(CancellationToken cancellation)
    {
        LiveState<URN>.LiveValues? live = await ReadLiveAsync(cancellation).ConfigureAwait(false);
        return live?.Get(MatchFields.WinnerId);
    }

    private async ValueTask<EventStatus> StatusCoreAsync(CancellationToken cancellation)
    {
        LiveState<URN>.LiveValues? live = await ReadLiveAsync(cancellation).ConfigureAwait(false);
        return live?.Get(MatchFields.Status) ?? EventStatus.Unknown;
    }

    private async ValueTask<IReadOnlyDictionary<string, object>> PropertiesCoreAsync(CancellationToken cancellation)
    {
        _ = await ReadLiveAsync(cancellation).ConfigureAwait(false);
        return new Dictionary<string, object>();
    }

    private ValueTask<ILocalizedNamedValue?> MatchStatusCoreAsync(
        IReadOnlyList<CultureInfo> locales,
        CancellationToken cancellation) =>
        _entities.Strategy.ReadAsync(
            () => DescribeCoreAsync(locales, cancellation),
            "match status",
            _id);

    private async ValueTask<ILocalizedNamedValue?> DescribeCoreAsync(
        IReadOnlyList<CultureInfo> locales,
        CancellationToken cancellation)
    {
        LiveState<URN>.LiveValues values = await LiveRawAsync(cancellation).ConfigureAwait(false);
        int? statusId = values.Get(MatchFields.MatchStatusId);
        if (statusId is null)
        {
            return null;
        }

        return await _entities.Statuses.DescribeAsync(statusId.Value, locales, cancellation).ConfigureAwait(false);
    }

    /// <summary>The live state, its summary loaded again when it is out of date.</summary>
    private async ValueTask<LiveState<URN>.LiveValues> LiveRawAsync(CancellationToken cancellation)
    {
        LiveState<URN>.LiveValues? values = await _entities.Matches.LiveAsync(_id, cancellation).ConfigureAwait(false);
        if (values is null)
        {
            throw new ItemNotFoundException(ToString(), Quoted.Short(ToString()) + " not found");
        }

        return values;
    }

    private ValueTask<LiveState<URN>.LiveValues?> ReadLiveAsync(CancellationToken cancellation) =>
        _entities.Strategy.ReadAsync(
            async () => await LiveRawAsync(cancellation).ConfigureAwait(false),
            "match status",
            _id);
}
