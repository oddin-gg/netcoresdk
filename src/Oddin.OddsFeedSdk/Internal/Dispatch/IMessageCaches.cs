using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Internal.Dispatch;

/// <summary>
/// What a session's dispatcher writes to the feed's live state before a message's callback reads it:
/// one method per write of the Java dispatcher. <c>receivedAt</c> is the monotonic reading of the
/// delivery's receipt.
/// </summary>
internal interface IMessageCaches
{
    /// <summary>An odds change's match status, by the producer's clock and age.</summary>
    void OddsChange(
        URN matchId,
        long producerId,
        long generatedAt,
        long ageMillis,
        long receivedAt,
        bool mayTakeOver,
        sportEventStatus status);

    /// <summary>A replayed odds change's match status, old by design.</summary>
    void Replayed(
        URN matchId,
        long producerId,
        long generatedAt,
        long receivedAt,
        sportEventStatus status);

    /// <summary>A fixture change of a match invalidates the match and its fixture.</summary>
    void MatchFixtureChange(URN matchId);

    /// <summary>A fixture change of a tournament invalidates the tournament.</summary>
    void TournamentFixtureChange(URN tournamentId);
}
