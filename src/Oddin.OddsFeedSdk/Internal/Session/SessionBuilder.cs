using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.Sessions.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Session;

/// <summary>
///     Builds one session of a feed, as 1.1's builder did: one <see cref="Build" /> per builder, and the interest
///     is checked at the build.
/// </summary>
internal sealed class SessionBuilder : IOddsFeedSessionBuilder, ISessionBuilder
{
    private readonly SessionRegistry _registry;
    private bool _built;
    private MessageInterest? _interest;

    internal SessionBuilder(SessionRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
    }

    /// <inheritdoc />
    public ISessionBuilder SetMessageInterest(MessageInterest messageInterest)
    {
        _interest = messageInterest;
        return this;
    }

    /// <inheritdoc />
    public IOddsFeedSession Build()
    {
        if (_built)
        {
            throw new InvalidOperationException(
                $"The {nameof(IOddsFeedSession)} instance has already been built by the current instance of {nameof(ISessionBuilder)}!");
        }

        _built = true;
        if (_interest is null)
        {
            throw new ArgumentNullException("messageInterest");
        }

        return _registry.Register(_interest);
    }
}
