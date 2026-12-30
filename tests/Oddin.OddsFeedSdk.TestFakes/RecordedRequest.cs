namespace Oddin.OddsFeedSdk.TestFakes;

/// <summary>One request the fake received, as the client sent it.</summary>
public sealed class RecordedRequest
{
    internal RecordedRequest(string method, string path, string? query, IReadOnlyDictionary<string, string> headers)
    {
        Method = method;
        Path = path;
        Query = query;
        Headers = headers;
    }

    public string Method { get; }

    public string Path { get; }

    public string? Query { get; }

    public IReadOnlyDictionary<string, string> Headers { get; }
}
