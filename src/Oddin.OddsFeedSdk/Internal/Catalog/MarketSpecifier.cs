using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Catalog;

/// <summary>A specifier a market takes, such as its variant.</summary>
internal sealed record MarketSpecifier(string Name, string Type) : ISpecifier;
