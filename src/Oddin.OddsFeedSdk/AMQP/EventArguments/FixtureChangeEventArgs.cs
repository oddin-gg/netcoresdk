using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Internal.Messages;

namespace Oddin.OddsFeedSdk.AMQP.EventArguments;

public class FixtureChangeEventArgs<T> : EventArgs
    where T : ISportEvent
{
    private readonly fixture_change _feedMessage;
    private readonly IFixtureChange<T> _fixtureChange;
    private readonly MessageMapper _messageMapper;
    private readonly byte[] _rawMessage;
    private readonly RoutingKeyInfo _routingKey;
    private readonly MessageTimes _times;

    internal FixtureChangeEventArgs(
        MessageMapper messageMapper,
        fixture_change feedMessage,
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

        _fixtureChange = _messageMapper.MapFixtureChange<T>(
            _feedMessage,
            _routingKey,
            _rawMessage,
            _times,
            defaultCultures ?? []);
    }

    public IFixtureChange<T> GetFixtureChange(CultureInfo? culture = null)
    {
        if (culture is null)
            return _fixtureChange;

        return _messageMapper.MapFixtureChange<T>(
            _feedMessage,
            _routingKey,
            _rawMessage,
            _times,
            new[] { culture });
    }
}
