using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Internal.Messages;

namespace Oddin.OddsFeedSdk.AMQP.EventArguments;

public class BetSettlementEventArgs<T> : EventArgs
    where T : ISportEvent
{
    private readonly IBetSettlement<T> _betSettlement;
    private readonly bet_settlement _feedMessage;
    private readonly MessageMapper _messageMapper;
    private readonly byte[] _rawMessage;
    private readonly RoutingKeyInfo _routingKey;
    private readonly MessageTimes _times;

    internal BetSettlementEventArgs(
        MessageMapper messageMapper,
        bet_settlement feedMessage,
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

        _betSettlement = _messageMapper.MapBetSettlement<T>(
            _feedMessage,
            _routingKey,
            _rawMessage,
            _times,
            defaultCultures ?? []);
    }

    public IBetSettlement<T> GetBetSettlement(CultureInfo? culture = null)
    {
        if (culture is null)
            return _betSettlement;

        return _messageMapper.MapBetSettlement<T>(
            _feedMessage,
            _routingKey,
            _rawMessage,
            _times,
            new[] { culture });
    }
}
