using System.Collections.ObjectModel;
using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.Internal.Getters;

namespace Oddin.OddsFeedSdk.Internal.Messages;

internal class MappedMarket : IMarket, IAsyncMarket
{
    private readonly IMarketNames _names;

    internal MappedMarket(
        int id,
        Specifiers specifiers,
        IMarketNames names)
    {
        Id = id;
        Specifiers = specifiers;
        _names = names;
    }

    public int Id { get; }

    [Obsolete("Do not use this field, it will be removed in future.")]
    public int RefId => 0;

    public IReadOnlyDictionary<string, string> Specifiers { get; }

    public string? ExtendedSpecifiers => null;

    public IEnumerable<string>? Groups => null;

    public string? GetName(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return Blocking.Wait(Core(culture, CancellationToken.None));
    }

    public Task<string?> GetNameAsync(CultureInfo culture, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return Core(culture, cancellationToken).AsTask();
    }

    private ValueTask<string?> Core(CultureInfo culture, CancellationToken cancellation) =>
        _names.MarketAsync(culture, cancellation);
}

internal sealed class MappedMarketWithOdds : MappedMarket, IMarketWithOdds
{
    private readonly ReadOnlyCollection<IOutcomeOdds>? _outcomeOdds;

    internal MappedMarketWithOdds(
        int id,
        Specifiers specifiers,
        IMarketNames names,
        MarketStatus status,
        bool isFavorite,
        List<IOutcomeOdds>? outcomeOdds)
        : base(id, specifiers, names)
    {
        Status = status;
        IsFavorite = isFavorite;
        _outcomeOdds = outcomeOdds?.AsReadOnly();
        MarketMetadata = new MappedMarketMetadata();
    }

    public MarketStatus Status { get; }

    public bool IsFavorite { get; }

    public IEnumerable<IOutcomeOdds>? OutcomeOdds => _outcomeOdds;

    public IMarketMetadata MarketMetadata { get; }
}

internal class MappedMarketCancel : MappedMarket, IMarketCancel
{
    internal MappedMarketCancel(
        int id,
        Specifiers specifiers,
        IMarketNames names,
        int? voidReason,
        int? voidReasonId,
        string? voidReasonParams)
        : base(id, specifiers, names)
    {
        VoidReason = voidReason;
        VoidReasonId = voidReasonId;
        VoidReasonParams = voidReasonParams;
    }

    public int? VoidReason { get; }

    public int? VoidReasonId { get; }

    public string? VoidReasonParams { get; }
}

internal sealed class MappedMarketWithSettlement : MappedMarketCancel, IMarketWithSettlement
{
    private readonly ReadOnlyCollection<IOutcomeSettlement> _outcomeSettlements;

    internal MappedMarketWithSettlement(
        int id,
        Specifiers specifiers,
        IMarketNames names,
        List<IOutcomeSettlement> outcomeSettlements,
        int? voidReason,
        int? voidReasonId,
        string? voidReasonParams)
        : base(id, specifiers, names, voidReason, voidReasonId, voidReasonParams) =>
        _outcomeSettlements = outcomeSettlements.AsReadOnly();

    public MarketStatus MarketStatus => MarketStatus.DEACTIVATED;

    public IEnumerable<IOutcomeSettlement> OutcomeSettlements => _outcomeSettlements;
}
