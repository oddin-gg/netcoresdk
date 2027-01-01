using System.Net;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Exceptions;

namespace Oddin.OddsFeedSdk.Managers.Abstractions;

/// <summary>
/// Recovery of one event's messages, on request.
/// <para>The result of both methods follows this table:</para>
/// <list type="table">
/// <listheader>
/// <term>What happened</term>
/// <description>CATCH</description>
/// <description>THROW</description>
/// </listheader>
/// <item>
/// <term>The API answered, whatever the status</term>
/// <description>that status</description>
/// <description>that status</description>
/// </item>
/// <item>
/// <term>A marker came before the API's answer</term>
/// <description>202 Accepted</description>
/// <description>202 Accepted</description>
/// </item>
/// <item>
/// <term>The SDK refused it: the feed is not open, the recovery actor is closed, the connection is not up, the
/// producer is unknown, no session can receive the event, too many event recoveries are in flight, too many
/// completions wait to be told, the recovery actor's queue is full, or the ask waited for a session's channel
/// longer than the maximum recovery time</term>
/// <description>503 ServiceUnavailable, the reason logged</description>
/// <description>503 ServiceUnavailable, the reason logged</description>
/// </item>
/// <item>
/// <term>The request was made and failed without an HTTP answer</term>
/// <description>500 InternalServerError, the reason logged</description>
/// <description><see cref="CommunicationException"/> with the reason</description>
/// </item>
/// <item>
/// <term>The caller's wait ended</term>
/// <description>500 InternalServerError, the reason logged</description>
/// <description><see cref="CommunicationException"/> with the reason</description>
/// </item>
/// </list>
/// </summary>
public interface IRecoveryManager
{
    /// <summary>Asks for one event's odds messages again; see <see cref="IRecoveryManager"/> for the result.</summary>
    /// <param name="producer">The producer of the event.</param>
    /// <param name="eventId">The event whose messages to recover.</param>
    /// <returns>The HTTP status the call ended with.</returns>
    HttpStatusCode InitiateEventOddsMessagesRecovery(IProducer producer, URN eventId);

    /// <summary>Asks for one event's stateful messages again; see <see cref="IRecoveryManager"/> for the result.</summary>
    /// <param name="producer">The producer of the event.</param>
    /// <param name="eventId">The event whose messages to recover.</param>
    /// <returns>The HTTP status the call ended with.</returns>
    HttpStatusCode InitiateEventStatefulMessagesRecovery(IProducer producer, URN eventId);
}
