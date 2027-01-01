using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Sessions;

/// <summary>
///     Sets what types of messages will be provided by the feed
/// </summary>
public class MessageInterest
{
    /// <summary>All messages of every producer.</summary>
    public static readonly MessageInterest AllMessages = new("all", MessageInterestType.All, "*.*.*.*.*.*.*");

    /// <summary>Live messages only.</summary>
    public static readonly MessageInterest LiveMessagesOnly = new("live", MessageInterestType.Live, "*.*.live.*.*.*.*");

    /// <summary>Prematch messages only.</summary>
    public static readonly MessageInterest PrematchMessagesOnly =
        new("prematch", MessageInterestType.Prematch, "*.pre.*.*.*.*.*");

    /// <summary>High priority messages only.</summary>
    public static readonly MessageInterest HighPriorityMessages =
        new("high_priority", MessageInterestType.HighPriority, "hi.*.*.*.*.*.*");

    /// <summary>Low priority messages only.</summary>
    public static readonly MessageInterest LowPriorityMessages =
        new("low_priority", MessageInterestType.LowPriority, "lo.*.*.*.*.*.*");

    /// <summary>System alive messages only.</summary>
    public static readonly MessageInterest SystemAliveOnlyMessages =
        new("system_alive", MessageInterestType.SystemAlive, "-.-.-.alive.#");

    private MessageInterest(string name, MessageInterestType messageInterestType, string routingKey)
        : this(name, messageInterestType, new List<string> { routingKey }, Array.Empty<URN>())
    {
    }

    private MessageInterest(
        string name,
        MessageInterestType messageInterestType,
        IEnumerable<string> routingKeys,
        IReadOnlyList<URN> events)
    {
        Name = name;
        MessageInterestType = messageInterestType;
        RoutingKeys = routingKeys.ToList().AsReadOnly();
        Events = events;
    }

    /// <summary>The name of the interest.</summary>
    public string Name { get; }

    internal MessageInterestType MessageInterestType { get; }

    /// <summary>The routing keys that select this interest's messages.</summary>
    public IReadOnlyCollection<string> RoutingKeys { get; }

    /// <summary>The distinct events of a specified-matches interest, in the order given; empty for any other.</summary>
    internal IReadOnlyList<URN> Events { get; }

    /// <summary>An interest that takes only messages of the given events.</summary>
    /// <exception cref="ArgumentNullException">When <paramref name="eventIds"/> is null.</exception>
    /// <exception cref="ArgumentException">When <paramref name="eventIds"/> is empty.</exception>
    public static MessageInterest SpecificEventsOnly(IEnumerable<URN> eventIds)
    {
        ArgumentNullException.ThrowIfNull(eventIds);

        // read once: the caller may give a sequence that cannot be read again
        var distinct = eventIds.Distinct().ToList();
        if (distinct.Count == 0)
            throw new ArgumentException($"{nameof(eventIds)} argument cannot be empty!");

        return new MessageInterest("specific_events", MessageInterestType.SpecificEvents,
            BuildRoutingKeysFromEvents(distinct), distinct.AsReadOnly());
    }

    private static IEnumerable<string> BuildRoutingKeysFromEvents(IEnumerable<URN> eventIds)
        => eventIds.Select(eid => $"#.{eid.Prefix}:{eid.Type}.{eid.Id}");

    private bool Equals(MessageInterest other) => MessageInterestType == other.MessageInterestType;

    /// <inheritdoc />
    public override bool Equals(object? obj)
    {
        if (ReferenceEquals(null, obj)) return false;
        if (ReferenceEquals(this, obj)) return true;
        return obj.GetType() == GetType() && Equals((MessageInterest)obj);
    }

    /// <inheritdoc />
    public override int GetHashCode() => (int)MessageInterestType;

    internal bool IsProducerInScope(IReadOnlyCollection<ProducerScope> producerScopes)
    {
        if (MessageInterestType == LiveMessagesOnly.MessageInterestType)
        {
            return producerScopes.Contains(ProducerScope.Live);
        }

        if (MessageInterestType == PrematchMessagesOnly.MessageInterestType)
        {
            return producerScopes.Contains(ProducerScope.Prematch);
        }

        return true;
    }
}
