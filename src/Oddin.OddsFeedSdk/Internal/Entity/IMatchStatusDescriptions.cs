using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>What a match status id stands for, from the match status catalog: what a match's status reads as.</summary>
internal interface IMatchStatusDescriptions
{
    /// <summary>
    /// The status described in each of <paramref name="locales"/>, or null when the catalog does not
    /// have it or cannot be loaded, under either strategy.
    /// </summary>
    ValueTask<ILocalizedNamedValue?> DescribeAsync(
        long id,
        IReadOnlyList<CultureInfo> locales,
        CancellationToken cancellation = default);
}
