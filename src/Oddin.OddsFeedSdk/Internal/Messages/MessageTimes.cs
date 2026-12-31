namespace Oddin.OddsFeedSdk.Internal.Messages;

/// <summary>The times a message carries, in epoch milliseconds; a missing sent time falls back to the created one.</summary>
internal readonly record struct MessageTimes(long Created, long? Sent, long Received);
