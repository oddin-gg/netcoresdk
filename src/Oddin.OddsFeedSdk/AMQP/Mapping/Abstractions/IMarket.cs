using System.Globalization;

namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>A market of a sport event.</summary>
public interface IMarket
{
    /// <summary>The id of the market.</summary>
    int Id { get; }

    /// <summary>The feed does not send it; always 0.</summary>
    [Obsolete("Do not use this field, it will be removed in future.")]
    int RefId { get; }

    /// <summary>The specifiers of the market; empty when it has none.</summary>
    IReadOnlyDictionary<string, string> Specifiers { get; }

    /// <summary>The feed does not send it; always null.</summary>
    string? ExtendedSpecifiers { get; }

    /// <summary>The feed does not send it; always null.</summary>
    IEnumerable<string>? Groups { get; }

    /// <summary>
    /// The name of the market in the given culture: its description's, with the market's specifiers
    /// filled in. The first name asked for loads the description when the SDK does not hold it, and the
    /// message keeps it for its later names. A player of a player market that cannot be loaded stays
    /// its id in the name.
    /// </summary>
    /// <exception cref="Exceptions.ItemNotFoundException">
    /// There is no description of the market, or it could not be loaded (then with the reason as the
    /// inner exception), under
    /// <see cref="Configuration.Abstractions.ExceptionHandlingStrategy.THROW"/>. Under
    /// <see cref="Configuration.Abstractions.ExceptionHandlingStrategy.CATCH"/> the name is null.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// The feed is closed and the name needs a value it does not hold, under either strategy.
    /// </exception>
    string? GetName(CultureInfo culture);
}
