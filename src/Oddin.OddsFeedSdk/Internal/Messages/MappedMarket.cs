using System.Collections.ObjectModel;
using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Messages;

internal class MappedMarket : IMarket
{
    private readonly IMessageDependencies _dependencies;
    private readonly ISportEvent _sportEvent;

    internal MappedMarket(
        int id,
        Specifiers specifiers,
        ISportEvent sportEvent,
        IMessageDependencies dependencies)
    {
        Id = id;
        Specifiers = specifiers;
        _sportEvent = sportEvent;
        _dependencies = dependencies;
    }

    public int Id { get; }

    [Obsolete("Do not use this field, it will be removed in future.")]
    public int RefId => 0;

    public IReadOnlyDictionary<string, string> Specifiers { get; }

    public string? ExtendedSpecifiers => null;

    public IEnumerable<string>? Groups => null;

    public string? GetName(CultureInfo culture)
        => _dependencies.MarketName(Id, Specifiers, _sportEvent, culture);
}

internal sealed class MappedMarketWithOdds : MappedMarket, IMarketWithOdds
{
    private readonly ReadOnlyCollection<IOutcomeOdds>? _outcomeOdds;

    internal MappedMarketWithOdds(
        int id,
        Specifiers specifiers,
        ISportEvent sportEvent,
        IMessageDependencies dependencies,
        MarketStatus status,
        bool isFavorite,
        List<IOutcomeOdds>? outcomeOdds)
        : base(id, specifiers, sportEvent, dependencies)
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
        ISportEvent sportEvent,
        IMessageDependencies dependencies,
        int? voidReason,
        int? voidReasonId,
        string? voidReasonParams)
        : base(id, specifiers, sportEvent, dependencies)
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
        ISportEvent sportEvent,
        IMessageDependencies dependencies,
        List<IOutcomeSettlement> outcomeSettlements,
        int? voidReason,
        int? voidReasonId,
        string? voidReasonParams)
        : base(id, specifiers, sportEvent, dependencies, voidReason, voidReasonId, voidReasonParams) =>
        _outcomeSettlements = outcomeSettlements.AsReadOnly();

    public MarketStatus MarketStatus => MarketStatus.DEACTIVATED;

    public IEnumerable<IOutcomeSettlement> OutcomeSettlements => _outcomeSettlements;
}
