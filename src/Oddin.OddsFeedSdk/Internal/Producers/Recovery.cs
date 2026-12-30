namespace Oddin.OddsFeedSdk.Internal.Producers;

/// <summary>The last recovery of a producer, as the client sees it.</summary>
internal sealed record Recovery(long After, long Timestamp, long RequestId, int? NodeId, bool Successful);
