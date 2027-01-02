using System.Globalization;

namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>
/// The same values as <see cref="IMarket"/>, loaded without blocking a thread; an object the SDK
/// returns as <see cref="IMarket"/> can be cast to it.
/// </summary>
public interface IAsyncMarket
{
    /// <summary>As <see cref="IMarket.GetName"/>, with the same value, null or exception.</summary>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled while the name was loaded, under either strategy.
    /// </exception>
    Task<string?> GetNameAsync(CultureInfo culture, CancellationToken cancellationToken = default);
}
