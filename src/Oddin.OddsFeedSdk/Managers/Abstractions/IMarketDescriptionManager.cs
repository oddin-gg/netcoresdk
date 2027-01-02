using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.Managers.Abstractions;

/// <summary>
/// Market descriptions and void reasons. When a value cannot be loaded, the market descriptions are an
/// empty list and a market description is null under either
/// <see cref="Configuration.Abstractions.ExceptionHandlingStrategy"/>; the void reasons throw the API's
/// exception under <see cref="Configuration.Abstractions.ExceptionHandlingStrategy.THROW"/> and are null
/// under <see cref="Configuration.Abstractions.ExceptionHandlingStrategy.CATCH"/>.
/// <para>After the client is closed, what it holds is still given, and a member that would have to load
/// throws <see cref="ObjectDisposedException"/> under either strategy.</para>
/// </summary>
public interface IMarketDescriptionManager
{
    /// <summary>Every market description in the given culture, or in the default culture when none is given.</summary>
    IEnumerable<IMarketDescription> GetMarketDescriptions(CultureInfo? culture = null);

    /// <summary>
    /// The market description with the given id and variant, or null when the catalog does not have it
    /// or it cannot be loaded.
    /// </summary>
    IMarketDescription? GetMarketDescriptionByIdAndVariant(int marketId, string? variant);

    /// <summary>
    /// Drops the market's description from the cache, so the next read of it by id and variant fetches it
    /// again.
    /// </summary>
    void DeleteVariantMarketDescriptionFromCache(int marketId, string variantValue);

    /// <summary>Every void reason, a new list each time, or null when they cannot be loaded under CATCH.</summary>
    IEnumerable<IMarketVoidReason>? GetMarketVoidReasons();
}
