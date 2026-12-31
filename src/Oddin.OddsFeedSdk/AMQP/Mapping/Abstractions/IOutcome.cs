using System.Globalization;

namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>An outcome of a market.</summary>
public interface IOutcome
{
    /// <summary>The id of the outcome.</summary>
    string Id { get; }

    /// <summary>The feed does not send it; always 0.</summary>
    long RefId { get; }

    /// <summary>The name of the outcome in the given culture.</summary>
    string? GetName(CultureInfo culture);
}
