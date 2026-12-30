using System.Collections.Immutable;
using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.Managers.Recovery;

namespace Oddin.OddsFeedSdk.Internal.Producers;

/// <summary>
/// The producers of the producer list, and the state the feed keeps for each. The list is fixed at
/// startup; the state of each producer changes by whole records.
/// </summary>
internal sealed class Producers
{
    /// <summary>Hears of a change of a producer's enabled state.</summary>
    internal delegate Action StateListener(long producerId, bool enabled);

    private readonly Dictionary<long, Entry> _producers;
    private readonly TimeProvider _clock;
    internal StateListener _stateListener = (_, _) => () => { };

    /// <summary>With the clock the producers' delays and the recovery window are read by.</summary>
    internal Producers(IEnumerable<ProducerDescription> list, TimeProvider clock)
    {
        _clock = clock;
        var byId = new Dictionary<long, Entry>();
        foreach (var producer in list)
        {
            Required(producer.Name, producer, "name");
            Required(producer.Description, producer, "description");
            Required(producer.ApiUrl, producer, "api_url");
            var scope = Required(producer.Scopes, producer, "scope");
            byId[producer.Id] = new Entry(producer, Scopes(scope));
        }

        _producers = byId;
    }

    /// <summary>An attribute the schema requires; without it the list fails the startup.</summary>
    private static string Required(string? value, ProducerDescription producer, string attribute)
    {
        if (value is null)
        {
            throw new InvalidOperationException(string.Create(
                CultureInfo.InvariantCulture,
                $"Failed to init odds feed: the producer list answered producer {producer.Id} without {attribute}"));
        }

        return value;
    }

    /// <summary>The scopes in the list's <c>prematch|live</c>.</summary>
    internal static ImmutableHashSet<ProducerScope> Scopes(string? listed)
    {
        var scopes = ImmutableHashSet.CreateBuilder<ProducerScope>();
        if (listed is not null)
        {
            foreach (var scope in listed.Split('|'))
            {
                switch (scope.Trim().ToLowerInvariant())
                {
                    case "prematch":
                        scopes.Add(ProducerScope.Prematch);
                        break;
                    case "live":
                        scopes.Add(ProducerScope.Live);
                        break;
                    default:
                        break;
                }
            }
        }

        return scopes.ToImmutable();
    }

    /// <summary>Every producer of the list, in its order; a new map each time.</summary>
    internal Dictionary<long, ProducerView> GetAvailableProducers()
    {
        var all = new Dictionary<long, ProducerView>();
        foreach (var (id, entry) in _producers)
        {
            all[id] = new ProducerView(entry.Description, entry.Scopes, _clock);
        }

        return all;
    }

    /// <summary>The producers the list has as active.</summary>
    internal Dictionary<long, ProducerView> GetActiveProducers()
    {
        var active = new Dictionary<long, ProducerView>();
        foreach (var (id, entry) in _producers)
        {
            if (entry.Description.Active)
            {
                active[id] = new ProducerView(entry.Description, entry.Scopes, _clock);
            }
        }

        return active;
    }

    /// <summary>The producers the list has as active that serve the scope, in its order; a new map each time.</summary>
    internal Dictionary<long, ProducerView> GetActiveProducersInScope(ProducerScope scope)
    {
        var inScope = new Dictionary<long, ProducerView>();
        foreach (var (id, entry) in _producers)
        {
            if (entry.Description.Active && entry.Scopes.Contains(scope))
            {
                inScope[id] = new ProducerView(entry.Description, entry.Scopes, _clock);
            }
        }

        return inScope;
    }

    /// <summary>As the recovery last told it; a new message each time, with the producer as it is now.</summary>
    internal ProducerStatus? GetProducerStatus(long id) => throw new NotImplementedException();

    /// <summary>The status the recovery tells the client of the producer, as it tells it.</summary>
    internal void StatusTold(long id, bool down, bool delayed, ProducerStatusReason reason, long at)
        => throw new NotImplementedException();

    /// <summary>The producer, or null when the list does not have it.</summary>
    internal ProducerView? GetProducer(long id)
        => _producers.TryGetValue(id, out var entry)
            ? new ProducerView(entry.Description, entry.Scopes, _clock)
            : null;

    /// <summary>Enables or disables the producer.</summary>
    internal void SetProducerState(long id, bool enabled) => throw new NotImplementedException();

    /// <summary>Who hears of each change of a producer's enabled state from now on, in place of whoever did.</summary>
    internal void Listen(StateListener listener)
    {
        _stateListener = listener;
    }

    /// <summary>The producer's enable epoch.</summary>
    internal long EnableEpoch(long id) => throw new NotImplementedException();

    /// <summary>How many times any producer has been enabled or disabled.</summary>
    internal long StateChanges() => throw new NotImplementedException();

    /// <summary>The producer's enable epoch as of an earlier reading of <see cref="StateChanges"/>.</summary>
    internal long EnableEpochAt(long id, long stateChanges) => throw new NotImplementedException();

    /// <summary>Whether the producer may have been enabled when <see cref="StateChanges"/> was <paramref name="epoch"/>.</summary>
    internal bool MayHaveBeenEnabledAt(long id, long epoch) => throw new NotImplementedException();

    /// <summary>Whether the producer was enabled in <paramref name="epoch"/>.</summary>
    internal bool EnabledIn(long id, long epoch) => throw new NotImplementedException();

    /// <summary>Whether the producer is enabled with <paramref name="epoch"/> its enable epoch still.</summary>
    internal bool EnabledStillIn(long id, long epoch) => throw new NotImplementedException();

    /// <summary>Whether something that arrived in <paramref name="epoch"/> came after a change later than <paramref name="heard"/>.</summary>
    internal bool ArrivedAfterUnheardChange(long id, long epoch, long heard) => throw new NotImplementedException();

    /// <summary>Where recovery of this producer starts, epoch millis, 0 for a full snapshot.</summary>
    internal void SetProducerRecoveryFromTimestamp(long producerId, long timestamp)
        => throw new NotImplementedException();

    /// <summary>The feed has begun to open, and reads the recovery starts.</summary>
    internal void Opened() => throw new NotImplementedException();

    /// <summary>Where the client asked recovery of the producer to start, epoch millis, 0 for a full snapshot.</summary>
    internal long RecoveryFrom(long id) => throw new NotImplementedException();

    /// <summary>Whether the client's recovery start was refused as too old for the producer's stateful recovery window.</summary>
    internal bool FullSnapshotAtStart(long id) => throw new NotImplementedException();

    /// <summary>The producer's first recovery delivered the full snapshot it owed at start.</summary>
    internal void ClearFullSnapshotAtStart(long id) => throw new NotImplementedException();

    internal bool IsProducerEnabled(long id) => throw new NotImplementedException();

    internal bool IsProducerDown(long id) => throw new NotImplementedException();

    /// <summary>Whether the producer list has this producer.</summary>
    internal bool IsKnown(long id) => _producers.ContainsKey(id);

    internal void SetDown(long id, bool down) => throw new NotImplementedException();

    /// <summary>When the last message from the producer arrived, epoch millis.</summary>
    internal void SetLastMessageTimestamp(long id, long timestamp) => throw new NotImplementedException();

    internal void SetLastProcessedMessageGenTimestamp(long id, long timestamp) => throw new NotImplementedException();

    /// <summary>Where a recovery of the producer would have to start now for no session to miss anything.</summary>
    internal void SetResumePoint(long id, long timestamp) => throw new NotImplementedException();

    internal void SetRecoveryInfo(long id, Recovery recovery) => throw new NotImplementedException();

    private sealed record Entry(ProducerDescription Description, ImmutableHashSet<ProducerScope> Scopes);
}
