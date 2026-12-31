namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>
/// Whether a competitor or player is flagged as underage. The feed encodes it
/// as -1 (unknown), 0 (no) and 1 (yes); anything else reads as <see cref="Unknown"/>.
/// </summary>
public enum UnderageStatus
{
    /// <summary>The underage status is unknown.</summary>
    Unknown = -1,

    /// <summary>The competitor or player is not underage.</summary>
    No = 0,

    /// <summary>The competitor or player is underage.</summary>
    Yes = 1
}
