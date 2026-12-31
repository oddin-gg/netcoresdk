using Microsoft.Extensions.Logging;

namespace Oddin.OddsFeedSdk.Internal.Logging;

/// <summary>The line the SDK writes to the client's logger when the queue lost lines.</summary>
internal sealed partial class LossReportLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "The SDK's log queue dropped {Dropped} lines")]
    internal static partial void Dropped(ILogger logger, long dropped);
}
