using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Internal.Messages;

namespace Oddin.OddsFeedSdk.AMQP.EventArguments;

public class OddsChangeEventArgs<T> : EventArgs
    where T : ISportEvent
{
    private readonly odds_change _feedMessage;
    private readonly MessageMapper _messageMapper;
    private readonly IOddsChange<T> _oddsChange;
    private readonly byte[] _rawMessage;
    private readonly RoutingKeyInfo _routingKey;
    private readonly MessageTimes _times;

    internal OddsChangeEventArgs(
        MessageMapper messageMapper,
        odds_change feedMessage,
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

        _oddsChange = _messageMapper.MapOddsChange<T>(
            _feedMessage,
            _routingKey,
            _rawMessage,
            _times,
            defaultCultures ?? []);
    }

    public IOddsChange<T> GetOddsChange(CultureInfo? culture = null)
    {
        if (culture is null)
            return _oddsChange;

        return _messageMapper.MapOddsChange<T>(
            _feedMessage,
            _routingKey,
            _rawMessage,
            _times,
            new[] { culture });
    }
}
