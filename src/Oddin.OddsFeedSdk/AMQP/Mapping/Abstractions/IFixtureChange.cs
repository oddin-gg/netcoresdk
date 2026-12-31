using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>A fixture change message.</summary>
public interface IFixtureChange<out T> : IEventMessage<T>
    where T : ISportEvent
{
    /// <summary>The kind of the fixture change.</summary>
    FixtureChangeType? ChangeType { get; }

    /// <summary>The feed does not send a start time; the value is always 0. Read the start time from the event.</summary>
    [Obsolete("The feed does not send a start time; the value is always 0. Read the start time from the event.")]
    long StartTime { get; }

    /// <summary>The feed does not send it; always null.</summary>
    long? NextLiveTime { get; }
}
