using Microsoft.CodeAnalysis;

namespace Oddin.OddsFeedSdk.CompatibilityTests.Api;

public sealed record ComparisonResult(IReadOnlyList<string> Problems, string? ExpectedNotYetThere);

public static class ApiComparison
{
    internal sealed record NotYetEntry(string Line, int RawIndex);

    internal sealed record AcceptedEntry(string Kind, string Line, string NewLine, string Reason);

    public static IReadOnlyList<string> Compare(
        ApiSurface baseline,
        ApiSurface current,
        string notYetThereContent,
        string acceptedDifferencesContent) =>
        Run(baseline, current, notYetThereContent, acceptedDifferencesContent).Problems;

    public static ComparisonResult Run(
        ApiSurface baseline,
        ApiSurface current,
        string notYetThereContent,
        string acceptedDifferencesContent)
    {
        var problems = new List<string>();
        var (notYetEntries, rawLines) = ParseNotYet(notYetThereContent);
        var acceptedEntries = ParseAccepted(acceptedDifferencesContent, problems);

        var notYetSet = new HashSet<string>(notYetEntries.Select(e => e.Line), StringComparer.Ordinal);
        var acceptedLineSet = new HashSet<string>(acceptedEntries.Select(e => e.Line), StringComparer.Ordinal);
        var changedNewLines = new HashSet<string>(
            acceptedEntries.Where(e => e.Kind == "changed" && IsChangedLineInPlace(baseline, current, e))
                .Select(e => e.NewLine), StringComparer.Ordinal);

        foreach (var group in notYetEntries.GroupBy(e => e.Line, StringComparer.Ordinal).Where(g => g.Count() > 1))
            problems.Add($"duplicate line in not-yet-there.txt: {group.Key}");
        foreach (var group in acceptedEntries.GroupBy(e => e.Line, StringComparer.Ordinal).Where(g => g.Count() > 1))
            problems.Add($"duplicate line in accepted-differences.txt: {group.Key}");

        foreach (var line in notYetSet.Where(acceptedLineSet.Contains))
            problems.Add($"line is in both not-yet-there.txt and accepted-differences.txt: {line}");

        var removedCovered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in acceptedEntries)
        {
            if (entry.Kind != "removed")
                continue;
            if (!baseline.LineByString.TryGetValue(entry.Line, out var descriptor))
                continue;
            if (descriptor.Kind != LineKind.Type)
                continue;
            if (!current.Types.ContainsKey(descriptor.TypeIdentity))
                removedCovered.Add(descriptor.TypeIdentity);
        }

        var seenAccepted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in acceptedEntries)
        {
            if (!seenAccepted.Add(entry.Line))
                continue;
            if (entry.Reason.Length == 0)
                problems.Add($"empty reason in accepted-differences.txt for line: {entry.Line}");
            if (!baseline.LineByString.TryGetValue(entry.Line, out var descriptor))
            {
                problems.Add($"{entry.Kind} line is not in the baseline: {entry.Line}");
                continue;
            }
            if (descriptor.Kind != LineKind.Type && removedCovered.Contains(descriptor.TypeIdentity))
                problems.Add($"member line in accepted-differences.txt is already covered by its removed type: {entry.Line}");

            if (entry.Kind == "removed")
            {
                if (IsPresent(descriptor, current))
                {
                    problems.Add($"removed line is still present in 2.0: {entry.Line}");
                }
                else if (IsChanged(baseline, descriptor, current, out var note, out var newLine))
                {
                    problems.Add($"removed line exists in 2.0 in another shape; write a changed line: changed | {entry.Line} | {newLine} | ({note})");
                }
            }
            else
            {
                if (IsPresent(descriptor, current))
                    problems.Add($"changed line is still present in 2.0: {entry.Line}");
                if (entry.NewLine.Length == 0)
                {
                    problems.Add($"changed line has no new line: {entry.Line}");
                }
                else
                {
                    if (!current.LineByString.TryGetValue(entry.NewLine, out var newDescriptor))
                        problems.Add($"the new shape is gone from 2.0: {entry.NewLine}");
                    else if (!BelongsToSameType(descriptor, newDescriptor, current))
                        problems.Add($"the new line of a changed entry does not belong to the same type: {entry.NewLine}");
                    if (baseline.LineByString.ContainsKey(entry.NewLine))
                        problems.Add($"the new line of a changed entry is itself in the baseline: {entry.NewLine}");
                }
            }
        }

        var seenNotYet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in notYetEntries)
        {
            if (!seenNotYet.Add(entry.Line))
                continue;
            if (!baseline.LineByString.TryGetValue(entry.Line, out var descriptor))
            {
                problems.Add($"line in not-yet-there.txt is not in the baseline: {entry.Line}");
                continue;
            }
            if (IsPresent(descriptor, current))
            {
                problems.Add($"line in not-yet-there.txt is present in 2.0; delete it: {entry.Line}");
                continue;
            }
            if (descriptor.Kind != LineKind.Type && removedCovered.Contains(descriptor.TypeIdentity))
            {
                problems.Add($"member line in not-yet-there.txt is already covered by its removed type: {entry.Line}");
                continue;
            }
            if (IsChanged(baseline, descriptor, current, out var note, out var newLine))
                problems.Add($"line in not-yet-there.txt exists in 2.0 in another shape; it belongs in accepted-differences.txt: {entry.Line} ({note}); write: changed | {entry.Line} | {newLine} | ");
        }

        foreach (var descriptor in baseline.AllLineDescriptors)
        {
            if (IsPresent(descriptor, current))
                continue;
            var line = descriptor.FullLine;
            var inNotYet = notYetSet.Contains(line);
            var inAccepted = acceptedLineSet.Contains(line);
            var covered = descriptor.Kind != LineKind.Type && removedCovered.Contains(descriptor.TypeIdentity);
            if (inNotYet || inAccepted || covered)
                continue;
            var message = $"baseline line is missing from 2.0 and is not listed in not-yet-there.txt or accepted-differences.txt: {line}";
            if (IsChanged(baseline, descriptor, current, out _, out var newLine))
                message += $"; write: changed | {line} | {newLine} | ";
            problems.Add(message);
        }

        AddInterfaceAdditionProblems(baseline, current, changedNewLines, problems);
        AddClassAbstractProblems(baseline, current, problems);

        var removeIndices = new HashSet<int>();
        foreach (var entry in notYetEntries)
        {
            if (!baseline.LineByString.TryGetValue(entry.Line, out var descriptor))
                continue;
            if (IsPresent(descriptor, current)
                || (descriptor.Kind != LineKind.Type && removedCovered.Contains(descriptor.TypeIdentity)))
                removeIndices.Add(entry.RawIndex);
        }

        string? expected = null;
        if (removeIndices.Count > 0)
        {
            var kept = new List<string>();
            for (var i = 0; i < rawLines.Length; i++)
            {
                if (!removeIndices.Contains(i))
                    kept.Add(rawLines[i]);
            }
            expected = string.Join("\n", kept);
        }

        return new ComparisonResult(problems, expected);
    }

    internal static (List<NotYetEntry> Entries, string[] RawLines) ParseNotYet(string content)
    {
        var rawLines = content.Split('\n');
        var entries = new List<NotYetEntry>();
        for (var i = 0; i < rawLines.Length; i++)
        {
            var raw = rawLines[i].TrimEnd('\r');
            var trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                continue;
            entries.Add(new NotYetEntry(trimmed, i));
        }
        return (entries, rawLines);
    }

    internal static List<AcceptedEntry> ParseAccepted(string content, List<string> problems)
    {
        var entries = new List<AcceptedEntry>();
        foreach (var rawLine in content.Split('\n'))
        {
            var trimmed = rawLine.TrimEnd('\r').Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                continue;
            var first = trimmed.IndexOf(" | ", StringComparison.Ordinal);
            if (first < 0)
            {
                problems.Add($"accepted-differences.txt line is not 'removed | <line> | <reason>' or 'changed | <line> | <line> | <reason>': {trimmed}");
                continue;
            }
            var firstWord = trimmed[..first].Trim();
            var rest = trimmed[(first + 3)..];
            if (firstWord == "removed")
            {
                var second = rest.IndexOf(" | ", StringComparison.Ordinal);
                string line;
                string reason;
                if (second >= 0)
                {
                    line = rest[..second].Trim();
                    reason = rest[(second + 3)..].Trim();
                }
                else if (rest.EndsWith(" |", StringComparison.Ordinal))
                {
                    line = rest[..^2].Trim();
                    reason = "";
                }
                else
                {
                    problems.Add($"accepted-differences.txt line has no reason: {trimmed}");
                    continue;
                }
                entries.Add(new AcceptedEntry("removed", line, "", reason));
            }
            else if (firstWord == "changed")
            {
                var second = rest.IndexOf(" | ", StringComparison.Ordinal);
                if (second < 0)
                {
                    problems.Add($"accepted-differences.txt changed line is not 'changed | <line of 1.1.39> | <line of 2.0> | <reason>': {trimmed}");
                    continue;
                }
                var oldLine = rest[..second].Trim();
                var remainder = rest[(second + 3)..];
                var third = remainder.IndexOf(" | ", StringComparison.Ordinal);
                string newLine;
                string reason;
                if (third >= 0)
                {
                    newLine = remainder[..third].Trim();
                    reason = remainder[(third + 3)..].Trim();
                }
                else if (remainder.EndsWith(" |", StringComparison.Ordinal))
                {
                    newLine = remainder[..^2].Trim();
                    reason = "";
                }
                else
                {
                    problems.Add($"accepted-differences.txt line has no reason: {trimmed}");
                    continue;
                }
                entries.Add(new AcceptedEntry("changed", oldLine, newLine, reason));
            }
            else
            {
                problems.Add($"unknown first word '{firstWord}' in accepted-differences.txt: {trimmed}");
            }
        }
        return entries;
    }

    private static bool Matches(LineDescriptor baseline, LineDescriptor current, string? replaceCurrentType = null)
    {
        var currentFull = current.FullLine;
        if (replaceCurrentType is not null)
            currentFull = ReplaceTypePrefix(currentFull, current.TypeName, replaceCurrentType);
        return MatchesNullable(baseline.FullLine, currentFull);
    }

    // Every '?' of the baseline must be there; an extra '?' of 2.0 is no difference.
    private static bool MatchesNullable(string baselineLine, string currentLine)
    {
        var i = 0;
        var j = 0;
        while (i < baselineLine.Length && j < currentLine.Length)
        {
            if (baselineLine[i] == currentLine[j])
            {
                i++;
                j++;
            }
            else if (currentLine[j] == '?')
            {
                j++;
            }
            else
            {
                return false;
            }
        }
        while (j < currentLine.Length && currentLine[j] == '?')
            j++;
        return i == baselineLine.Length && j == currentLine.Length;
    }

    private static string ReplaceTypePrefix(string line, string currentTypeName, string baselineTypeName)
    {
        var prefix = currentTypeName + " ";
        if (line.StartsWith(prefix, StringComparison.Ordinal))
            return baselineTypeName + " " + line[prefix.Length..];
        return line;
    }

    private static IEnumerable<SurfaceType> CandidateTypes(LineDescriptor baseline, ApiSurface surface)
    {
        if (!surface.Types.TryGetValue(baseline.TypeIdentity, out var type))
            yield break;
        yield return type;
        // Constructors are not inherited.
        if (type.Kind != TypeKind.Class || baseline.Kind == LineKind.Constructor)
            yield break;
        if (Hides(type, baseline))
            yield break;
        foreach (var baseType in type.BaseTypes)
        {
            yield return baseType;
            if (Hides(baseType, baseline))
                yield break;
        }
    }

    // Methods and indexers hide only the same signature, everything else hides by its name.
    // An override stands for the accessors it has; the others are still inherited.
    private static bool Hides(SurfaceType type, LineDescriptor baseline)
    {
        foreach (var member in type.MemberLines)
        {
            if (member.MemberName != baseline.MemberName || (member.IsOverride && member.Accessor != baseline.Accessor))
                continue;
            var canOverload = member.Kind == baseline.Kind && (member.Kind is LineKind.Method or LineKind.IndexerAccessor);
            if (!canOverload || member.Identity == baseline.Identity)
                return true;
        }
        return false;
    }

    private static bool IsPresent(LineDescriptor baseline, ApiSurface current)
    {
        switch (baseline.Kind)
        {
            case LineKind.Type:
                return current.Types.TryGetValue(baseline.TypeIdentity, out var currentType)
                    && Matches(baseline, currentType.TypeLine);
            case LineKind.Supertype:
                return current.Types.TryGetValue(baseline.TypeIdentity, out var derived)
                    && derived.SupertypeLines.Any(s => Matches(baseline, s));
            default:
                foreach (var type in CandidateTypes(baseline, current))
                {
                    var replace = type.DisplayName == baseline.TypeName ? null : baseline.TypeName;
                    foreach (var member in type.MemberLines)
                    {
                        if (Matches(baseline, member, replace))
                            return true;
                    }
                }
                return false;
        }
    }

    private static bool IsChanged(ApiSurface baselineSurface, LineDescriptor baseline, ApiSurface current, out string note, out string newLine)
    {
        note = "";
        newLine = "";
        switch (baseline.Kind)
        {
            case LineKind.Type:
                if (current.Types.TryGetValue(baseline.TypeIdentity, out var currentType) && !Matches(baseline, currentType.TypeLine))
                {
                    note = "type exists with a different declaration: " + currentType.TypeLine.FullLine;
                    newLine = currentType.TypeLine.FullLine;
                    return true;
                }
                return false;
            case LineKind.Supertype:
                return false;
            case LineKind.Method:
            case LineKind.Constructor:
            case LineKind.Operator:
                foreach (var type in CandidateTypes(baseline, current))
                {
                    foreach (var member in type.MemberLines)
                    {
                        if (member.Identity == baseline.Identity)
                        {
                            note = "same member exists: " + member.FullLine;
                            newLine = member.FullLine;
                            return true;
                        }
                    }
                }
                // A new overload or a member of another kind with the same name is the other shape too.
                foreach (var type in CandidateTypes(baseline, current))
                {
                    foreach (var member in type.MemberLines)
                    {
                        if (member.MemberName != baseline.MemberName)
                            continue;
                        if (IsInBaseline(baselineSurface, type, member))
                            continue;
                        note = (member.Kind == baseline.Kind
                            ? "same name exists with other parameters: "
                            : "same name exists as another member: ") + member.FullLine;
                        newLine = member.FullLine;
                        return true;
                    }
                }
                return false;
            case LineKind.PropertyAccessor:
            case LineKind.IndexerAccessor:
                foreach (var type in CandidateTypes(baseline, current))
                {
                    foreach (var member in type.MemberLines)
                    {
                        if (!SameNamedMember(baseline, member))
                            continue;
                        if (member.Kind is LineKind.PropertyAccessor or LineKind.IndexerAccessor)
                        {
                            var sameSlot = baseline.Accessor == "get"
                                ? member.Accessor == "get"
                                : member.Accessor is "set" or "init";
                            if (sameSlot)
                            {
                                note = "same property accessor exists: " + member.FullLine;
                                newLine = member.FullLine;
                                return true;
                            }
                        }
                        else
                        {
                            note = "same name exists as another member: " + member.FullLine;
                            newLine = member.FullLine;
                            return true;
                        }
                    }
                }
                return false;
            default:
                foreach (var type in CandidateTypes(baseline, current))
                {
                    foreach (var member in type.MemberLines)
                    {
                        if (SameNamedMember(baseline, member))
                        {
                            note = "same name exists: " + member.FullLine;
                            newLine = member.FullLine;
                            return true;
                        }
                    }
                }
                return false;
        }
    }

    private static bool SameNamedMember(LineDescriptor baseline, LineDescriptor current)
    {
        if (baseline.Kind == LineKind.IndexerAccessor)
            return current.Kind == LineKind.IndexerAccessor && current.ParamKey == baseline.ParamKey;
        return current.MemberName == baseline.MemberName;
    }

    private static bool IsInBaseline(ApiSurface baselineSurface, SurfaceType currentType, LineDescriptor member)
    {
        if (!baselineSurface.AllTypes.TryGetValue(currentType.Identity, out var baselineType))
            return false;
        return baselineType.MemberLines.Any(m => m.Kind == member.Kind && m.Identity == member.Identity);
    }

    private static bool IsChangedLineInPlace(ApiSurface baseline, ApiSurface current, AcceptedEntry entry)
    {
        if (!baseline.LineByString.TryGetValue(entry.Line, out var oldDescriptor))
            return false;
        if (!current.LineByString.TryGetValue(entry.NewLine, out var newDescriptor))
            return false;
        return BelongsToSameType(oldDescriptor, newDescriptor, current);
    }

    private static bool BelongsToSameType(LineDescriptor baseline, LineDescriptor newLine, ApiSurface current)
    {
        if (baseline.Kind == LineKind.Type)
            return newLine.Kind == LineKind.Type;
        if (baseline.Kind == LineKind.Supertype)
            return newLine.Kind == LineKind.Supertype && newLine.TypeIdentity == baseline.TypeIdentity;
        if (newLine.Kind is LineKind.Type or LineKind.Supertype)
            return false;
        if (newLine.TypeIdentity == baseline.TypeIdentity)
            return true;
        if (!current.Types.TryGetValue(baseline.TypeIdentity, out var type) || type.Kind != TypeKind.Class)
            return false;
        return type.BaseTypes.Any(b => b.Identity == newLine.TypeIdentity);
    }

    private static void AddInterfaceAdditionProblems(
        ApiSurface baseline,
        ApiSurface current,
        HashSet<string> changedNewLines,
        List<string> problems)
    {
        foreach (var (identity, baselineType) in baseline.Types)
        {
            if (baselineType.Kind != TypeKind.Interface)
                continue;
            if (!current.Types.TryGetValue(identity, out var currentType) || currentType.Kind != TypeKind.Interface)
                continue;

            foreach (var member in currentType.MemberLines)
            {
                if (changedNewLines.Contains(member.FullLine))
                    continue;
                if (!baselineType.MemberLines.Any(b => Matches(b, member)))
                    problems.Add($"new member on interface {currentType.DisplayName}: {member.FullLine}");
            }

            foreach (var super in currentType.SupertypeLines)
            {
                if (changedNewLines.Contains(super.FullLine))
                    continue;
                if (!baselineType.SupertypeLines.Any(b => Matches(b, super)))
                    problems.Add($"new supertype on interface {currentType.DisplayName}: {super.FullLine}");
            }
        }
    }

    private static void AddClassAbstractProblems(ApiSurface baseline, ApiSurface current, List<string> problems)
    {
        foreach (var (identity, baselineType) in baseline.Types)
        {
            if (baselineType.Kind != TypeKind.Class)
                continue;
            if (!current.Types.TryGetValue(identity, out var currentType) || currentType.Kind != TypeKind.Class)
                continue;

            var baselineAbstract = EffectiveAbstractMembers(baselineType);
            var currentAbstract = EffectiveAbstractMembers(currentType);
            foreach (var (key, line) in currentAbstract)
            {
                if (!baselineAbstract.ContainsKey(key))
                    problems.Add($"new abstract member of class {currentType.DisplayName}: {line}");
            }
        }
    }

    private static Dictionary<string, string> EffectiveAbstractMembers(SurfaceType type)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var current in Chain(type))
        {
            foreach (var group in current.MemberLines.GroupBy(OverrideKey, StringComparer.Ordinal))
            {
                if (!seen.Add(group.Key))
                    continue;
                if (!group.Any(m => m.IsAbstract))
                    continue;
                foreach (var member in group)
                {
                    if (!member.IsAbstract)
                        continue;
                    var key = AbstractIdentity(member);
                    if (!result.ContainsKey(key))
                        result[key] = member.FullLine;
                }
            }
        }
        return result;
    }

    private static IEnumerable<SurfaceType> Chain(SurfaceType type)
    {
        yield return type;
        foreach (var baseType in type.BaseTypes)
            yield return baseType;
    }

    private static string OverrideKey(LineDescriptor member)
    {
        switch (member.Kind)
        {
            case LineKind.PropertyAccessor:
                return "prop:" + member.MemberName;
            case LineKind.IndexerAccessor:
                return "indexer:" + member.ParamKey;
            case LineKind.Event:
                return "event:" + member.MemberName;
            case LineKind.Field:
            case LineKind.EnumMember:
                return "field:" + member.MemberName;
            default:
                return member.Identity;
        }
    }

    private static string AbstractIdentity(LineDescriptor member)
    {
        if (member.Kind is LineKind.PropertyAccessor or LineKind.IndexerAccessor)
            return "prop:" + member.MemberName
                + (member.Kind == LineKind.IndexerAccessor ? "[" + member.ParamKey + "]" : "")
                + ":" + member.Accessor;
        return member.Identity;
    }
}
