using System.Globalization;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Internal.Messages;

/// <summary>The names of players and competitors by id; the entities implement it.</summary>
internal interface IProfileNames
{
    /// <summary>The player's name; null when it has none; a failure is thrown.</summary>
    ValueTask<string?> PlayerAsync(URN id, CultureInfo culture, CancellationToken cancellation);

    /// <summary>The competitor's name; null when it has none; a failure is thrown.</summary>
    ValueTask<string?> CompetitorAsync(URN id, CultureInfo culture, CancellationToken cancellation);
}
