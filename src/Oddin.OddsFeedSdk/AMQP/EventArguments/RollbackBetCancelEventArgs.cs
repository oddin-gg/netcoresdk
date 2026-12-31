using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Internal.Messages;

namespace Oddin.OddsFeedSdk.AMQP.EventArguments;

public class RollbackBetCancelEventArgs<T> : EventArgs
    where T : ISportEvent
{
    private readonly rollback_bet_cancel _feedMessage;
    private readonly MessageMapper _messageMapper;
    private readonly byte[] _rawMessage;
    private readonly IRollbackBetCancel<T> _rollbackBetCancel;
    private readonly RoutingKeyInfo _routingKey;
    private readonly MessageTimes _times;

    internal RollbackBetCancelEventArgs(
        MessageMapper messageMapper,
        rollback_bet_cancel feedMessage,
        RoutingKeyInfo routingKey,
        byte[] rawMessage,
        MessageTimes times,
        IEnumerable<CultureInfo> defaultCultures)
    {
        ArgumentNullException.ThrowIfNull(messageMapper);
        ArgumentNullException.ThrowIfNull(feedMessage);

        _messageMapper = messageMapper;
        _feedMessage = feedMessage;
        _routingKey = routingKey;
        _rawMessage = rawMessage;
        _times = times;

        _rollbackBetCancel = _messageMapper.MapRollbackBetCancel<T>(
            _feedMessage,
            _routingKey,
            _rawMessage,
            _times,
            defaultCultures ?? []);
    }

    public IRollbackBetCancel<T> GetRollbackBetCancel(CultureInfo? culture = null)
    {
        if (culture is null)
            return _rollbackBetCancel;

        return _messageMapper.MapRollbackBetCancel<T>(
            _feedMessage,
            _routingKey,
            _rawMessage,
            _times,
            new[] { culture });
    }
}
