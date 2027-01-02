using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Internal.Getters;

namespace Oddin.OddsFeedSdk.Internal.Descriptions;

/// <summary>
/// An outcome of a market description, as the client holds it. Its name and description are looked up
/// in the language they are asked in, by id, in constant time.
/// </summary>
internal sealed class OutcomeDescriptionView : IOutcomeDescription, IAsyncOutcomeDescription
{
    private readonly string _id;
    private readonly MarketDescriptionView _market;

    internal OutcomeDescriptionView(string id, MarketDescriptionView market)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(market);
        _id = id;
        _market = market;
    }

    public string Id => _id;

    /// <summary>The feed never sends this value.</summary>
    [Obsolete("Do not use this field, it will be removed in future.")]
    public long? RefId => null;

    /// <summary>Null when the market or the outcome is not described in <paramref name="culture"/>, or cannot be loaded.</summary>
    public string? GetName(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return Blocking.Wait(NameCoreAsync(culture, CancellationToken.None));
    }

    /// <summary>
    /// Null when the outcome has none in <paramref name="culture"/>, is not described there, or cannot
    /// be loaded.
    /// </summary>
    public string? GetDescription(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return Blocking.Wait(DescriptionCoreAsync(culture, CancellationToken.None));
    }

    public Task<string?> GetNameAsync(CultureInfo culture, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return NameCoreAsync(culture, cancellationToken).AsTask();
    }

    public Task<string?> GetDescriptionAsync(CultureInfo culture, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return DescriptionCoreAsync(culture, cancellationToken).AsTask();
    }

    public override string ToString() => "outcome " + _id + " of " + _market;

    private async ValueTask<string?> NameCoreAsync(CultureInfo culture, CancellationToken cancellation) =>
        (await _market.OutcomeAsync(_id, culture, cancellation).ConfigureAwait(false))?.Name;

    private async ValueTask<string?> DescriptionCoreAsync(CultureInfo culture, CancellationToken cancellation) =>
        (await _market.OutcomeAsync(_id, culture, cancellation).ConfigureAwait(false))?.Description;
}
