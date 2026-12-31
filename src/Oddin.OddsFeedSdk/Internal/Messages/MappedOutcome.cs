using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Messages;

internal class MappedOutcome : IOutcome
{
    private readonly IMessageDependencies _dependencies;
    private readonly int _marketId;
    private readonly IReadOnlyDictionary<string, string> _marketSpecifiers;
    private readonly ISportEvent _sportEvent;

    internal MappedOutcome(
        string? id,
        IMessageDependencies dependencies,
        int marketId,
        IReadOnlyDictionary<string, string> marketSpecifiers,
        ISportEvent sportEvent)
    {
        Id = id!;
        _dependencies = dependencies;
        _marketId = marketId;
        _marketSpecifiers = marketSpecifiers;
        _sportEvent = sportEvent;
    }

    // Null when the message has none, as in 1.1.39, although the public type does not say so.
    public string Id { get; }

    public long RefId => 0;

    public string? GetName(CultureInfo culture)
        => _dependencies.OutcomeName(_marketId, _marketSpecifiers, _sportEvent, Id, culture);
}

internal sealed class MappedOutcomeOdds : MappedOutcome, IOutcomeOdds
{
    private readonly double _odds;

    internal MappedOutcomeOdds(
        string? id,
        IMessageDependencies dependencies,
        int marketId,
        IReadOnlyDictionary<string, string> marketSpecifiers,
        ISportEvent sportEvent,
        double odds,
        bool active,
        double probabilities)
        : base(id, dependencies, marketId, marketSpecifiers, sportEvent)
    {
        _odds = odds;
        Active = active;
        Probabilities = probabilities;
    }

    public bool? Active { get; }

    public double? Probabilities { get; }

    public IAdditionalProbabilities? AdditionalProbabilities => null;

    public double? GetOdds(OddsDisplayType oddsDisplayType = OddsDisplayType.Decimal)
    {
        if (oddsDisplayType == OddsDisplayType.Decimal)
            return _odds;

        return AmericanOdds(_odds);
    }

    private static double? AmericanOdds(double odds)
    {
        if (!double.IsFinite(odds) || odds <= 1)
            return null;
        try
        {
            // The conversion rounds, so which side of 1 and of 2 the odds are on is read from its result.
            var exact = (decimal)odds;
            if (exact <= 1)
                return null;
            return exact >= 2
                ? (double)((exact - 1) * 100)
                : (double)(-100 / (exact - 1));
        }
        catch (OverflowException)
        {
            return odds >= 2 ? (odds - 1) * 100 : -100 / (odds - 1);
        }
    }
}

internal sealed class MappedOutcomeSettlement : MappedOutcome, IOutcomeSettlement
{
    internal MappedOutcomeSettlement(
        string? id,
        IMessageDependencies dependencies,
        int marketId,
        IReadOnlyDictionary<string, string> marketSpecifiers,
        ISportEvent sportEvent,
        VoidFactor? voidFactor,
        OutcomeResult outcomeResult)
        : base(id, dependencies, marketId, marketSpecifiers, sportEvent)
    {
        VoidFactor = voidFactor;
        OutcomeResult = outcomeResult;
    }

    public double? DeadHeatFactor => null;

    public VoidFactor? VoidFactor { get; }

    public OutcomeResult OutcomeResult { get; }
}
