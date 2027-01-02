using System.Globalization;

namespace Oddin.OddsFeedSdk.Internal.Messages;

/// <summary>The names of one market of one message and of its outcomes.</summary>
internal interface IMarketNames
{
    ValueTask<string?> MarketAsync(CultureInfo culture, CancellationToken cancellation);

    ValueTask<string?> OutcomeAsync(string? id, CultureInfo culture, CancellationToken cancellation);
}
