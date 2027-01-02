using System.Collections.ObjectModel;
using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Internal.Getters;

namespace Oddin.OddsFeedSdk.Internal.Descriptions;

/// <summary>
/// A match status description as the client holds it. A language's description is looked up when it is
/// asked for; the one without a language is the first of the languages it was got in that has one, and
/// <see cref="Descriptions"/> holds the requested languages that describe it, both as they were when it
/// was got.
/// </summary>
internal sealed class MatchStatusView : ILocalizedNamedValue, IAsyncLocalizedNamedValue
{
    private readonly long _id;
    private readonly string _description;
    private readonly IReadOnlyDictionary<CultureInfo, string> _descriptions;
    private readonly StatusDescriptions _source;

    internal MatchStatusView(
        long id,
        string description,
        IReadOnlyDictionary<CultureInfo, string> descriptions,
        StatusDescriptions source)
    {
        ArgumentNullException.ThrowIfNull(description);
        ArgumentNullException.ThrowIfNull(descriptions);
        ArgumentNullException.ThrowIfNull(source);
        _id = id;
        _description = description;
        _descriptions = new ReadOnlyDictionary<CultureInfo, string>(
            new Dictionary<CultureInfo, string>(descriptions));
        _source = source;
    }

    public long Id => _id;

    public string? Description => _description;

    public IReadOnlyDictionary<CultureInfo, string> Descriptions => _descriptions;

    /// <summary>Null when the language's list does not describe it.</summary>
    public string? GetDescription(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return Blocking.Wait(DescriptionCoreAsync(culture, CancellationToken.None));
    }

    public Task<string?> GetDescriptionAsync(CultureInfo culture, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return DescriptionCoreAsync(culture, cancellationToken).AsTask();
    }

    public override string ToString() =>
        "match status " + _id.ToString(CultureInfo.InvariantCulture) + " (" + _description + ")";

    private ValueTask<string?> DescriptionCoreAsync(CultureInfo culture, CancellationToken cancellation) =>
        _source.DescriptionAsync(_id, culture, cancellation);
}
