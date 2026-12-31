namespace Oddin.OddsFeedSdk.TestFakes;

/// <summary>One answer: a status, a body, headers, a wait before it starts and a broken body.</summary>
public sealed class Reply
{
    private readonly Dictionary<string, string> _headers;

    public Reply(int status, string body)
        : this(
            status,
            body,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            null,
            false,
            false,
            false,
            false)
    {
    }

    private Reply(
        int status,
        string body,
        Dictionary<string, string> headers,
        Task? after,
        bool stall,
        bool cutOff,
        bool never,
        bool closeBeforeStatus)
    {
        Status = status;
        Body = body;
        _headers = headers;
        AfterTask = after;
        Stall = stall;
        CutOff = cutOff;
        Never = never;
        CloseBeforeStatus = closeBeforeStatus;
    }

    public int Status { get; }

    public string Body { get; }

    public IReadOnlyDictionary<string, string> Headers => _headers;

    internal Task? AfterTask { get; }

    internal bool Stall { get; }

    internal bool CutOff { get; }

    internal bool Never { get; }

    internal bool CloseBeforeStatus { get; }

    public Reply WithHeader(string name, string value)
    {
        var headers = new Dictionary<string, string>(_headers, StringComparer.OrdinalIgnoreCase) { [name] = value };
        return new Reply(Status, Body, headers, AfterTask, Stall, CutOff, Never, CloseBeforeStatus);
    }

    /// <summary>Starts the answer only once this task has ended.</summary>
    public Reply After(Task release)
    {
        ArgumentNullException.ThrowIfNull(release);
        return new Reply(Status, Body, CopyHeaders(), release, Stall, CutOff, Never, CloseBeforeStatus);
    }

    /// <summary>Sends half of the body and waits for <see cref="FakeRestServer.ReleaseStalls"/>.</summary>
    public Reply StallingMidBody() => new(Status, Body, CopyHeaders(), AfterTask, true, CutOff, Never, CloseBeforeStatus);

    /// <summary>Promises the whole body, sends half of it and drops the connection.</summary>
    public Reply CutOffMidBody() => new(Status, Body, CopyHeaders(), AfterTask, Stall, true, Never, CloseBeforeStatus);

    /// <summary>Accepts the request and never sends an answer.</summary>
    public Reply NeverComes() => new(Status, Body, CopyHeaders(), AfterTask, Stall, CutOff, true, CloseBeforeStatus);

    /// <summary>Closes the connection after the request without sending a status line.</summary>
    public Reply ClosesBeforeStatus() => new(Status, Body, CopyHeaders(), AfterTask, Stall, CutOff, Never, true);

    private Dictionary<string, string> CopyHeaders() =>
        new(_headers, StringComparer.OrdinalIgnoreCase);
}
