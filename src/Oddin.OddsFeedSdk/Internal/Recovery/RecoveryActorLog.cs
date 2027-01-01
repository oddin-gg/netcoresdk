using Microsoft.Extensions.Logging;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>The recovery actor's log lines, with the Java SDK's text and level; the setter it names is this SDK's.</summary>
internal sealed partial class RecoveryActorLog
{
    private readonly ILogger _logger;

    internal RecoveryActorLog(ILogger logger) => _logger = logger;

    [LoggerMessage(EventId = 1, Level = LogLevel.Error, Message = "The recovery actor stopped")]
    internal partial void ActorStopped(Exception exception);

    [LoggerMessage(EventId = 2, Level = LogLevel.Error, Message = "The recovery actor failed on {What}; it goes on with the next, {Count} so far")]
    internal partial void FactFailed(string what, long count, Exception exception);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "The recovery actor failed on {What}; it goes on with the next")]
    internal partial void FactFailedDebug(string what, Exception exception);

    [LoggerMessage(EventId = 4, Level = LogLevel.Error, Message = "The recovery actor failed to publish what {Fact} moved; it goes on with the next, {Count} so far")]
    internal partial void PublishFailed(string fact, long count, Exception exception);

    [LoggerMessage(EventId = 5, Level = LogLevel.Debug, Message = "The recovery actor failed to publish what {Fact} moved; it goes on with the next")]
    internal partial void PublishFailedDebug(string fact, Exception exception);

    [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "The recovery actor's queue is full; {Fact} dropped, {Dropped} so far")]
    internal partial void QueueFull(string fact, long dropped);

    [LoggerMessage(EventId = 7, Level = LogLevel.Warning, Message = "An alive of producer {ProducerId}, which the producer list does not have, is dropped, {Unknown} so far")]
    internal partial void UnknownAlive(long producerId, long unknown);

    [LoggerMessage(EventId = 8, Level = LogLevel.Debug, Message = "A snapshot complete of request {RequestId}, which this feed did not ask for, is dropped, {Stray} so far")]
    internal partial void StrayComplete(long requestId, long stray);

    [LoggerMessage(EventId = 9, Level = LogLevel.Information, Message = "A snapshot complete of request {RequestId} arrived which this feed did not ask for: another instance of this bookmaker asked for it. A feed without a node id takes the completions of the others: set a distinct node id on every instance (SetNodeId). They are dropped and counted (recovery.unknown_completions), and logged at DEBUG")]
    internal partial void StrayToldNoNode(long requestId);

    [LoggerMessage(EventId = 10, Level = LogLevel.Information, Message = "A snapshot complete of request {RequestId} arrived which this feed did not ask for: another instance of this bookmaker asked for it, one with this feed's node id {NodeId} or, for a session of message interest ALL, one without a node id. Set a distinct node id on every instance (SetNodeId). They are dropped and counted (recovery.unknown_completions), and logged at DEBUG")]
    internal partial void StrayToldWithNode(long requestId, int nodeId);

    [LoggerMessage(EventId = 11, Level = LogLevel.Error, Message = "The recovery events listener threw on {EventName}; the actor goes on, {Count} so far")]
    internal partial void ListenerFailed(string eventName, long count, Exception exception);

    [LoggerMessage(EventId = 12, Level = LogLevel.Debug, Message = "The recovery events listener threw on {EventName}; the actor goes on")]
    internal partial void ListenerFailedDebug(string eventName, Exception exception);

    [LoggerMessage(EventId = 13, Level = LogLevel.Debug, Message = "The recovery events listener threw on undeliveredCompletions; none are counted")]
    internal partial void UndeliveredFailed(Exception exception);

    [LoggerMessage(EventId = 14, Level = LogLevel.Debug, Message = "The check of the credentials failed")]
    internal partial void CredentialsCheckFailed(Exception exception);

    [LoggerMessage(EventId = 15, Level = LogLevel.Warning, Message = "The safety net could not reset session {Session}")]
    internal partial void ResetFailed(int session, Exception exception);

    [LoggerMessage(EventId = 16, Level = LogLevel.Warning, Message = "The safety net could not read the channel of session {Session} before the reset; it is not replaced")]
    internal partial void ResetReadFailed(int session, Exception exception);

    [LoggerMessage(EventId = 17, Level = LogLevel.Warning, Message = "The safety net could not reset session {Session}: the session has no channel")]
    internal partial void ResetNoChannel(int session);

    [LoggerMessage(EventId = 18, Level = LogLevel.Warning, Message = "The safety net could not look at the reset of session {Session}; it looks again, {Count} so far")]
    internal partial void ResetLookFailed(int session, long count, Exception exception);

    [LoggerMessage(EventId = 19, Level = LogLevel.Debug, Message = "The safety net could not look at the reset of session {Session}; it looks again")]
    internal partial void ResetLookFailedDebug(int session, Exception exception);

    [LoggerMessage(EventId = 20, Level = LogLevel.Warning, Message = "The recovery actor did not stop in time")]
    internal partial void ActorDidNotStop();

    [LoggerMessage(EventId = 21, Level = LogLevel.Warning, Message = "The recovery actor has ended, but {Tasks} of its calls or replies have not")]
    internal partial void ActorEndedTasksLeft(int tasks);
}
