using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>What a match status id stands for, from the match status catalog: what a match's status reads as.</summary>
internal interface IMatchStatusDescriptions
{
    /// <summary>
    /// The status described in each of <paramref name="locales"/>, or null when the catalog does not have it.
    /// </summary>
    /// <exception cref="Exception">When the catalog cannot be loaded, which the exception strategy then handles as any other failed load.</exception>
    ValueTask<ILocalizedNamedValue?> DescribeAsync(
        long id,
        IReadOnlyList<CultureInfo> locales,
        CancellationToken cancellation = default);
}
