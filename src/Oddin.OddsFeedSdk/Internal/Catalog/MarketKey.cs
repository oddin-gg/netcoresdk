using System.Globalization;

namespace Oddin.OddsFeedSdk.Internal.Catalog;

/// <summary>
/// What a market description is cached under: the market's id and its variant, as in 0.0.x.
/// </summary>
internal readonly record struct MarketKey
{
    /// <summary>
    /// The variants whose outcomes depend on the variant, such as the players of one match: each is
    /// fetched on its own, from the variant's endpoint.
    /// </summary>
    private const string DynamicOutcomes = "od:dynamic_outcomes:";

    /// <param name="id">the market's id</param>
    /// <param name="variant">null for none; an empty variant is none too, since the API has no such variant</param>
    internal MarketKey(int id, string? variant)
    {
        Id = id;
        Variant = string.IsNullOrEmpty(variant) ? null : variant;
    }

    internal int Id { get; }

    internal string? Variant { get; }

    internal static MarketKey Of(int id, string? variant) => new(id, variant);

    /// <summary>Whether its description is fetched on its own rather than listed: a dynamic-outcome variant.</summary>
    internal bool IsDynamic =>
        Variant is not null && Variant.StartsWith(DynamicOutcomes, StringComparison.Ordinal);

    public override string ToString() =>
        Id.ToString(CultureInfo.InvariantCulture) + (Variant is null ? "" : " " + Variant);
}
