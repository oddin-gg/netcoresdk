namespace Oddin.OddsFeedSdk.API.Entities;

/// <summary>The format of a sport.</summary>
public class SportFormat
{
    private SportFormat(string value)
    {
        Value = value;
    }

    /// <summary>The value of the format as the API names it.</summary>
    public string Value { get; }

    /// <summary>The classic format.</summary>
    public static SportFormat Classic { get; } = new("classic");

    /// <summary>The race format.</summary>
    public static SportFormat Race { get; } = new("race");

    /// <summary>The unknown format.</summary>
    public static SportFormat Unknown { get; } = new("unknown");

    /// <summary>The value of the format.</summary>
    public override string ToString()
    {
        return Value;
    }

    /// <summary>Whether the format is a race.</summary>
    public bool IsRace() => Value == SportFormat.Race.Value;

    /// <summary>Whether the format is classic.</summary>
    public bool IsClassic() => Value == SportFormat.Classic.Value;

    /// <summary>Whether the format is unknown.</summary>
    public bool IsUnknown() => Value == SportFormat.Unknown.Value;
}
