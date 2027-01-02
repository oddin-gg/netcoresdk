using System.Globalization;
using Oddin.OddsFeedSdk.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Dispatch.EventArguments;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Messages;
using Oddin.OddsFeedSdk.Managers.Abstractions;
using Oddin.OddsFeedSdk.Sessions.Abstractions;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>The live state a scenario's dispatchers write to: nothing.</summary>
internal sealed class NoCaches : IMessageCaches
{
    public void OddsChange(
        URN matchId,
        long producerId,
        long generatedAt,
        long ageMillis,
        long receivedAt,
        bool mayTakeOver,
        sportEventStatus status)
    {
    }

    public void Replayed(
        URN matchId,
        long producerId,
        long generatedAt,
        long receivedAt,
        sportEventStatus status)
    {
    }

    public void MatchFixtureChange(URN matchId)
    {
    }

    public void TournamentFixtureChange(URN tournamentId)
    {
    }
}

/// <summary>What a scenario's mapper reads of the feed: a producer and an event by id, no names.</summary>
internal sealed class TestDependencies : IMessageDependencies
{
    public IProducer Producer(int id) => new FakeProducer(id);

    public ISportEvent Event(URN id, URN? sport, IEnumerable<CultureInfo> cultures) => new FakeEvent(id);

    public IMarketNames Names(
        int marketId,
        IReadOnlyDictionary<string, string> specifiers,
        ISportEvent sportEvent) => NoNames.Instance;

    private sealed class NoNames : IMarketNames
    {
        internal static readonly NoNames Instance = new();

        public ValueTask<string?> MarketAsync(CultureInfo culture, CancellationToken cancellation) =>
            ValueTask.FromResult<string?>(null);

        public ValueTask<string?> OutcomeAsync(string? id, CultureInfo culture, CancellationToken cancellation) =>
            ValueTask.FromResult<string?>(null);
    }
}

/// <summary>A producer as a scenario's events and messages name it.</summary>
internal sealed class FakeProducer : IProducer
{
    internal FakeProducer(int id) => Id = id;

    public int Id { get; }

    public string Name => "producer";

    public string Description => "producer";

    public long LastMessageTimestamp => 0;

    public bool IsAvailable => true;

    public bool IsDisabled => false;

    public bool IsProducerDown => false;

    public string ApiUrl => "https://api.example.invalid";

    public IEnumerable<ProducerScope> ProducerScopes => [ProducerScope.Live, ProducerScope.Prematch];

    public long LastProcessedMessageGenTimestamp => 0;

    public long ProcessingQueDelay => 0;

    public long TimestampForRecovery => 0;

    public int StatefulRecoveryWindowInMinutes => 4320;

    public IRecoveryInfo? RecoveryInfo => null;
}

/// <summary>A sport event as a scenario's messages name it.</summary>
internal sealed class FakeEvent : ISportEvent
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

/// <summary>The feed a scenario's session names: none of the feed's own calls are made in a scenario.</summary>
internal sealed class NoFeed : IOddsFeed
{
    public IRecoveryManager RecoveryManager => throw new NotSupportedException();

    public IOddsFeedSessionBuilder CreateBuilder() => throw new NotSupportedException();

    public void Open() => throw new NotSupportedException();

    public void Close() => throw new NotSupportedException();

    public void Dispose()
    {
    }

    public event EventHandler<ConnectionExceptionEventArgs>? ConnectionException
    {
        add { }
        remove { }
    }

    public event EventHandler<EventArgs>? Disconnected
    {
        add { }
        remove { }
    }

    public event EventHandler<FeedCloseEventArgs>? Closed
    {
        add { }
        remove { }
    }

    public event EventHandler<EventRecoveryCompletedEventArgs>? EventRecoveryCompleted
    {
        add { }
        remove { }
    }

    public event EventHandler<ProducerStatusChangeEventArgs>? ProducerDown
    {
        add { }
        remove { }
    }

    public event EventHandler<ProducerStatusChangeEventArgs>? ProducerUp
    {
        add { }
        remove { }
    }
}
