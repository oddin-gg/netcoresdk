using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Catalog;
using Oddin.OddsFeedSdk.Internal.Getters;

namespace Oddin.OddsFeedSdk.Internal.Messages;

/// <summary>
/// The names of one market of one message, and of its outcomes, as 0.0.x made them. Nothing is read
/// until a name is asked for; then the market's description in that locale is read from the catalog
/// once, and every later name of the market in that locale reads it from here. A message's names
/// therefore read the catalog as it was when they were first asked for.
/// <list type="bullet">
/// <item>A market's name is its description's, with each <c>{specifier}</c> filled in with the
/// market's value for it: <c>home</c> and <c>away</c> as the match's competitor's name, and in a
/// <c>player_props</c> market a player id as the player's name, or as the id when the player cannot
/// be read, whatever the strategy.</item>
/// <item>An outcome's name is its description's; one the description does not list, of a market
/// whose outcomes are players or competitors, is the player's or competitor's name. The outcome
/// named <c>home</c> or <c>away</c> is the match's competitor's name.</item>
/// </list>
/// Safe for concurrent use.
/// </summary>
internal sealed partial class MarketNames : IMarketNames
{
    private const string PlayerProps = "player_props";

    /// <summary>
    /// The market's description per locale once read, null when the catalog does not have it. Made
    /// when a name is first asked for: a message builds one of these for every market, and most
    /// clients never read a name.
    /// </summary>
    private ConcurrentDictionary<CultureInfo, Held>? _described;

    internal MarketNames(
        MarketNaming naming,
        int marketId,
        IReadOnlyDictionary<string, string> specifiers,
        ISportEvent sportEvent)
    {
        Naming = naming;
        MarketId = marketId;
        Specifiers = specifiers;
        Event = sportEvent;
        Variant = specifiers.TryGetValue("variant", out var variant) ? variant : null;
    }

    internal MarketNaming Naming { get; }

    internal int MarketId { get; }

    internal string? Variant { get; }

    internal IReadOnlyDictionary<string, string> Specifiers { get; }

    internal ISportEvent Event { get; }

    public ValueTask<string?> MarketAsync(CultureInfo culture, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return MarketCoreAsync(culture, cancellation);
    }

    /// <summary>
    /// The outcome's name. The strategy answers for a name the description and the profiles do not
    /// give; <c>home</c> or <c>away</c> then becomes the competitor's name, null when the event has
    /// none, as 0.0.x checked before it mapped them.
    /// </summary>
    public ValueTask<string?> OutcomeAsync(string? id, CultureInfo culture, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(culture);
        if (id is null)
            return ValueTask.FromResult<string?>(null);
        return OutcomeCoreAsync(id, culture, cancellation);
    }

    private async ValueTask<string?> MarketCoreAsync(CultureInfo culture, CancellationToken cancellation)
    {
        var name = await Naming.Strategy.ReadAsync(
            () => ReadMarketAsync(culture, cancellation),
            "market name",
            MarketId).ConfigureAwait(false);
        return Naming.Strategy.Found(name, "market name", MarketId, In(culture));
    }

    private async ValueTask<string?> ReadMarketAsync(CultureInfo culture, CancellationToken cancellation)
    {
        LocalizedMarket? market = await DescribedAsync(culture, cancellation).ConfigureAwait(false);
        return market is null
            ? null
            : await FilledInAsync(market.Name, market.Groups, culture, cancellation).ConfigureAwait(false);
    }

    private async ValueTask<string?> OutcomeCoreAsync(string id, CultureInfo culture, CancellationToken cancellation)
    {
        var name = await Naming.Strategy.ReadAsync(
            () => ReadOutcomeAsync(id, culture, cancellation),
            "outcome name",
            id).ConfigureAwait(false);
        name = Naming.Strategy.Found(name, "outcome name", id, In(culture));
        return name is null
            ? null
            : await CompetitorNamedAsync(name, culture, cancellation).ConfigureAwait(false);
    }

    private async ValueTask<string?> ReadOutcomeAsync(string id, CultureInfo culture, CancellationToken cancellation)
    {
        LocalizedMarket? market = await DescribedAsync(culture, cancellation).ConfigureAwait(false);
        if (market is null)
            return null;
        MarketOutcome? outcome = market.Outcome(id);
        if (outcome is not null)
            return outcome.Name;
        OutcomeType? type = market.Type;
        if (type is null)
            return null;
        return type switch
        {
            OutcomeType.Player =>
                await Naming.Profiles.PlayerAsync(new URN(id), culture, cancellation).ConfigureAwait(false),
            OutcomeType.Competitor =>
                await Naming.Profiles.CompetitorAsync(new URN(id), culture, cancellation).ConfigureAwait(false),
            _ => null,
        };
    }

    private async ValueTask<LocalizedMarket?> DescribedAsync(CultureInfo culture, CancellationToken cancellation)
    {
        ConcurrentDictionary<CultureInfo, Held> descriptions = Descriptions();
        if (descriptions.TryGetValue(culture, out Held held))
            return held.Market;
        // read outside the map, so a fetch holds up no other locale's reader
        LocalizedMarket? market = await Naming.Catalog
            .MarketAsync(MarketId, Variant, culture, cancellation: cancellation)
            .ConfigureAwait(false);
        // of two first readers, both keep the one stored, so every name reads the same description
        return descriptions.GetOrAdd(culture, new Held(market)).Market;
    }

    private ConcurrentDictionary<CultureInfo, Held> Descriptions()
    {
        ConcurrentDictionary<CultureInfo, Held>? held = Volatile.Read(ref _described);
        if (held is not null)
            return held;
        var made = new ConcurrentDictionary<CultureInfo, Held>();
        return Interlocked.CompareExchange(ref _described, made, null) ?? made;
    }

    /// <summary>The outcome named <c>home</c> or <c>away</c> is the match's competitor; null when it has none.</summary>
    private async ValueTask<string?> CompetitorNamedAsync(string name, CultureInfo culture, CancellationToken cancellation)
    {
        if (string.Equals(name, "home", StringComparison.Ordinal))
            return await CompetitorNameAsync(true, culture, cancellation).ConfigureAwait(false);
        if (string.Equals(name, "away", StringComparison.Ordinal))
            return await CompetitorNameAsync(false, culture, cancellation).ConfigureAwait(false);
        return name;
    }

    /// <summary>
    /// The template with each <c>{specifier}</c> it names filled in, in one pass over the template:
    /// what a value brings in is not filled in again. 0.0.x filled in one specifier after another, so a
    /// value naming another specifier was filled in too, and a chain of them, each naming the next
    /// twice, doubled the name at each link.
    /// </summary>
    private async ValueTask<string> FilledInAsync(
        string template,
        IReadOnlyList<string> groups,
        CultureInfo culture,
        CancellationToken cancellation)
    {
        if (Specifiers.Count == 0)
            return template;
        bool props = groups.Contains(PlayerProps, StringComparer.Ordinal);
        Dictionary<string, string>? values = null;
        var result = new StringBuilder(template.Length);
        var at = 0;
        while (at < template.Length)
        {
            if (template[at] == '{')
            {
                // up to the next brace of either kind: the innermost, when braces nest
                int length = template.AsSpan(at + 1).IndexOfAny('{', '}');
                if (length >= 0 && template[at + 1 + length] == '}')
                {
                    string key = template.Substring(at + 1, length);
                    if (Specifiers.TryGetValue(key, out string? value))
                    {
                        values ??= new Dictionary<string, string>(StringComparer.Ordinal);
                        if (!values.TryGetValue(key, out string? filled))
                        {
                            filled = await FilledAsync(value, props, culture, cancellation).ConfigureAwait(false);
                            values[key] = filled;
                        }

                        result.Append(filled);
                        at += length + 2;
                        continue;
                    }
                }
            }

            result.Append(template[at]);
            at++;
        }

        return result.ToString();
    }

    /// <summary>A specifier's value as a name shows it.</summary>
    private async ValueTask<string> FilledAsync(
        string value,
        bool props,
        CultureInfo culture,
        CancellationToken cancellation)
    {
        string filled = value switch
        {
            "home" => await CompetitorNameAsync(true, culture, cancellation).ConfigureAwait(false) ?? value,
            "away" => await CompetitorNameAsync(false, culture, cancellation).ConfigureAwait(false) ?? value,
            _ => value,
        };
        return props ? await PlayerNameAsync(filled, culture, cancellation).ConfigureAwait(false) : filled;
    }

    private async ValueTask<string?> CompetitorNameAsync(bool home, CultureInfo culture, CancellationToken cancellation)
    {
        if (Event is not IAsyncMatch match)
            return null;
        ITeamCompetitor? competitor = home
            ? await match.GetHomeCompetitorAsync(cancellation).ConfigureAwait(false)
            : await match.GetAwayCompetitorAsync(cancellation).ConfigureAwait(false);
        if (competitor is not IAsyncCompetitor async)
            return null;
        return await async.GetNameAsync(culture, cancellation).ConfigureAwait(false);
    }

    /// <summary>
    /// A player id as the player's name, anything else as it is. A player that cannot be read stays
    /// its id under either strategy, as in 0.0.x, whose player cache answered a failed load with none:
    /// the market keeps a name because of one player.
    /// </summary>
    private async ValueTask<string> PlayerNameAsync(string value, CultureInfo culture, CancellationToken cancellation)
    {
        if (!URN.TryParseUrn(value, out string prefix, out string type, out long id))
            return value;
        if (!string.Equals(type, URN.TypePlayer, StringComparison.Ordinal))
            return value;
        var urn = new URN(prefix, type, id);
        string? name;
        try
        {
            name = await Naming.Profiles.PlayerAsync(urn, culture, cancellation).ConfigureAwait(false);
        }
        catch (Exception failed) when (Strategy.Decides(failed))
        {
            if (Naming.Logger.IsEnabled(LogLevel.Debug))
            {
                string quoted = Quoted.Short(urn.ToString());
                LogPlayerNotRead(Naming.Logger, quoted, failed);
            }

            return value;
        }

        return name ?? value;
    }

    private string In(CultureInfo culture) =>
        "market " + MarketId.ToString(CultureInfo.InvariantCulture) + " in culture " + culture.Name;

    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "The name of {Id} could not be read; the market names it by its id")]
    private static partial void LogPlayerNotRead(ILogger logger, string id, Exception exception);

    /// <summary>One locale's description once read, null when the catalog does not have it.</summary>
    private readonly record struct Held(LocalizedMarket? Market);
}
