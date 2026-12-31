namespace Oddin.OddsFeedSdk.TestFakes;

/// <summary>One request the fake received, as the client sent it.</summary>
public sealed class RecordedRequest
{
    internal RecordedRequest(
        string method,
        string path,
        string? query,
        string rawTarget,
        IReadOnlyDictionary<string, IReadOnlyList<string>> headers)
    {
        Method = method;
        Path = path;
        Query = query;
        RawTarget = rawTarget;
        Headers = headers;
    }

    public string Method { get; }

    public string Path { get; }

    public string? Query { get; }

    /// <summary>The request target as it arrived on the wire, before any decoding.</summary>
    public string RawTarget { get; }

    public IReadOnlyDictionary<string, IReadOnlyList<string>> Headers { get; }
}
