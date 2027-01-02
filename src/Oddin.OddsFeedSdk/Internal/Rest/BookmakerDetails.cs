using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Rest;

/// <summary>The bookmaker details the API answered.</summary>
internal sealed record BookmakerDetails(DateTime ExpireAt, int BookmakerId, string VirtualHost) : IBookmakerDetails;
