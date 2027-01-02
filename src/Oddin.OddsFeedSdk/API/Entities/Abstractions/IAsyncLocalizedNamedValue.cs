using System.Globalization;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>
/// The same values as <see cref="ILocalizedNamedValue"/>, loaded without blocking a thread; an object
/// the SDK returns as <see cref="ILocalizedNamedValue"/> can be cast to it. When a value cannot be
/// loaded, the member returns null under either <see cref="Configuration.Abstractions.ExceptionHandlingStrategy"/>.
/// </summary>
public interface IAsyncLocalizedNamedValue
{
    /// <summary>The description of the value in the given culture.</summary>
    Task<string?> GetDescriptionAsync(CultureInfo culture, CancellationToken cancellationToken = default);
}
