using Oddin.OddsFeedSdk.Abstractions;
using Oddin.OddsFeedSdk.AMQP.EventArguments;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Dispatch.Abstractions;

namespace Oddin.OddsFeedSdk.Sessions.Abstractions;

/// <summary>A session of a feed: what its builder built, with the feed's messages it takes.</summary>
public interface IOddsFeedSession : IEntityDispatcher<ISportEvent>
{
    /// <summary>The feed the session belongs to.</summary>
    IOddsFeed Feed { get; }

    /// <summary>The name of the session's message interest.</summary>
    string Name { get; }

    /// <summary>A raw message as it arrived, before it was parsed.</summary>
    event EventHandler<RawMessageEventArgs>? OnRawFeedMessageReceived;

    /// <summary>A message that could not be parsed.</summary>
    event EventHandler<UnparsableMessageEventArgs>? OnUnparsableMessageReceived;
}
