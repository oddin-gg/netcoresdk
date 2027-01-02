using System.Globalization;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>
/// An outcome of a market description. Its name and description are looked up in the culture they are
/// asked in; both are null when the market or the outcome is not described there or cannot be loaded,
/// under either <see cref="Configuration.Abstractions.ExceptionHandlingStrategy"/>.
/// <para>After the client is closed, what it holds is still given, and a member that would have to load
/// throws <see cref="ObjectDisposedException"/> under either strategy.</para>
/// </summary>
public interface IOutcomeDescription
{
    /// <summary>The id of the outcome.</summary>
    string Id { get; }

    /// <summary>The old id of the outcome; always null, as the feed never sends it.</summary>
    [Obsolete("Do not use this field, it will be removed in future.")]
    long? RefId { get; }

    /// <summary>The name of the outcome in the given culture.</summary>
    string? GetName(CultureInfo culture);

    /// <summary>The description of the outcome in the given culture.</summary>
    string? GetDescription(CultureInfo culture);
}
