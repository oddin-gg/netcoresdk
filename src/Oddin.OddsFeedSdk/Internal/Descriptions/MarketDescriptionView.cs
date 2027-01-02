using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Internal.Catalog;
using Oddin.OddsFeedSdk.Internal.Getters;

namespace Oddin.OddsFeedSdk.Internal.Descriptions;

/// <summary>
/// A market description as the client holds it, in the languages it was got in. As in 0.0.x, its id,
/// variant and outcome types read as they were when the client got it, and the rest is read from the
/// catalog on each call, so it reads what is held now. Nothing is copied: a name is looked up when it
/// is asked for, in the language it is asked in. One the listing gave reads as the listing does, in
/// every language: a dynamic-outcome variant fetched on its own when one is held, else the list row,
/// so that a row the list has asks no variant's endpoint; a variant the list has no row for is read
/// from its own endpoint.
/// <para>
/// The description gone from the catalog - removed upstream, say - or one that cannot be loaded is an
/// <see cref="Oddin.OddsFeedSdk.Exceptions.ItemNotFoundException"/> under THROW, as in 0.0.x; under
/// CATCH the name and the specifiers are null, the outcomes and the groups empty. Every list it returns
/// is a new one, the caller's own.
/// </para>
/// </summary>
internal sealed class MarketDescriptionView : IMarketDescription, IAsyncMarketDescription
{
    private const string What = "market description";

    private readonly MarketReads _reads;
    private readonly MarketKey _key;
    private readonly string _what;
    private readonly string? _includesOutcomesOfType;
    private readonly Oddin.OddsFeedSdk.AMQP.Enums.OutcomeType? _outcomeType;
    private readonly IReadOnlyList<CultureInfo> _languages;
    private readonly bool _listed;

    /// <param name="reads">how the description reads the catalog</param>
    /// <param name="described">the description as it was got, in the first of <paramref name="languages"/> that has it</param>
    /// <param name="languages">the languages it was got in, not empty</param>
    /// <param name="listed">whether the listing gave it, rather than a read by id</param>
    internal MarketDescriptionView(
        MarketReads reads,
        LocalizedMarket described,
        IReadOnlyList<CultureInfo> languages,
        bool listed)
    {
        ArgumentNullException.ThrowIfNull(reads);
        ArgumentNullException.ThrowIfNull(described);
        ArgumentNullException.ThrowIfNull(languages);
        _reads = reads;
        _listed = listed;
        _key = described.Key;
        _what = described.Key.Variant is null
            ? What
            : "description of the variant " + Quoted.Short(described.Key.Variant) + " of market";
        _includesOutcomesOfType = described.IncludesOutcomesOfType;
        _outcomeType = described.Type;
        _languages = languages;
    }

    public int Id => _key.Id;

    public int? RefId => 0;

    public string? Variant => _key.Variant;

    public string? IncludesOutcomesOfType => _includesOutcomesOfType;

    public Oddin.OddsFeedSdk.AMQP.Enums.OutcomeType? OutcomeType => _outcomeType;

    public string? GetName(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return Blocking.Wait(NameCoreAsync(culture, CancellationToken.None));
    }

    public IEnumerable<IOutcomeDescription> Outcomes => Blocking.Wait(OutcomesCoreAsync(CancellationToken.None));

    public IEnumerable<ISpecifier>? Specifiers => Blocking.Wait(SpecifiersCoreAsync(CancellationToken.None));

    public IEnumerable<string> Groups => Blocking.Wait(GroupsCoreAsync(CancellationToken.None));

    public Task<string?> GetNameAsync(CultureInfo culture, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return NameCoreAsync(culture, cancellationToken).AsTask();
    }

    public Task<IEnumerable<IOutcomeDescription>> GetOutcomesAsync(CancellationToken cancellationToken = default) =>
        OutcomesCoreAsync(cancellationToken).AsTask();

    public Task<IEnumerable<ISpecifier>?> GetSpecifiersAsync(CancellationToken cancellationToken = default) =>
        SpecifiersCoreAsync(cancellationToken).AsTask();

    public Task<IEnumerable<string>> GetGroupsAsync(CancellationToken cancellationToken = default) =>
        GroupsCoreAsync(cancellationToken).AsTask();

    /// <summary>
    /// The outcome <paramref name="id"/> in <paramref name="culture"/>, null when the market or the
    /// outcome is not there then, or cannot be loaded, under either strategy: 0.0.x read it from what it
    /// held, and answered null when it held nothing.
    /// </summary>
    internal ValueTask<MarketOutcome?> OutcomeAsync(
        string id,
        CultureInfo culture,
        CancellationToken cancellation = default)
    {
        return _reads.Strategy.QuietlyAsync(
            async () =>
            {
                LocalizedMarket? described = await _reads.InAsync(
                    _key.Id, _key.Variant, culture, _listed, cancellation).ConfigureAwait(false);
                return described?.Outcome(id);
            },
            "an outcome of " + What,
            _key);
    }

    public override string ToString() =>
        What + " " + _key + " in [" + string.Join(", ", _languages.Select(language => language.Name)) + "]";

    /// <summary>The description in the first of <paramref name="languages"/> that has it, failing as the strategy says.</summary>
    private ValueTask<LocalizedMarket?> DescribedAsync(
        IReadOnlyList<CultureInfo> languages,
        CancellationToken cancellation)
    {
        return _reads.Strategy.ReadAsync(
            async () =>
            {
                LocalizedMarket? found = await _reads.FirstAsync(
                    _key.Id, _key.Variant, languages, _listed, cancellation).ConfigureAwait(false);
                return _reads.Strategy.Found(found, _what, _key.Id, LanguagesText(languages));
            },
            _what,
            _key.Id);
    }

    private async ValueTask<string?> NameCoreAsync(CultureInfo culture, CancellationToken cancellation) =>
        (await DescribedAsync([culture], cancellation).ConfigureAwait(false))?.Name;

    private async ValueTask<IEnumerable<IOutcomeDescription>> OutcomesCoreAsync(CancellationToken cancellation) =>
        OutcomesOf(await DescribedAsync(_languages, cancellation).ConfigureAwait(false));

    private async ValueTask<IEnumerable<ISpecifier>?> SpecifiersCoreAsync(CancellationToken cancellation) =>
        SpecifiersOf(await DescribedAsync(_languages, cancellation).ConfigureAwait(false));

    private async ValueTask<IEnumerable<string>> GroupsCoreAsync(CancellationToken cancellation) =>
        GroupsOf(await DescribedAsync(_languages, cancellation).ConfigureAwait(false));

    private List<IOutcomeDescription> OutcomesOf(LocalizedMarket? described)
    {
        if (described is null)
            return new List<IOutcomeDescription>();
        var outcomes = new List<IOutcomeDescription>(described.Outcomes.Count);
        foreach (MarketOutcome outcome in described.Outcomes)
            outcomes.Add(new OutcomeDescriptionView(outcome.Id, this));
        return outcomes;
    }

    private static List<ISpecifier>? SpecifiersOf(LocalizedMarket? described)
    {
        if (described?.Specifiers is not { } specifiers)
            return null;
        var list = new List<ISpecifier>(specifiers.Count);
        foreach (MarketSpecifier specifier in specifiers)
            list.Add(specifier);
        return list;
    }

    private static List<string> GroupsOf(LocalizedMarket? described) =>
        described is null ? new List<string>() : new List<string>(described.Groups);

    private static string LanguagesText(IReadOnlyList<CultureInfo> languages) =>
        "[" + string.Join(", ", languages.Select(language => language.Name)) + "]";
}
