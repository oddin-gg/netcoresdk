using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Events;
using Oddin.OddsFeedSdk.Internal.Messages;
using Oddin.OddsFeedSdk.Internal.Recovery;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;

namespace Oddin.OddsFeedSdk.Internal.Composition;

/// <summary>
/// What the feed built before its open: the settings, the producers, the shared state and the events
/// dispatcher. The open reads it and owns nothing in it: closing the open never disposes or stops what
/// is here. The logger factory is always the feed's <see cref="Logging.FeedLoggerFactory"/>.
/// </summary>
internal sealed record FeedCore(
    FeedSettings Settings,
    ProducersType Producers,
    ClockOffsets ClockOffsets,
    FixtureChanges FixtureChanges,
    MessageMapper MessageMapper,
    IMessageCaches MessageCaches,
    EventsDispatcher EventsDispatcher,
    IRecoveryRequests RecoveryRequests,
    FeedClock Clock,
    ILoggerFactory LoggerFactory);
