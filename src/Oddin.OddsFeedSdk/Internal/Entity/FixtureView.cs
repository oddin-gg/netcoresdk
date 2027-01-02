using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Getters;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>
/// A match's fixture as the client holds it, loaded once in the default locale as 0.0.x loaded it.
/// A fixture without extra info or TV channels has none, as in 0.0.x, rather than null.
/// </summary>
internal sealed class FixtureView : IFixture, IAsyncFixture
{
    private readonly Entities _entities;
    private readonly URN _id;

    internal FixtureView(Entities entities, URN id)
    {
        _entities = entities;
        _id = id;
    }

    public URN Id => _id;

    public DateTime? StartTime => Blocking.Wait(StartTimeCoreAsync(CancellationToken.None));

    public Task<DateTime?> GetStartTimeAsync(CancellationToken cancellationToken = default) =>
        StartTimeCoreAsync(cancellationToken).AsTask();

    public IReadOnlyDictionary<string, string> ExtraInfo => Blocking.Wait(ExtraInfoCoreAsync(CancellationToken.None));

    public Task<IReadOnlyDictionary<string, string>> GetExtraInfoAsync(CancellationToken cancellationToken = default) =>
        ExtraInfoCoreAsync(cancellationToken).AsTask();

    public IEnumerable<ITvChannel>? TvChannels => Blocking.Wait(TvChannelsCoreAsync(CancellationToken.None));

    public Task<IEnumerable<ITvChannel>?> GetTvChannelsAsync(CancellationToken cancellationToken = default) =>
        TvChannelsCoreAsync(cancellationToken).AsTask();

    public override string ToString() => "fixture of match " + _id;

    private async ValueTask<DateTime?> StartTimeCoreAsync(CancellationToken cancellation)
    {
        Entry? entry = await ReadFixtureAsync(cancellation).ConfigureAwait(false);
        return entry?.Get(MatchFields.StartTime, null);
    }

    private async ValueTask<IReadOnlyDictionary<string, string>> ExtraInfoCoreAsync(CancellationToken cancellation)
    {
        Entry? entry = await ReadFixtureAsync(cancellation).ConfigureAwait(false);
        IReadOnlyDictionary<string, string>? info = entry?.Get(MatchFields.FixtureExtraInfo, null);
        return info is null ? new Dictionary<string, string>() : new Dictionary<string, string>(info);
    }

    private async ValueTask<IEnumerable<ITvChannel>?> TvChannelsCoreAsync(CancellationToken cancellation)
    {
        Entry? entry = await ReadFixtureAsync(cancellation).ConfigureAwait(false);
        if (entry is null)
        {
            return null;
        }

        IReadOnlyList<ITvChannel>? channels = entry.Get(MatchFields.TvChannels, null);
        return channels is null ? new List<ITvChannel>() : new List<ITvChannel>(channels);
    }

    private ValueTask<Entry?> ReadFixtureAsync(CancellationToken cancellation) =>
        _entities.Strategy.ReadAsync(
            async () => await FixtureAsync(cancellation).ConfigureAwait(false),
            "fixture",
            _id);

    private async ValueTask<Entry> FixtureAsync(CancellationToken cancellation)
    {
        Entry entry = await _entities.Matches.FixtureAsync(_id, cancellation).ConfigureAwait(false);
        return Entities.Found(entry, MatchFields.Fixture, _entities.Matches.DefaultLocale, this);
    }
}
