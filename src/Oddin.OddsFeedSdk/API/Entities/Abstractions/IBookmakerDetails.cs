namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>The details of the bookmaker the feed is read for.</summary>
public interface IBookmakerDetails
{
    /// <summary>When the access token expires.</summary>
    DateTime ExpireAt { get; }

    /// <summary>The id of the bookmaker.</summary>
    int BookmakerId { get; }

    /// <summary>The virtual host of the bookmaker.</summary>
    string VirtualHost { get; }
}
