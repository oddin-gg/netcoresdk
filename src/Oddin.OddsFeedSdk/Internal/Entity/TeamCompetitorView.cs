using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>A competitor of a match, with the qualifier the match gives it, such as <c>home</c>.</summary>
internal sealed class TeamCompetitorView : CompetitorView, ITeamCompetitor
{
    private readonly string? _qualifier;

    internal TeamCompetitorView(Entities entities, URN id, string? qualifier, IReadOnlyList<CultureInfo> locales)
        : base(entities, id, locales)
    {
        _qualifier = qualifier;
    }

    public string? Qualifier => _qualifier;
}
