using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Managers.Abstractions;
using ProducersStore = Oddin.OddsFeedSdk.Internal.Producers.Producers;

namespace Oddin.OddsFeedSdk.Managers;

/// <summary>The producers of the feed, as the client holds them.</summary>
internal sealed class ProducerManager : IProducerManager
{
    private readonly ProducersStore _producers;
    private readonly TimeProvider _clock;
    private readonly Dictionary<long, IProducer> _byId;
    private readonly IProducer[] _list;
    private readonly IReadOnlyCollection<IProducer> _readOnly;
    private readonly IProducer _unknown;

    internal ProducerManager(ProducersStore producers, FeedSettings settings, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(producers);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(clock);
        _producers = producers;
        _clock = clock;

        var byId = new Dictionary<long, IProducer>();
        var list = new List<IProducer>();
        foreach (var description in producers.Descriptions)
        {
            var state = producers.GetState(description.Id)
                ?? throw new InvalidOperationException(
                    $"The producer list has no state for producer {description.Id}");
            var producer = new LiveProducer(state, clock);
            byId[description.Id] = producer;
            list.Add(producer);
        }

        _byId = byId;
        _list = list.ToArray();
        _readOnly = _list.ToImmutableArray();
        _unknown = new LiveProducer(UnknownState(settings), clock);
    }

    public IReadOnlyCollection<IProducer> Producers => _readOnly;

    public void DisableProducer(int id) => _producers.DisableProducer(id);

    public IProducer Get(int id)
        => _byId.TryGetValue(id, out var producer) ? producer : _unknown;

    [SuppressMessage("Naming", "CA1716:Identifiers should not match keywords",
        Justification = "The public name from 1.1.39.")]
    public IProducer Get(string? name) => FindKnown(name) ?? _unknown;

    /// <summary>The producer with this id, for the SDK's own dispatchers; the unknown producer when the list does not have it.</summary>
    internal IProducer Get(long id)
        => _byId.TryGetValue(id, out var producer) ? producer : _unknown;

    public bool Exists(int id) => _byId.ContainsKey(id);

    public bool Exists(string? name) => FindKnown(name) is not null;

    public void AddTimestampBeforeDisconnect(int id, DateTime timestamp)
    {
        _producers.ThrowIfOpened();
        if (id <= 0)
        {
            throw new ArgumentException("Producer id must be a positive integer!");
        }

        var now = _clock.GetUtcNow();
        var zone = _clock.LocalTimeZone;
        var instant = AsInstant(timestamp, zone);
        if (instant > now)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timestamp),
                $"The value {timestamp} specifies the time in the future");
        }

        _producers.SetRecoveryStart(
            id,
            instant.ToUnixTimeMilliseconds(),
            SdkDefaults.StatefulRecoveryWindowInMinutes,
            zeroIsFullSnapshot: false,
            (window, at) =>
            {
                var oldest = OldestInKind(timestamp, Oldest(at, window), zone);
                return new ArgumentOutOfRangeException(
                    nameof(timestamp),
                    $"The value {timestamp} specifies the time too far in the past. Timestamp must be greater then {oldest}");
            });
    }

    public void RemoveTimestampBeforeDisconnect(int id)
    {
        _producers.ThrowIfOpened();
        if (id <= 0)
        {
            throw new ArgumentException("Producer id must be a positive integer!");
        }

        _producers.SetProducerRecoveryFromTimestamp(id, 0);
    }

    void IProducerManager.Lock() => _producers.Open();

    [SuppressMessage("Globalization", "CA1309:Use ordinal string comparison",
        Justification = "The 1.1.39 name match uses the invariant culture.")]
    private IProducer? FindKnown(string? name)
    {
        if (name is null)
        {
            return null;
        }

        foreach (var producer in _list)
        {
            if (string.Equals(producer.Name, name, StringComparison.InvariantCultureIgnoreCase))
            {
                return producer;
            }
        }

        return null;
    }

    private static DateTimeOffset AsInstant(DateTime timestamp, TimeZoneInfo zone)
    {
        if (timestamp.Kind == DateTimeKind.Utc)
        {
            return new DateTimeOffset(timestamp, TimeSpan.Zero);
        }

        var wall = DateTime.SpecifyKind(timestamp, DateTimeKind.Unspecified);
        var offset = zone.GetUtcOffset(wall);
        // A local or unspecified time in a repeated hour stands for two instants and one in a
        // skipped hour for none. The earlier instant, with the larger offset, is taken in both
        // cases so that the recovery asks for more and never for less.
        if (zone.IsAmbiguousTime(wall))
        {
            foreach (var candidate in zone.GetAmbiguousTimeOffsets(wall))
            {
                if (candidate > offset)
                {
                    offset = candidate;
                }
            }
        }
        else if (zone.IsInvalidTime(wall))
        {
            var later = zone.GetUtcOffset(wall.AddDays(1));
            if (later > offset)
            {
                offset = later;
            }
        }

        var utcTicks = wall.Ticks - offset.Ticks;
        if (utcTicks < DateTime.MinValue.Ticks)
        {
            return DateTimeOffset.MinValue;
        }

        if (utcTicks > DateTime.MaxValue.Ticks)
        {
            return DateTimeOffset.MaxValue;
        }

        return new DateTimeOffset(wall, offset);
    }

    private static DateTimeOffset Oldest(DateTimeOffset now, int windowMinutes)
    {
        var window = TimeSpan.FromMinutes(windowMinutes);
        if (window >= TimeSpan.Zero && window >= now - DateTimeOffset.MinValue)
        {
            return DateTimeOffset.MinValue;
        }

        if (window < TimeSpan.Zero && -window >= DateTimeOffset.MaxValue - now)
        {
            return DateTimeOffset.MaxValue;
        }

        return now - window;
    }

    private static DateTime OldestInKind(DateTime timestamp, DateTimeOffset oldest, TimeZoneInfo zone)
    {
        if (timestamp.Kind == DateTimeKind.Utc)
        {
            return oldest.UtcDateTime;
        }

        var wall = TimeZoneInfo.ConvertTime(oldest, zone).DateTime;
        return DateTime.SpecifyKind(wall, DateTimeKind.Local);
    }

    private static ProducerStateHolder UnknownState(FeedSettings settings)
    {
        var description = new ProducerDescription(
            SdkDefaults.UnknownProducerId,
            "Unknown",
            "Unknown producer",
            settings.ApiHost,
            true,
            "live|prematch",
            SdkDefaults.StatefulRecoveryWindowInMinutes);
        return new ProducerStateHolder(new ProducerState(
            description,
            ProducersStore.Scopes(description.Scopes),
            false,
            0,
            0,
            0,
            true,
            0,
            0,
            ProducerState.NoResumePoint,
            0,
            false,
            null));
    }
}
