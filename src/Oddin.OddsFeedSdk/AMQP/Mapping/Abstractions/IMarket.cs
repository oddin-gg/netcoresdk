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

    /// <summary>The name of the market in the given culture.</summary>
    string? GetName(CultureInfo culture);
}
