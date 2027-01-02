namespace Oddin.OddsFeedSdk.Internal.Catalog;

/// <summary>An outcome of a market, in the market's locale.</summary>
internal sealed record MarketOutcome(string Id, string Name, string? Description);
