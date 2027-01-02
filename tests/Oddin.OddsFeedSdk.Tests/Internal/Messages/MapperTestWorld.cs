using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Messages;
using Oddin.OddsFeedSdk.Internal.Xml;

namespace Oddin.OddsFeedSdk.Tests.Internal.Messages;

internal sealed class MapperClock : TimeProvider
{
    private long _now;

    internal MapperClock(long now) => _now = now;

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(Interlocked.Read(ref _now));

    internal void Set(long now) => Interlocked.Exchange(ref _now, now);
}

internal class FakeEvent : ISportEvent
{
    internal FakeEvent(URN id) => Id = id;

    public URN Id { get; }

    [Obsolete("Do not use this field, it will be removed in future.")]
    public URN? RefId => null;

    public Task<string?> GetNameAsync(CultureInfo culture) => Task.FromResult<string?>(null);

    public Task<URN?> GetSportIdAsync() => Task.FromResult<URN?>(null);

    public Task<ISport?> GetSportAsync() => Task.FromResult<ISport?>(null);

    public Task<DateTime?> GetScheduledTimeAsync() => Task.FromResult<DateTime?>(null);

    public Task<DateTime?> GetScheduledEndTimeAsync() => Task.FromResult<DateTime?>(null);
}

internal sealed class FakeTournament : FakeEvent, ITournament
{
    internal FakeTournament(URN id)
        : base(id)
    {
    }

    public string? IconPath => null;

    public IEnumerable<ICompetitor>? GetCompetitors() => null;

    public DateTime? GetEndDate() => null;

    public DateTime? GetStartDate() => null;

    public int? RiskTier() => null;
}

internal sealed class FakeProducer : IProducer
{
    internal FakeProducer(int id) => Id = id;

    public int Id { get; }

    public string Name => "producer";

    public string Description => "description";

    public long LastMessageTimestamp => 11;

    public bool IsAvailable => true;

    public bool IsDisabled => false;

    public bool IsProducerDown => false;

    public string ApiUrl => "http://api";

    public IEnumerable<ProducerScope> ProducerScopes => [];

    public long LastProcessedMessageGenTimestamp => 12;

    public long ProcessingQueDelay => 13;

    public long TimestampForRecovery => 14;

    public int StatefulRecoveryWindowInMinutes => 15;

    public IRecoveryInfo? RecoveryInfo => null;
}

internal sealed class FakeDependencies : IMessageDependencies
{
    internal Func<int, IProducer> ProducerFactory { get; set; } = id => new FakeProducer(id);

    internal Func<URN, URN?, IEnumerable<CultureInfo>, ISportEvent> EventFactory { get; set; } =
        (id, sport, cultures) => new FakeEvent(id);

    internal Func<int, IReadOnlyDictionary<string, string>, ISportEvent, CultureInfo, string?>? MarketNameHandler { get; set; }

    internal Func<int, IReadOnlyDictionary<string, string>, ISportEvent, string?, CultureInfo, string?>? OutcomeNameHandler { get; set; }

    internal ConcurrentQueue<int> ProducerCalls { get; } = new();

    internal ConcurrentQueue<(URN Id, URN? Sport, IReadOnlyList<CultureInfo> Cultures)> EventCalls { get; } = new();

    internal ConcurrentQueue<(int MarketId, IReadOnlyDictionary<string, string> Specifiers, ISportEvent Event, CultureInfo Culture)> MarketNameCalls { get; } = new();

    internal ConcurrentQueue<(int MarketId, IReadOnlyDictionary<string, string> Specifiers, ISportEvent Event, string? OutcomeId, CultureInfo Culture)> OutcomeNameCalls { get; } = new();

    internal ConcurrentQueue<(int MarketId, IReadOnlyDictionary<string, string> Specifiers, ISportEvent Event, IMarketNames Names)> NamesCalls { get; } = new();

    internal ConcurrentQueue<IMarketNames> NameSources { get; } = new();

    public IProducer Producer(int id)
    {
        ProducerCalls.Enqueue(id);
        return ProducerFactory(id);
    }

    public ISportEvent Event(URN id, URN? sport, IEnumerable<CultureInfo> cultures)
    {
        var list = cultures.ToList();
        EventCalls.Enqueue((id, sport, list));
        return EventFactory(id, sport, list);
    }

    public IMarketNames Names(int marketId, IReadOnlyDictionary<string, string> specifiers, ISportEvent sportEvent)
    {
        var names = new FakeMarketNames(this, marketId, specifiers, sportEvent);
        NamesCalls.Enqueue((marketId, specifiers, sportEvent, names));
        return names;
    }
}

internal sealed class FakeMarketNames : IMarketNames
{
    private readonly FakeDependencies _dependencies;
    private readonly int _marketId;
    private readonly IReadOnlyDictionary<string, string> _specifiers;
    private readonly ISportEvent _sportEvent;

    internal FakeMarketNames(
        FakeDependencies dependencies,
        int marketId,
        IReadOnlyDictionary<string, string> specifiers,
        ISportEvent sportEvent)
    {
        _dependencies = dependencies;
        _marketId = marketId;
        _specifiers = specifiers;
        _sportEvent = sportEvent;
    }

    public ValueTask<string?> MarketAsync(CultureInfo culture, CancellationToken cancellation)
    {
        _dependencies.MarketNameCalls.Enqueue((_marketId, _specifiers, _sportEvent, culture));
        _dependencies.NameSources.Enqueue(this);
        var handler = _dependencies.MarketNameHandler;
        return new ValueTask<string?>(handler is null ? null : handler(_marketId, _specifiers, _sportEvent, culture));
    }

    public ValueTask<string?> OutcomeAsync(string? id, CultureInfo culture, CancellationToken cancellation)
    {
        _dependencies.OutcomeNameCalls.Enqueue((_marketId, _specifiers, _sportEvent, id, culture));
        _dependencies.NameSources.Enqueue(this);
        var handler = _dependencies.OutcomeNameHandler;
        return new ValueTask<string?>(
            handler is null ? null : handler(_marketId, _specifiers, _sportEvent, id, culture));
    }
}

internal sealed class MapperTestWorld
{
    internal const long Created = 1_776_000_000_000;
    internal const long Received = 1_776_000_000_500;
    internal const long Dispatched = 1_776_000_001_000;
    internal const string MatchKey = "hi.-.live.odds_change.5.od:match.198314.-";

    internal FakeDependencies Dependencies { get; } = new();

    internal MapperClock Clock { get; } = new(Dispatched);

    internal MessageMapper Mapper { get; }

    internal MapperTestWorld() => Mapper = new MessageMapper(Dependencies, Clock);

    internal static T Decode<T>(string xml) => (T)FeedDecoder.Decode(Encoding.UTF8.GetBytes(xml));

    internal static RoutingKeyInfo Route(string key) => Routes.Parse(key);

    internal static MessageTimes Times(long created = Created, long? sent = null, long received = Received) =>
        new(created, sent, received);
}
