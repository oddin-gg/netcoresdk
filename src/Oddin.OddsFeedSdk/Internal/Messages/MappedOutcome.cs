using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.Internal.Getters;

namespace Oddin.OddsFeedSdk.Internal.Messages;

internal class MappedOutcome : IOutcome, IAsyncOutcome
{
    private readonly IMarketNames _names;

    internal MappedOutcome(
        string? id,
        IMarketNames names)
    {
        Id = id!;
        _names = names;
    }

    // Null when the message has none, as in 1.1.39, although the public type does not say so.
    public string Id { get; }

    public long RefId => 0;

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
        _names.OutcomeAsync(Id, culture, cancellation);
}

internal sealed class MappedOutcomeOdds : MappedOutcome, IOutcomeOdds
{
    private readonly double _odds;

    internal MappedOutcomeOdds(
        string? id,
        IMarketNames names,
        double odds,
        bool active,
        double probabilities)
        : base(id, names)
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
            // The rounding can move the odds onto 1 or 2, so the side is read from its result.
            var rounded = RoundTo15Digits(odds);
            if (rounded <= 1)
                return null;
            return rounded >= 2
                ? (double)((rounded - 1) * 100)
                : (double)(-100 / (rounded - 1));
        }
        catch (OverflowException)
        {
            return odds >= 2 ? (odds - 1) * 100 : -100 / (odds - 1);
        }
    }

    // What the cast from double to decimal does up to .NET 10 for a number of at most 15 digits. From .NET 11 on it is exact, so 2.3 is
    // 2.29999999999999982236431605997495353221893310546875 and its American odds 129.99999999999997 instead of 130.
    // Without zeros at the end, as there: they would change the last bit of the conversion back.
    private static decimal RoundTo15Digits(double value) =>
        decimal.Parse(value.ToString("G15", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);
}

internal sealed class MappedOutcomeSettlement : MappedOutcome, IOutcomeSettlement
{
    internal MappedOutcomeSettlement(
        string? id,
        IMarketNames names,
        VoidFactor? voidFactor,
        OutcomeResult outcomeResult)
        : base(id, names)
    {
        VoidFactor = voidFactor;
        OutcomeResult = outcomeResult;
    }

    public double? DeadHeatFactor => null;

    public VoidFactor? VoidFactor { get; }

    public OutcomeResult OutcomeResult { get; }
}
