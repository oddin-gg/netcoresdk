using System.Globalization;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>
/// The same values as <see cref="IOutcomeDescription"/>, loaded without blocking a thread; an object the
/// SDK returns as <see cref="IOutcomeDescription"/> can be cast to it. When a value cannot be loaded,
/// the member returns null under either <see cref="Configuration.Abstractions.ExceptionHandlingStrategy"/>.
/// <para>Cancelling ends the wait for a value that is being loaded, as an
/// <see cref="OperationCanceledException"/> under either strategy; a value the client holds is given all
/// the same. After the client is closed, a member that would have to load throws
/// <see cref="ObjectDisposedException"/>.</para>
/// </summary>
public interface IAsyncOutcomeDescription
{
    /// <summary>The name of the outcome in the given culture.</summary>
    Task<string?> GetNameAsync(CultureInfo culture, CancellationToken cancellationToken = default);

    /// <summary>The description of the outcome in the given culture.</summary>
    Task<string?> GetDescriptionAsync(CultureInfo culture, CancellationToken cancellationToken = default);
}
