using System.Globalization;

namespace Oddin.OddsFeedSdk.Common;

/// <summary>An identifier of a feed entity, written as <c>prefix:type:id</c>.</summary>
public class URN
{
    /// <summary>The type of a match.</summary>
    public const string TypeMatch = "match";

    /// <summary>The type of a tournament.</summary>
    public const string TypeTournament = "tournament";

    /// <summary>The type of a player.</summary>
    public const string TypePlayer = "player";

    /// <summary>Creates a URN from its parts.</summary>
    public URN(string prefix, string type, long id)
    {
        Prefix = prefix;
        Type = type;
        Id = id;
    }

    /// <summary>Parses a URN written as <c>prefix:type:id</c>.</summary>
    /// <exception cref="ArgumentNullException">When <paramref name="urn"/> is null.</exception>
    /// <exception cref="ArgumentException">When <paramref name="urn"/> is not a valid URN.</exception>
    public URN(string urn)
    {
        ArgumentNullException.ThrowIfNull(urn);

        if (TryParseUrn(urn, out var prefix, out var type, out var id) == false)
            throw new ArgumentException(
                $"Given argument {nameof(urn)} of type {typeof(string).Name} is not a valid {typeof(URN).Name}!");

        Prefix = prefix;
        Type = type;
        Id = id;
    }

    /// <summary>The prefix of the URN.</summary>
    public string Prefix { get; }

    /// <summary>The type of the URN.</summary>
    public string Type { get; }

    /// <summary>The numeric id of the URN.</summary>
    public long Id { get; }

    /// <inheritdoc />
    public override string ToString()
        => string.Create(CultureInfo.CurrentCulture, $"{Prefix}:{Type}:{Id}");

    internal static bool TryParseUrn(string urnString, out string prefix, out string type, out long id)
    {
        prefix = string.Empty;
        type = string.Empty;
        id = 0;

        var urnSplit = urnString.Split(":", StringSplitOptions.RemoveEmptyEntries);
        if (urnSplit.Length != 3)
            return false;

        if (long.TryParse(urnSplit[2], NumberStyles.Integer, CultureInfo.CurrentCulture, out id) == false
            || id <= 0)
            return false;

        prefix = urnSplit[0];
        type = urnSplit[1];
        return true;
    }

    /// <inheritdoc />
    public override bool Equals(object? obj)
        => obj is URN uRN &&
           Prefix == uRN.Prefix &&
           Type == uRN.Type &&
           Id == uRN.Id;

    /// <inheritdoc />
    public override int GetHashCode()
        => HashCode.Combine(Prefix, Type, Id);

    /// <summary>Returns the URN in its written form.</summary>
    public static implicit operator string(URN urn) => urn.ToString();

    /// <summary>Whether both URNs have the same prefix, type and id.</summary>
    public static bool operator ==(URN? firstUrn, URN? secondUrn)
    {
        if (firstUrn is null)
        {
            if (secondUrn is null)
                return true;

            return false;
        }

        return firstUrn.Equals(secondUrn);
    }

    /// <summary>Whether the URNs differ.</summary>
    public static bool operator !=(URN? firstUrn, URN? secondUrn)
        => firstUrn == secondUrn == false;
}
