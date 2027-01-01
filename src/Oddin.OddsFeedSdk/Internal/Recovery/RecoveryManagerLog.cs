using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>The log lines of the client's event recovery calls. A refusal has the Java SDK's text and level.</summary>
internal sealed partial class RecoveryManagerLog
{
    private readonly ILogger _logger;

    internal RecoveryManagerLog(ILogger logger) => _logger = logger;

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Recovery of {EventId} from producer {ProducerId} not accepted: {Reason}, {Count} so far")]
    internal partial void RefusedWarn(URN eventId, int producerId, string reason, long count);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "Recovery of {EventId} from producer {ProducerId} not accepted: {Reason}")]
    internal partial void RefusedDebug(URN eventId, int producerId, string reason);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "Recovery of {EventId} from producer {ProducerId} failed: {Reason}, {Count} so far")]
    internal partial void FailedWarn(URN eventId, int producerId, string reason, long count);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "Recovery of {EventId} from producer {ProducerId} failed: {Reason}")]
    internal partial void FailedDebug(URN eventId, int producerId, string reason);
}
