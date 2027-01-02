using System.Globalization;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>
/// The same values as <see cref="IMarketDescription"/>, loaded without blocking a thread; an object the
/// SDK returns as <see cref="IMarketDescription"/> can be cast to it. When a value cannot be loaded, it
/// throws <see cref="Exceptions.ItemNotFoundException"/> under
/// <see cref="Configuration.Abstractions.ExceptionHandlingStrategy.THROW"/>; under
/// <see cref="Configuration.Abstractions.ExceptionHandlingStrategy.CATCH"/> the name and the specifiers
/// are null and the outcomes and the groups are empty.
/// <para>Cancelling ends the wait for a value that is being loaded, as an
/// <see cref="OperationCanceledException"/> under either strategy; a value the client holds is given all
/// the same. After the client is closed, a member that would have to load throws
/// <see cref="ObjectDisposedException"/>.</para>
/// </summary>
public interface IAsyncMarketDescription
{
    /// <summary>The name of the market in the given culture.</summary>
    Task<string?> GetNameAsync(CultureInfo culture, CancellationToken cancellationToken = default);

    /// <summary>The outcomes of the market.</summary>
    Task<IEnumerable<IOutcomeDescription>> GetOutcomesAsync(CancellationToken cancellationToken = default);

    /// <summary>The specifiers the market takes, or null when it has none.</summary>
    Task<IEnumerable<ISpecifier>?> GetSpecifiersAsync(CancellationToken cancellationToken = default);

    /// <summary>The groups the market is in.</summary>
    Task<IEnumerable<string>> GetGroupsAsync(CancellationToken cancellationToken = default);
}
