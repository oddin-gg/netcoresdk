using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Events;
using Oddin.OddsFeedSdk.Internal.Messages;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;

namespace Oddin.OddsFeedSdk.Internal.Dispatch;

/// <summary>What every session dispatcher of a feed shares: one of each per feed.</summary>
/// <param name="Messages">Builds the messages the client gets.</param>
/// <param name="Caches">Where the feed's live status of a match is written, and a fixture change invalidates the match and its fixture or the tournament.</param>
/// <param name="Producers">Which producers the feed knows and the client takes messages from.</param>
/// <param name="FixtureChanges">The fixture changes delivered, so each reaches the client once.</param>
/// <param name="Offsets">The producers' clock offsets, which the alive dispatcher measures.</param>
/// <param name="Events">Where a failure is reported, to the client's callback-failure event.</param>
/// <param name="Clock">The feed's clock, which a message's take time is read by, wall and monotonic.</param>
/// <param name="MaxMessageSize">The longest body the decoder takes.</param>
internal sealed record Pipeline(
    MessageMapper Messages,
    IMessageCaches Caches,
    ProducersType Producers,
    FixtureChanges FixtureChanges,
    ClockOffsets Offsets,
    EventsDispatcher Events,
    FeedClock Clock,
    int MaxMessageSize);
