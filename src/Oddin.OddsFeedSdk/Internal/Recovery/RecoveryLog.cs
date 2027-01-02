using System.Text;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>
/// The recovery machine's log lines, with the Java SDK's text and level. The lines about the hold after
/// refused credentials do not exist in the Java SDK.
/// </summary>
internal sealed partial class RecoveryLog
{
    private readonly ILogger _logger;

    internal RecoveryLog(ILogger logger) => _logger = logger;

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Session {Session} opened twice; the second is ignored")]
    internal partial void SessionOpenedTwice(int session);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "Snapshot complete of producer {ProducerId} for request {RequestId}, which is not in flight")]
    internal partial void UnknownSnapshotComplete(long producerId, long requestId);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "Request {RequestId} answered after a snapshot complete of it")]
    internal partial void AnsweredAfterSnapshotComplete(long requestId);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "Request {RequestId} answered after it was given up")]
    internal partial void AnsweredAfterGivenUp(long requestId);

    [LoggerMessage(EventId = 5, Level = LogLevel.Information, Message = "Recovery {RequestId} of producer {ProducerId} {Start}")]
    internal partial void Requested(long requestId, long producerId, string start);

    [LoggerMessage(EventId = 7, Level = LogLevel.Warning, Message = "Recovery {RequestId} of producer {ProducerId} failed, {Reason}; asked for again in {Millis} ms")]
    internal partial void FailedWarn(long requestId, long producerId, string reason, long millis);

    [LoggerMessage(EventId = 8, Level = LogLevel.Debug, Message = "Recovery {RequestId} of producer {ProducerId} failed, {Reason}; asked for again in {Millis} ms")]
    internal partial void FailedDebug(long requestId, long producerId, string reason, long millis);

    [LoggerMessage(EventId = 9, Level = LogLevel.Information, Message = "Recovery {RequestId} of producer {ProducerId} given up: {Reason}")]
    internal partial void GivenUp(long requestId, long producerId, string reason);

    [LoggerMessage(EventId = 15, Level = LogLevel.Information, Message = "Recovery of producer {ProducerId} re-armed after the cool-down")]
    internal partial void ReArmedAfterCooldown(long producerId);

    [LoggerMessage(EventId = 16, Level = LogLevel.Warning, Message = "Recovery {RequestId} of producer {ProducerId} failed, {Reason}; {Failures} in a row, so the producer stays down for {Cooldown}")]
    internal partial void FailedCapSpent(long requestId, long producerId, string reason, int failures, string cooldown);

    [LoggerMessage(EventId = 17, Level = LogLevel.Warning, Message = "Recovery {RequestId} of producer {ProducerId} failed, {Reason}")]
    internal partial void FailedRefusedWarn(long requestId, long producerId, string reason);

    [LoggerMessage(EventId = 18, Level = LogLevel.Debug, Message = "Recovery {RequestId} of producer {ProducerId} failed, {Reason}")]
    internal partial void FailedRefusedDebug(long requestId, long producerId, string reason);

    [LoggerMessage(EventId = 19, Level = LogLevel.Debug, Message = "The credentials were refused for recovery {RequestId} of producer {ProducerId}: no other request until a call to the API succeeds")]
    internal partial void CredentialsRefusedHolds(long requestId, long producerId);

    [LoggerMessage(EventId = 20, Level = LogLevel.Warning, Message = "Recovery {RequestId} of producer {ProducerId}: the gap began at {GapStart}, before the producer's stateful recovery window of {WindowMinutes} minutes; asking from {After}, so {Dropped} of what the producer sent cannot be recovered")]
    internal partial void ClampedWarn(long requestId, long producerId, string gapStart, long windowMinutes, string after, string dropped);

    [LoggerMessage(EventId = 21, Level = LogLevel.Debug, Message = "Recovery {RequestId} of producer {ProducerId}: the gap began at {GapStart}, before the producer's stateful recovery window of {WindowMinutes} minutes; asking from {After}, so {Dropped} of what the producer sent cannot be recovered")]
    internal partial void ClampedDebug(long requestId, long producerId, string gapStart, long windowMinutes, string after, string dropped);

    [LoggerMessage(EventId = 22, Level = LogLevel.Debug, Message = "Producer {ProducerId} enabled again with its own gap open: it stays down for {Cause}")]
    private static partial void LogEnabledAgainWithOwnGap(ILogger logger, long producerId, string cause);

    internal void EnabledAgainWithOwnGap(long producerId, StatusCause cause)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            string name = JavaName(cause);
            LogEnabledAgainWithOwnGap(_logger, producerId, name);
        }
    }

    [LoggerMessage(EventId = 23, Level = LogLevel.Information, Message = "Producer {ProducerId}: a session is on time again; it asks for what it may have missed while it was late")]
    internal partial void OnTimeAgain(long producerId);

    [LoggerMessage(EventId = 12, Level = LogLevel.Warning, Message = "A fact about producer {ProducerId}, which the producer list does not have, is ignored, {Unknown} so far")]
    internal partial void UnknownProducer(long producerId, long unknown);

    [LoggerMessage(EventId = 13, Level = LogLevel.Information, Message = "Recovery {RequestId} of producer {ProducerId} ended, for {Causes}: every session it waited for discarded what it sent while the producer was disabled")]
    private static partial void LogEndedNotDelivered(ILogger logger, long requestId, long producerId, string causes);

    [LoggerMessage(EventId = 14, Level = LogLevel.Information, Message = "Recovery {RequestId} of producer {ProducerId} did not reach session {Session}: the producer was disabled while it arrived; asked for again once it is enabled")]
    private static partial void LogTakenOutOfRecovery(ILogger logger, long requestId, long producerId, int session);

    internal void Completed(long requestId, long producerId, long millis, SortedSet<StatusCause> causes)
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            string text = CausesText(causes);
            LogCompleted(_logger, requestId, producerId, millis, text);
        }
    }

    internal void EndedNotDelivered(long requestId, long producerId, SortedSet<StatusCause> causes)
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            string text = CausesText(causes);
            LogEndedNotDelivered(_logger, requestId, producerId, text);
        }
    }

    internal void TakenOutOfRecovery(long requestId, long producerId, int session)
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            LogTakenOutOfRecovery(_logger, requestId, producerId, session);
        }
    }

    internal void ProducerDown(long producerId, StatusCause cause)
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            string description = cause.Description();
            LogProducerDown(_logger, producerId, description);
        }
    }

    internal void ProducerUp(long producerId, StatusCause cause)
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            string description = cause.Description();
            LogProducerUp(_logger, producerId, description);
        }
    }

    [LoggerMessage(EventId = 6, Level = LogLevel.Information, Message = "Recovery {RequestId} of producer {ProducerId} completed in {Millis} ms, for {Causes}")]
    private static partial void LogCompleted(ILogger logger, long requestId, long producerId, long millis, string causes);

    [LoggerMessage(EventId = 10, Level = LogLevel.Information, Message = "Producer {ProducerId} down: {Description}")]
    private static partial void LogProducerDown(ILogger logger, long producerId, string description);

    [LoggerMessage(EventId = 11, Level = LogLevel.Information, Message = "Producer {ProducerId} up: {Description}")]
    private static partial void LogProducerUp(ILogger logger, long producerId, string description);

    [LoggerMessage(EventId = 24, Level = LogLevel.Warning, Message = "Session {Session} is {Age} ms behind producer {ProducerId}, with the safety net's {Resets} resets spent: it lags")]
    internal partial void SessionLagging(int session, long age, long producerId, int resets);

    [LoggerMessage(EventId = 25, Level = LogLevel.Warning, Message = "Session {Session} is {Age} ms behind producer {ProducerId}: the safety net asks for recoveries before it resets")]
    internal partial void SafetyNetAsks(int session, long age, long producerId);

    [LoggerMessage(EventId = 26, Level = LogLevel.Warning, Message = "The safety net did not reset session {Session}: producer {ProducerId} was disabled since the net asked for its recovery")]
    internal partial void SafetyNetResetNotMadeDisabled(int session, long producerId);

    [LoggerMessage(EventId = 27, Level = LogLevel.Warning, Message = "Session {Session} is {Age} ms behind producer {StaleProducer}, and its messages of producer {ProducerId} reach back beyond the producer's stateful recovery window of {WindowMinutes} minutes: a reset would drop what no recovery repeats, so it lags")]
    internal partial void SessionLaggingBeyondWindow(int session, long age, long staleProducer, long producerId, long windowMinutes);

    [LoggerMessage(EventId = 28, Level = LogLevel.Warning, Message = "The safety net did not reset session {Session}: {Explanation}")]
    internal partial void SafetyNetResetNotMade(int session, string explanation);

    [LoggerMessage(EventId = 29, Level = LogLevel.Warning, Message = "The safety net resets session {Session}, {Age} ms behind producer {ProducerId}")]
    internal partial void SafetyNetResets(int session, long age, long producerId);

    [LoggerMessage(EventId = 30, Level = LogLevel.Warning, Message = "The safety net's reset of session {Session} was not made")]
    internal partial void SafetyNetResetNotMadeReport(int session);

    [LoggerMessage(EventId = 31, Level = LogLevel.Information, Message = "Session {Session} caught up")]
    internal partial void SessionCaughtUp(int session);

    [LoggerMessage(EventId = 32, Level = LogLevel.Warning, Message = "The safety net did not reset session {Session}: recovery {RequestId} of producer {ProducerId} failed, {Reason}")]
    internal partial void SafetyNetResetNotMadeFailure(int session, long requestId, long producerId, string reason);

    [LoggerMessage(EventId = 33, Level = LogLevel.Warning, Message = "More than {EndedKept} event recoveries ended within {Retention}: the oldest status is forgotten early, {Dropped} so far")]
    internal partial void EventStatusesDropped(int endedKept, string retention, long dropped);

    [LoggerMessage(EventId = 34, Level = LogLevel.Debug, Message = "Event recovery of {EventId} not asked for: its caller stopped waiting")]
    internal partial void EventCallerGone(URN eventId);

    [LoggerMessage(EventId = 35, Level = LogLevel.Debug, Message = "Event recovery of {EventId} not accepted: the connection is not up")]
    internal partial void EventNotConnected(URN eventId);

    [LoggerMessage(EventId = 36, Level = LogLevel.Warning, Message = "Event recovery of {EventId} not asked for: no session can receive it: none receives producer {ProducerId} or every one that does is of specified matches only, without that event, {Refusals} refused so far")]
    internal partial void EventNoReceiverWarn(URN eventId, long producerId, long refusals);

    [LoggerMessage(EventId = 37, Level = LogLevel.Debug, Message = "Event recovery of {EventId} not asked for: no session receives it")]
    internal partial void EventNoReceiverDebug(URN eventId);

    [LoggerMessage(EventId = 38, Level = LogLevel.Debug, Message = "Event recovery of {EventId} not accepted: {InFlight} in flight for producer {ProducerId}")]
    internal partial void EventTooManyInFlight(URN eventId, long inFlight, long producerId);

    [LoggerMessage(EventId = 39, Level = LogLevel.Warning, Message = "Event recovery of {EventId} not accepted: {Pending} completions are waiting to be told, {Refusals} refused so far")]
    internal partial void EventCompletionsWarn(URN eventId, long pending, long refusals);

    [LoggerMessage(EventId = 40, Level = LogLevel.Debug, Message = "Event recovery of {EventId} not accepted: {Pending} completions are waiting to be told")]
    internal partial void EventCompletionsDebug(URN eventId, long pending);

    [LoggerMessage(EventId = 41, Level = LogLevel.Debug, Message = "Event recovery of {EventId} waits for a session's channel")]
    internal partial void EventWaitsForChannel(URN eventId);

    [LoggerMessage(EventId = 42, Level = LogLevel.Warning, Message = "Event recovery request {RequestId} not accepted: {Message}, {Refusals} so far")]
    internal partial void EventNotAcceptedWarn(long requestId, string message, long refusals);

    [LoggerMessage(EventId = 43, Level = LogLevel.Debug, Message = "Event recovery request {RequestId} not accepted: {Message}")]
    internal partial void EventNotAcceptedDebug(long requestId, string message);

    [LoggerMessage(EventId = 44, Level = LogLevel.Information, Message = "Event recovery {RequestId} of {EventId} completed")]
    internal partial void EventCompleted(long requestId, URN eventId);

    [LoggerMessage(EventId = 45, Level = LogLevel.Information, Message = "Event recovery {RequestId} of {EventId} ended, not completed: {Reason}")]
    internal partial void EventEndedNotCompleted(long requestId, URN eventId, string reason);

    [LoggerMessage(EventId = 46, Level = LogLevel.Debug, Message = "Event recovery {RequestId} of {EventId} given up: its snapshot went with a lost queue")]
    internal partial void EventGivenUp(long requestId, URN eventId);

    [LoggerMessage(EventId = 47, Level = LogLevel.Debug, Message = "Event recovery {RequestId} of {EventId}: {Why}")]
    internal partial void EventTimedOut(long requestId, URN eventId, string why);

    [LoggerMessage(EventId = 48, Level = LogLevel.Warning, Message = "Event recovery of {EventId} waited for a reset longer than {Limit}, {Expired} so far")]
    internal partial void EventDeferredExpiredWarn(URN eventId, string limit, long expired);

    [LoggerMessage(EventId = 49, Level = LogLevel.Debug, Message = "Event recovery of {EventId} waited for a reset longer than {Limit}")]
    internal partial void EventDeferredExpiredDebug(URN eventId, string limit);

    [LoggerMessage(EventId = 50, Level = LogLevel.Debug, Message = "Snapshot complete of producer {ProducerId} for request {RequestId} ignored: the feed is closing")]
    internal partial void SnapshotCompleteAtClose(long producerId, long requestId);

    [LoggerMessage(EventId = 51, Level = LogLevel.Information, Message = "Recovery {RequestId} of producer {ProducerId} was discarded as the feed closed: the producer resumes from {From}")]
    internal partial void DiscardedAtClose(long requestId, long producerId, string from);

    [LoggerMessage(EventId = 52, Level = LogLevel.Debug, Message = "The safety net did not reset session {Session}: the feed is closing")]
    internal partial void SafetyNetResetNotMadeAtClose(int session);

    [LoggerMessage(EventId = 53, Level = LogLevel.Warning, Message = "The recovery actor closed with facts it could not handle: producer {ProducerId} resumes from {From}")]
    internal partial void UnhandledAtClose(long producerId, string from);

    [LoggerMessage(EventId = 54, Level = LogLevel.Warning, Message = "Recovery {RequestId} of producer {ProducerId}: the gap began at {GapStart}, but the API rejected the start {Rejected}; asking from {After}, so {Dropped} of what the producer sent cannot be recovered")]
    internal partial void ClampedByRejectionWarn(long requestId, long producerId, string gapStart, string rejected, string after, string dropped);

    [LoggerMessage(EventId = 55, Level = LogLevel.Debug, Message = "Recovery {RequestId} of producer {ProducerId}: the gap began at {GapStart}, but the API rejected the start {Rejected}; asking from {After}, so {Dropped} of what the producer sent cannot be recovered")]
    internal partial void ClampedByRejectionDebug(long requestId, long producerId, string gapStart, string rejected, string after, string dropped);

    /// <summary>The causes as Java's <c>EnumSet.toString</c> writes them.</summary>
    private static string CausesText(SortedSet<StatusCause> causes)
    {
        var text = new StringBuilder("[");
        bool first = true;
        foreach (StatusCause cause in causes)
        {
            if (!first)
            {
                text.Append(", ");
            }

            text.Append(JavaName(cause));
            first = false;
        }

        return text.Append(']').ToString();
    }

    private static string JavaName(StatusCause cause)
    {
        string name = cause.ToString();
        var text = new StringBuilder(name.Length + 4);
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (char.IsUpper(c) && i > 0)
            {
                text.Append('_');
            }

            text.Append(char.ToUpperInvariant(c));
        }

        return text.ToString();
    }
}
