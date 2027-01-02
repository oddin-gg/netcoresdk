using System.Globalization;

namespace Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;

/// <summary>
/// The same values as <see cref="IOutcome"/>, loaded without blocking a thread; an object the SDK
/// returns as <see cref="IOutcome"/> can be cast to it.
/// </summary>
public interface IAsyncOutcome
{
    /// <summary>As <see cref="IOutcome.GetName"/>, with the same value, null or exception.</summary>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled while the name was loaded, under either strategy.
    /// </exception>
    Task<string?> GetNameAsync(CultureInfo culture, CancellationToken cancellationToken = default);
}
