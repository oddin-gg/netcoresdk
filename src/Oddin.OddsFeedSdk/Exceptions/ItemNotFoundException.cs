namespace Oddin.OddsFeedSdk.Exceptions;

/// <summary>Exception when an item is not found</summary>
public class ItemNotFoundException : SdkException
{
    public ItemNotFoundException(string? id, string message)
        : base(message) =>
        Id = id;

    public ItemNotFoundException(string? id, string message, Exception innerException)
        : base(message, innerException) =>
        Id = id;

    /// <summary>The id of the item that was not found, or null when it is not known.</summary>
    public string? Id { get; }
}
