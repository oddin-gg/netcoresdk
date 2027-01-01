using System.Collections.ObjectModel;
using System.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Oddin.OddsFeedSdk.TestFakes;

/// <summary>
/// A stand-in for the odds-feed REST API, on HTTPS with the certificate of <see cref="TestCertificates"/>.
/// The first of these that has an answer gives it: the outage, a refusal of a recovery request,
/// <see cref="RespondWith"/>, <see cref="Respond(string, Reply[])"/>, the vendored fixtures.
/// </summary>
public sealed class FakeRestServer : IAsyncDisposable
{
    private const string NotFoundFixture = "rest/error/not_found.xml";

    private static readonly Reply NotFound = new(404, Fixtures.Read(NotFoundFixture));
    private static readonly Reply Accepted = new(202, string.Empty);
    private static readonly Route[] Routes = BuildRoutes();

    private readonly WebApplication _app;
    private readonly TimeSpan _disposeTimeout;
    private readonly ConnectionTracker _connections;
    private readonly object _lock = new();
    private readonly List<RecordedRequest> _requests = new();
    private readonly List<RecordedRequest> _inWork = new();
    private readonly List<Waiter> _waiters = new();
    private readonly Dictionary<string, Script> _overrides = new(StringComparer.Ordinal);
    private readonly List<Refusal> _refusals = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationToken _shutdownToken;
    private volatile Reply? _outage;
    private volatile Func<RecordedRequest, Reply?>? _hook;
    private TaskCompletionSource _stallGate = NewSignal();
    private TaskCompletionSource _idle = NewSignal();
    private int _inFlight;
    private int _mostInFlight;
    private int _refused;
    private int _disposed;

    private FakeRestServer(WebApplication app, TimeSpan disposeTimeout, ConnectionTracker connections)
    {
        _app = app;
        _disposeTimeout = disposeTimeout;
        _connections = connections;
        _shutdownToken = _shutdown.Token;
    }

    public string ApiHost { get; private set; } = string.Empty;

    public int RecoveriesRefused => Volatile.Read(ref _refused);

    /// <summary>The client connections open at the server now.</summary>
    public int OpenConnections => _connections.Open;

    /// <summary>The most requests the fake was handling at the same time.</summary>
    public int MostInFlight
    {
        get
        {
            lock (_lock)
                return _mostInFlight;
        }
    }

    /// <summary>Completes when no client connection is open; immediately when none is.</summary>
    public Task WaitForNoConnectionsAsync() => _connections.WaitForNone();

    public static Task<FakeRestServer> StartAsync(TimeSpan? disposeTimeout = null) =>
        StartAsync(TestCertificates.ServerCertificate, disposeTimeout);

    internal static async Task<FakeRestServer> StartAsync(
        X509Certificate2 serverCertificate,
        TimeSpan? disposeTimeout = null)
    {
        var connections = new ConnectionTracker();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("https://127.0.0.1:0");
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.ConfigureHttpsDefaults(https => https.ServerCertificate = serverCertificate);
            options.ConfigureEndpointDefaults(listenOptions =>
                listenOptions.Use(next => async connection =>
                {
                    connections.Opened();
                    try
                    {
                        await next(connection).ConfigureAwait(false);
                    }
                    finally
                    {
                        connections.Closed();
                    }
                }));
        });
        var app = builder.Build();
        var server = new FakeRestServer(app, disposeTimeout ?? TimeSpan.FromSeconds(5), connections);
        app.Run(server.HandleAsync);
        var started = false;
        try
        {
            await app.StartAsync();
            started = true;
        }
        finally
        {
            if (!started)
                await app.DisposeAsync();
        }

        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
        var address = addresses.Addresses.Single();
        server.ApiHost = $"127.0.0.1:{new Uri(address).Port}";
        return server;
    }

    public void Respond(string path, int status, string body) => Respond(path, new Reply(status, body));

    /// <summary>Answers this exact path, for any method, with these replies in turn; the last one repeats.</summary>
    public void Respond(string path, params Reply[] inTurn)
    {
        if (inTurn is null || inTurn.Length == 0)
            throw new ArgumentException($"no replies for {path}", nameof(inTurn));
        lock (_lock)
            _overrides[path] = new Script(inTurn);
    }

    /// <summary>
    /// Asks this function for the reply to every request; null leaves the request to the other rules.
    /// It runs on the threads of the requests, so it must be thread-safe and quick. The request is recorded
    /// after it, once its reply is certain. If it throws, the reply is a 500 whose message is the text of the
    /// exception. An outage or a refusal in force answers without calling it; one that starts while it runs
    /// answers instead of it.
    /// </summary>
    public void RespondWith(Func<RecordedRequest, Reply?>? decide) => _hook = decide;

    public void RefuseRecovery(string producer, int status, int times) =>
        Refuse($"/v1/{producer}/recovery/initiate_request", status, times);

    public void RefuseRecovery(string producer, int status) =>
        Refuse($"/v1/{producer}/recovery/initiate_request", status, -1);

    public void RefuseEventOddsRecovery(string producer, string eventId, int status, int times) =>
        Refuse($"/v1/{producer}/odds/events/{eventId}/initiate_request", status, times);

    public void RefuseEventStatefulRecovery(string producer, string eventId, int status, int times) =>
        Refuse($"/v1/{producer}/stateful_messages/events/{eventId}/initiate_request", status, times);

    public void AcceptRecoveries()
    {
        lock (_lock)
            _refusals.Clear();
    }

    public void StartOutage(int status) =>
        _outage = new Reply(status, ErrorBody(status, "outage", "the fake REST server is down"));

    public void EndOutage() => _outage = null;

    public IReadOnlyList<RecordedRequest> Requests()
    {
        lock (_lock)
            return _requests.ToArray();
    }

    public async Task<RecordedRequest> AwaitRequestAsync(string method, string path)
    {
        var matching = await AwaitRequestsAsync(method, path, 1);
        return matching[0];
    }

    public async Task<IReadOnlyList<RecordedRequest>> AwaitRequestsAsync(string method, string path, int count)
    {
        Waiter? waiter = null;
        IReadOnlyList<RecordedRequest>? ready = null;
        lock (_lock)
        {
            var matching = Matching(method, path);
            if (matching.Count >= count)
                ready = matching;
            else
            {
                waiter = new Waiter(method, path, count);
                _waiters.Add(waiter);
            }
        }
        if (ready is not null)
            return ready;
        try
        {
            return await waiter!.Completion.Task.OrHang($"{method} {path}");
        }
        catch (TimeoutException e)
        {
            lock (_lock)
                _waiters.Remove(waiter!);
            throw new TimeoutException($"{e.Message}; the fake received {DescribeRequests()}", e);
        }
    }

    /// <summary>Ends the stall of every request that has come; a later request stalls anew.</summary>
    public void ReleaseStalls()
    {
        TaskCompletionSource released;
        lock (_lock)
        {
            released = _stallGate;
            _stallGate = NewSignal();
        }
        released.TrySetResult();
    }

    /// <summary>Ends stalls and delays, lets the requests in work finish and stops the server in every case.</summary>
    /// <exception cref="InvalidOperationException">A request did not finish in time.</exception>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        // The gate stays open: a request that comes now does not stall anew.
        lock (_lock)
            _stallGate.TrySetResult();
        await _shutdown.CancelAsync();
        IReadOnlyList<RecordedRequest>? still = null;
        try
        {
            await WaitForIdleAsync().OrHang("the requests in work", _disposeTimeout);
        }
        catch (TimeoutException)
        {
            lock (_lock)
                still = _inWork.ToArray();
        }
        await StopServerAsync();
        _shutdown.Dispose();
        if (still is not null)
            throw new InvalidOperationException(
                "still calling the fake: " + string.Join(", ", still.Select(r => $"{r.Method} {r.Path}")));
    }

    private void Refuse(string path, int status, int times)
    {
        if (times <= 0 && times != -1)
            throw new ArgumentException($"refusing {path} {times} times", nameof(times));
        var body = ErrorBody(status, "recovery", "the fake REST server refused the recovery request");
        lock (_lock)
            _refusals.Add(new Refusal(path, new Reply(status, body), times));
    }

    private async Task HandleAsync(HttpContext context)
    {
        var method = context.Request.Method;
        var path = context.Request.Path.Value ?? "/";
        var query = context.Request.QueryString.HasValue ? context.Request.QueryString.Value![1..] : null;
        var rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget ?? path;
        var request = new RecordedRequest(method, path, query, rawTarget, ReadHeaders(context.Request.Headers));
        lock (_lock)
        {
            if (_inFlight == 0)
                _idle = NewSignal();
            _inFlight++;
            if (_inFlight > _mostInFlight)
                _mostInFlight = _inFlight;
            _inWork.Add(request);
        }
        try
        {
            var (reply, stallGate) = Take(request);

            if (reply.AfterTask is { } after)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                    context.RequestAborted,
                    _shutdownToken);
                try
                {
                    await after.WaitAsync(linked.Token);
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested)
                {
                    // Without this the client would get an empty 200.
                    context.Abort();
                    return;
                }
            }

            if (reply.Never)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                    context.RequestAborted,
                    _shutdownToken);
                var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    await never.Task.WaitAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested)
                {
                    context.Abort();
                    return;
                }
            }

            if (reply.CloseBeforeStatus)
            {
                context.Abort();
                return;
            }

            try
            {
                await WriteAsync(context, reply, stallGate);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
            }
            catch (IOException) when (context.RequestAborted.IsCancellationRequested)
            {
            }
        }
        finally
        {
            TaskCompletionSource? idle = null;
            lock (_lock)
            {
                _inWork.Remove(request);
                _inFlight--;
                if (_inFlight == 0)
                    idle = _idle;
            }
            idle?.TrySetResult();
        }
    }

    // The reply is chosen and the request recorded in one step, after the function of the test has run.
    // So the replies of a script go out in the order of the recorded requests, and a test that has seen a
    // request can change the rules without changing its reply. An outage or a refusal in force when the
    // request comes answers it without the function; one started while the function runs still wins.
    private (Reply Reply, Task StallGate) Take(RecordedRequest request)
    {
        lock (_lock)
        {
            if ((_outage ?? RefusalFor(request)) is { } reply)
                return (reply, Record(request));
        }
        // The function of the test runs outside the lock.
        Reply? decided;
        try
        {
            decided = _hook?.Invoke(request);
        }
        catch (Exception error)
        {
            decided = new Reply(500, ErrorBody(500, "respond_with", error.Message));
        }
        lock (_lock)
            return (_outage ?? RefusalFor(request) ?? decided ?? Answer(request), Record(request));
    }

    private Task Record(RecordedRequest request)
    {
        _requests.Add(request);
        foreach (var waiter in TakeWaiters())
            waiter.Completion.TrySetResult(waiter.Result!);
        return _stallGate.Task;
    }

    private static async Task WriteAsync(HttpContext context, Reply reply, Task stallGate)
    {
        var body = Encoding.UTF8.GetBytes(reply.Body);
        context.Response.StatusCode = reply.Status;
        context.Response.ContentType = "application/xml";
        foreach (var header in reply.Headers)
            context.Response.Headers[header.Key] = header.Value;
        if (body.Length == 0)
        {
            context.Response.ContentLength = 0;
            return;
        }
        context.Response.ContentLength = body.Length;
        if (reply.CutOff)
        {
            // Kestrel drops the connection when the handler ends before the promised length.
            await context.Response.Body.WriteAsync(body.AsMemory(0, body.Length / 2), context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            return;
        }
        if (reply.Stall)
        {
            await context.Response.Body.WriteAsync(body.AsMemory(0, body.Length / 2), context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            try
            {
                await stallGate.WaitAsync(context.RequestAborted);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                return;
            }
            await context.Response.Body.WriteAsync(
                body.AsMemory(body.Length / 2),
                context.RequestAborted);
            return;
        }
        await context.Response.Body.WriteAsync(body, context.RequestAborted);
    }

    private Reply? RefusalFor(RecordedRequest request)
    {
        if (!string.Equals(request.Method, "POST", StringComparison.Ordinal))
            return null;
        lock (_lock)
        {
            foreach (var refusal in _refusals)
            {
                if (string.Equals(refusal.Path, request.Path, StringComparison.Ordinal) && refusal.Take())
                {
                    Interlocked.Increment(ref _refused);
                    return refusal.Reply;
                }
            }
        }
        return null;
    }

    private Reply Answer(RecordedRequest request)
    {
        lock (_lock)
        {
            if (_overrides.TryGetValue(request.Path, out var script))
                return script.Next();
        }
        if (!string.Equals(request.Method, "GET", StringComparison.Ordinal))
            return Accepted;
        foreach (var route in Routes)
        {
            if (route.Pattern.IsMatch(request.Path))
                return route.Reply;
        }
        return NotFound;
    }

    private List<RecordedRequest> Matching(string method, string path)
    {
        var matching = new List<RecordedRequest>();
        foreach (var request in _requests)
        {
            if (string.Equals(request.Method, method, StringComparison.Ordinal)
                && string.Equals(request.Path, path, StringComparison.Ordinal))
                matching.Add(request);
        }
        return matching;
    }

    private List<Waiter> TakeWaiters()
    {
        var satisfied = new List<Waiter>();
        for (var i = _waiters.Count - 1; i >= 0; i--)
        {
            var waiter = _waiters[i];
            var matching = Matching(waiter.Method, waiter.Path);
            if (matching.Count >= waiter.Count)
            {
                waiter.Result = matching;
                satisfied.Add(waiter);
                _waiters.RemoveAt(i);
            }
        }
        return satisfied;
    }

    private string DescribeRequests()
    {
        lock (_lock)
        {
            if (_requests.Count == 0)
                return "nothing";
            return string.Join(", ", _requests.Select(r => $"{r.Method} {r.Path}"));
        }
    }

    private async Task WaitForIdleAsync()
    {
        while (true)
        {
            Task signal;
            lock (_lock)
            {
                if (_inFlight == 0)
                    return;
                signal = _idle.Task;
            }
            await signal;
        }
    }

    private async Task StopServerAsync()
    {
        try
        {
            await _app.StopAsync(new CancellationToken(canceled: true));
        }
        catch (OperationCanceledException)
        {
        }
        await _app.DisposeAsync();
    }

    private static ReadOnlyDictionary<string, IReadOnlyList<string>> ReadHeaders(IHeaderDictionary headers)
    {
        var recorded = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var header in headers)
            recorded[header.Key.ToLowerInvariant()] = header.Value.Select(v => v ?? string.Empty).ToArray();
        return new ReadOnlyDictionary<string, IReadOnlyList<string>>(recorded);
    }

    // The body of every error the fake makes itself; the code is the status text, underscored.
    private static string ErrorBody(int status, string action, string message)
    {
        var phrase = ReasonPhrases.GetReasonPhrase(status);
        if (string.IsNullOrEmpty(phrase))
            throw new ArgumentException($"no status text for {status}", nameof(status));
        var code = Regex.Replace(phrase.ToUpperInvariant(), "[^A-Z0-9]+", "_");
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <response response_code="{code}">
                <action>{SecurityElement.Escape(action)}</action>
                <message>{SecurityElement.Escape(message)}</message>
            </response>
            """;
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Route[] BuildRoutes() =>
    [
        RouteOf("/v1/users/whoami", "rest/whoami/bookmaker_details.xml"),
        RouteOf("/v1/descriptions/producers", "rest/producers/producers.xml"),
        RouteOf("/v1/descriptions/void_reasons", "rest/void_reasons/void_reasons.xml"),
        RouteOf("/v1/descriptions/heroes", "rest/heroes/heroes.xml"),
        RouteOf("/v1/descriptions/{lang}/markets", "rest/markets/market_descriptions.xml"),
        RouteOf("/v1/descriptions/{lang}/markets/{id}/variants/{id}", "rest/markets/market_descriptions.xml"),
        RouteOf("/v1/descriptions/{lang}/match_status", "rest/match_status/match_status_descriptions.xml"),
        RouteOf("/v1/sports/{lang}/sports", "rest/sports/sports.xml"),
        RouteOf("/v1/sports/{lang}/sports/{id}/tournaments", "rest/sport_tournaments/sport_tournaments.xml"),
        RouteOf("/v1/sports/{lang}/tournaments/{id}/info", "rest/tournament_info/tournament_info.xml"),
        RouteOf("/v1/sports/{lang}/sport_events/{id}/summary", "rest/match_summary/match_summary.xml"),
        RouteOf("/v1/sports/{lang}/sport_events/{id}/fixture", "rest/fixtures_fixture/fixtures_fixture.xml"),
        RouteOf("/v1/sports/{lang}/fixtures/changes", "rest/fixture_changes/fixture_changes.xml"),
        RouteOf("/v1/sports/{lang}/schedules/{id}/schedule", "rest/schedule/schedule.xml"),
        RouteOf("/v1/sports/{lang}/competitors/{id}/profile", "rest/competitor/competitor_profile.xml"),
        RouteOf("/v1/sports/{lang}/players/{id}/profile", "rest/player/player_profile.xml"),
        RouteOf("/v1/replay", "rest/replay_content/replay_set_content.xml"),
        RouteOf("/v1/replay/status", "rest/replay_status/player_status.xml"),
    ];

    private static Route RouteOf(string template, string fixture)
    {
        var marked = template
            .Replace("{lang}", "\u0001", StringComparison.Ordinal)
            .Replace("{id}", "\u0002", StringComparison.Ordinal);
        var pattern = "^" + Regex.Escape(marked)
            .Replace("\u0001", "[a-z]{2}", StringComparison.Ordinal)
            .Replace("\u0002", "[^/]+", StringComparison.Ordinal) + "$";
        return new Route(new Regex(pattern, RegexOptions.CultureInvariant), new Reply(200, Fixtures.Read(fixture)));
    }

    private sealed class ConnectionTracker
    {
        private readonly object _lock = new();
        private int _open;
        private TaskCompletionSource _none = Completed();

        internal int Open
        {
            get
            {
                lock (_lock)
                    return _open;
            }
        }

        internal Task WaitForNone()
        {
            lock (_lock)
                return _none.Task;
        }

        internal void Opened()
        {
            lock (_lock)
            {
                if (_open == 0)
                    _none = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _open++;
            }
        }

        internal void Closed()
        {
            TaskCompletionSource? signal = null;
            lock (_lock)
            {
                _open--;
                if (_open == 0)
                    signal = _none;
            }

            signal?.TrySetResult();
        }

        private static TaskCompletionSource Completed()
        {
            var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.SetResult();
            return source;
        }
    }

    private sealed class Waiter
    {
        public Waiter(string method, string path, int count)
        {
            Method = method;
            Path = path;
            Count = count;
        }

        public string Method { get; }

        public string Path { get; }

        public int Count { get; }

        public IReadOnlyList<RecordedRequest>? Result { get; set; }

        public TaskCompletionSource<IReadOnlyList<RecordedRequest>> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Refusal
    {
        private int _left;

        public Refusal(string path, Reply reply, int left)
        {
            Path = path;
            Reply = reply;
            _left = left;
        }

        public string Path { get; }

        public Reply Reply { get; }

        public bool Take()
        {
            if (_left < 0)
                return true;
            if (_left == 0)
                return false;
            _left--;
            return true;
        }
    }

    private sealed class Script
    {
        private readonly Reply[] _replies;
        private int _taken;

        public Script(Reply[] replies) => _replies = replies;

        public Reply Next() => _replies[Math.Min(_taken++, _replies.Length - 1)];
    }

    private sealed class Route
    {
        public Route(Regex pattern, Reply reply)
        {
            Pattern = pattern;
            Reply = reply;
        }

        public Regex Pattern { get; }

        public Reply Reply { get; }
    }
}
