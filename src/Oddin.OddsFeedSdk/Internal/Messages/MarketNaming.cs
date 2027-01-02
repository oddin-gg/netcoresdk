using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Internal.Catalog;
using Oddin.OddsFeedSdk.Internal.Getters;

namespace Oddin.OddsFeedSdk.Internal.Messages;

/// <summary>Java's Naming: what the names are read from.</summary>
internal sealed class MarketNaming(
    MarketDescriptions catalog,
    IProfileNames profiles,
    Strategy strategy,
    ILogger logger)
{
    internal MarketDescriptions Catalog { get; } = catalog;

    internal IProfileNames Profiles { get; } = profiles;

    internal Strategy Strategy { get; } = strategy;

    internal ILogger Logger { get; } = logger;

    internal MarketNames Of(int marketId, IReadOnlyDictionary<string, string> specifiers, ISportEvent sportEvent) =>
        new(this, marketId, specifiers, sportEvent);
}
