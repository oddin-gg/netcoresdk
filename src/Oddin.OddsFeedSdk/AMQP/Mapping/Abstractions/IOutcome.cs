using System.Globalization;

namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>An outcome of a market.</summary>
public interface IOutcome
{
    /// <summary>The id of the outcome.</summary>
    string Id { get; }

    /// <summary>The feed does not send it; always 0.</summary>
    long RefId { get; }

    /// <summary>
    /// The name of the outcome in the given culture: its description's, or that of the player or
    /// competitor its id names when the description does not list it. The outcome named <c>home</c> or
    /// <c>away</c> has the name of the match's competitor, and no name (null, under either strategy)
    /// when the event has none. An outcome without an id has no name either.
    /// </summary>
    /// <exception cref="Exceptions.ItemNotFoundException">
    /// There is no such name, or what it is read from could not be loaded (then with the reason as the
    /// inner exception), under
    /// <see cref="Configuration.Abstractions.ExceptionHandlingStrategy.THROW"/>. Under
    /// <see cref="Configuration.Abstractions.ExceptionHandlingStrategy.CATCH"/> the name is null.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// The feed is closed and the name needs a value it does not hold, under either strategy.
    /// </exception>
    string? GetName(CultureInfo culture);
}
