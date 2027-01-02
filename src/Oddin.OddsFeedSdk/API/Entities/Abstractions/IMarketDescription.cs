using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.Configuration.Abstractions;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>
/// A market description of the feed. Its id, variant and outcome type are those of the description when
/// it was got; the rest is read from the catalog when it is asked for. When a value cannot be loaded,
/// it throws <see cref="Exceptions.ItemNotFoundException"/> under
/// <see cref="ExceptionHandlingStrategy.THROW"/>; under <see cref="ExceptionHandlingStrategy.CATCH"/>
/// the name and the specifiers are null and the outcomes and the groups are empty.
/// <para>After the client is closed, what it holds is still given, and a member that would have to load
/// throws <see cref="ObjectDisposedException"/> under either strategy.</para>
/// </summary>
public interface IMarketDescription
{
    /// <summary>The id of the market.</summary>
    int Id { get; }

    /// <summary>The old id of the market; always 0, as the feed never sends it.</summary>
    int? RefId { get; }

    /// <summary>The outcomes of the market.</summary>
    IEnumerable<IOutcomeDescription> Outcomes { get; }

    /// <summary>The specifiers the market takes, or null when it has none.</summary>
    IEnumerable<ISpecifier>? Specifiers { get; }

    /// <summary>The groups the market is in.</summary>
    IEnumerable<string> Groups { get; }

    /// <summary>The variant of the market, or null when it has none.</summary>
    string? Variant { get; }

    /// <summary>The outcome type the market includes outcomes of, or null when it has none.</summary>
    string? IncludesOutcomesOfType { get; }

    /// <summary>The outcome type of the market, or null when it has none.</summary>
    OutcomeType? OutcomeType { get; }

    /// <summary>The name of the market in the given culture.</summary>
    string? GetName(CultureInfo culture);
}
