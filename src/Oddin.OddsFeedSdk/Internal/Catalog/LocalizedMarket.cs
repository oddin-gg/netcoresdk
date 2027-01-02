using Oddin.OddsFeedSdk.API.Models;

namespace Oddin.OddsFeedSdk.Internal.Catalog;

/// <summary>
/// A market's description in one locale, as the API sent it. Immutable. Its outcomes are found by id
/// in constant time, so a message's outcomes cost one lookup each.
/// </summary>
internal sealed class LocalizedMarket
{
    private readonly Dictionary<string, MarketOutcome> _outcomesById;

    internal LocalizedMarket(
        int id,
        string? variant,
        string name,
        IReadOnlyList<MarketOutcome> outcomes,
        IReadOnlyList<MarketSpecifier>? specifiers,
        IReadOnlyList<string> groups,
        string? includesOutcomesOfType,
        string? outcomeType)
    {
        Id = id;
        Variant = variant;
        Name = name;
        Outcomes = Array.AsReadOnly([.. outcomes]);
        var byId = new Dictionary<string, MarketOutcome>();
        foreach (MarketOutcome outcome in Outcomes)
        {
            // of two with one id the first, as a scan of the list would find
            byId.TryAdd(outcome.Id, outcome);
        }

        _outcomesById = byId;
        Specifiers = specifiers is null ? null : Array.AsReadOnly([.. specifiers]);
        Groups = Array.AsReadOnly([.. groups]);
        IncludesOutcomesOfType = includesOutcomesOfType;
        OutcomeType = outcomeType;
    }

    internal int Id { get; }

    /// <summary>The variant it was asked for or listed with, null for none.</summary>
    internal string? Variant { get; }

    internal string Name { get; }

    /// <summary>In the order the API sent them; empty when it sent none.</summary>
    internal IReadOnlyList<MarketOutcome> Outcomes { get; }

    /// <summary>Null when the API sent none, as in 0.0.x.</summary>
    internal IReadOnlyList<MarketSpecifier>? Specifiers { get; }

    /// <summary>The groups it is in, split as 0.0.x split them; empty when it is in none.</summary>
    internal IReadOnlyList<string> Groups { get; }

    internal string? IncludesOutcomesOfType { get; }

    /// <summary>As sent, such as <c>player</c>; see <see cref="Type"/>.</summary>
    internal string? OutcomeType { get; }

    /// <summary>The outcome type as the public enum, or null when there is none or it is one the SDK does not know.</summary>
    internal Oddin.OddsFeedSdk.AMQP.Enums.OutcomeType? Type
    {
        get
        {
            if (OutcomeType is null)
                return null;
            foreach (var type in Enum.GetValues<Oddin.OddsFeedSdk.AMQP.Enums.OutcomeType>())
            {
                if (string.Equals(type.ToString(), OutcomeType, StringComparison.OrdinalIgnoreCase))
                    return type;
            }

            return null;
        }
    }

    /// <summary>The key it is cached and asked for under.</summary>
    internal MarketKey Key => MarketKey.Of(Id, Variant);

    /// <summary>The outcome <paramref name="id"/>, or null when the market has none such.</summary>
    internal MarketOutcome? Outcome(string id) =>
        _outcomesById.TryGetValue(id, out MarketOutcome? outcome) ? outcome : null;

    /// <summary>
    /// What the API sent of one market. <paramref name="variant"/> is the one it was asked for, which
    /// a variant's own endpoint may leave out of its answer; for a list it is the one the list names.
    /// </summary>
    internal static LocalizedMarket From(market_description market, string? variant)
    {
        ArgumentNullException.ThrowIfNull(market);
        var outcomes = new List<MarketOutcome>();
        if (market.outcomes is not null)
        {
            foreach (var outcome in market.outcomes.outcome)
            {
                if (outcome.id is not null)
                    outcomes.Add(new MarketOutcome(outcome.id, outcome.name ?? "", outcome.description));
            }
        }

        List<MarketSpecifier>? specifiers = null;
        if (market.specifiers is not null)
        {
            specifiers = [];
            foreach (var specifier in market.specifiers.specifier)
                specifiers.Add(new MarketSpecifier(specifier.name ?? "", specifier.type ?? ""));
        }

        string? groups = market.groups;
        return new LocalizedMarket(
            market.id,
            MarketKey.Of(market.id, variant).Variant,
            market.name ?? "",
            outcomes,
            specifiers,
            // as Kotlin's split did: "a|" is "a" and ""
            groups is null ? [] : groups.Split('|'),
            market.includes_outcomes_of_type,
            market.outcome_type);
    }
}
