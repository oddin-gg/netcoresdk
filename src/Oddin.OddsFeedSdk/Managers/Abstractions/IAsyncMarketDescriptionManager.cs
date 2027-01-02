using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.Managers.Abstractions;

/// <summary>
/// The same values as <see cref="IMarketDescriptionManager"/>, loaded without blocking a thread; an
/// object the SDK returns as <see cref="IMarketDescriptionManager"/> can be cast to it. When a value
/// cannot be loaded, the member returns what <see cref="IMarketDescriptionManager"/> returns under the
/// configured <see cref="Configuration.Abstractions.ExceptionHandlingStrategy"/>.
/// </summary>
public interface IAsyncMarketDescriptionManager
{
    /// <summary>Every market description in the given culture, or in the default culture when none is given.</summary>
    Task<IEnumerable<IMarketDescription>> GetMarketDescriptionsAsync(
        CultureInfo? culture = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The market description with the given id and variant, or null when the catalog does not have it
    /// or it cannot be loaded.
    /// </summary>
    Task<IMarketDescription?> GetMarketDescriptionByIdAndVariantAsync(
        int marketId,
        string? variant,
        CancellationToken cancellationToken = default);

    /// <summary>Every void reason, a new list each time, or null when they cannot be loaded under CATCH.</summary>
    Task<IEnumerable<IMarketVoidReason>?> GetMarketVoidReasonsAsync(CancellationToken cancellationToken = default);
}
