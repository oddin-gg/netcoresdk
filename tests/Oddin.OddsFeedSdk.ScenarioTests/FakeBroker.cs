using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>RabbitMQ in a container, one for the whole run; a test takes its own part with <see cref="OpenAsync"/>.</summary>
public sealed class FakeBroker : IAsyncLifetime
{
    private const string Image =
        "rabbitmq:4.3.6-management@sha256:cdf40d8cb363d145e377ed88d59696a42386ffe54b30125f10eb128b862eea95";
    internal const string ManagementUser = "management";
    private static readonly UnixFileModes ReadAll =
        UnixFileModes.UserRead | UnixFileModes.GroupRead | UnixFileModes.OtherRead;

    private readonly string _managementPassword = Guid.NewGuid().ToString("N");
    private readonly ConcurrentDictionary<string, string> _tokens = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _refusingLogins = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _refusingVirtualHosts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _refusingResources = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _refusedLogins = new(StringComparer.Ordinal);
    private WebApplication? _login;
    private IContainer? _container;
    private HttpClient? _management;
    private int _lastBookmakerId = 999;
    private int _disposed;

    public async ValueTask InitializeAsync()
    {
        IContainer? container = null;
        try
        {
            _login = await StartLoginAsync();
            var address = _login.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var loginPort = (ushort)new Uri(address).Port;
            await TestcontainersSettings.ExposeHostPortsAsync(loginPort);
            var auth = $"http://host.testcontainers.internal:{loginPort}";
            container = new ContainerBuilder(Image)
                .WithResourceMapping(
                    Utf8(Config(auth)),
                    FilePath.Of("/etc/rabbitmq/rabbitmq.conf"),
                    0,
                    0,
                    ReadAll)
                .WithResourceMapping(
                    Utf8("[rabbitmq_management,rabbitmq_auth_backend_http]."),
                    FilePath.Of("/etc/rabbitmq/enabled_plugins"),
                    0,
                    0,
                    ReadAll)
                .WithResourceMapping(
                    Utf8(TestCertificates.CertificatePem),
                    FilePath.Of("/etc/rabbitmq/tls/cert.pem"),
                    0,
                    0,
                    ReadAll)
                .WithResourceMapping(
                    Utf8(TestCertificates.PrivateKeyPem),
                    FilePath.Of("/etc/rabbitmq/tls/key.pem"),
                    0,
                    0,
                    ReadAll)
                .WithPortBinding(5671, true)
                .WithPortBinding(15672, true)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged(
                    "Server startup complete",
                    wait => wait.WithTimeout(TimeSpan.FromMinutes(2))))
                .Build();
            try
            {
                await container.StartAsync();
            }
            catch (Exception error)
            {
                var log = await ReadLogTailAsync(container);
                throw new InvalidOperationException(
                    $"the broker container did not start: {error.Message}\n{log}",
                    error);
            }
            _container = container;
            _management = new HttpClient
            {
                BaseAddress = new Uri(
                    $"http://{container.Hostname}:{container.GetMappedPublicPort(15672)}/"),
                Timeout = TimeSpan.FromSeconds(30),
            };
            _management.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ManagementUser}:{_managementPassword}")));
        }
        catch
        {
            try
            {
                if (container is not null)
                    await container.DisposeAsync();
            }
            catch (Exception)
            {
            }
            try
            {
                await StopLoginAsync();
            }
            catch (Exception)
            {
            }
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        var errors = new List<Exception>();
        var management = Interlocked.Exchange(ref _management, null);
        management?.Dispose();
        var container = Interlocked.Exchange(ref _container, null);
        if (container is not null)
        {
            try
            {
                await container.DisposeAsync();
            }
            catch (Exception error)
            {
                errors.Add(error);
            }
        }
        try
        {
            await StopLoginAsync();
        }
        catch (Exception error)
        {
            errors.Add(error);
        }
        if (errors.Count > 0)
            throw new AggregateException("disposing the broker failed", errors);
    }

    public async Task<BrokerSpace> OpenAsync(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        if (Volatile.Read(ref _disposed) != 0)
            throw new InvalidOperationException("the broker is disposed");
        var container = _container ?? throw new InvalidOperationException("the broker is not running");
        var id = Interlocked.Increment(ref _lastBookmakerId);
        var virtualHost = "/oddinfeed/" + id.ToString(CultureInfo.InvariantCulture);
        var token = "token-" + Guid.NewGuid().ToString("N");
        _tokens[token] = virtualHost;
        var vhostCreated = false;
        Relay? relay = null;
        try
        {
            await SendCheckedAsync(HttpMethod.Put, $"api/vhosts/{Uri.EscapeDataString(virtualHost)}", new { });
            vhostCreated = true;
            await SendCheckedAsync(
                HttpMethod.Put,
                $"api/exchanges/{Uri.EscapeDataString(virtualHost)}/{BrokerSpace.Exchange}",
                new { type = "topic", durable = true });
            relay = new Relay(container.Hostname, container.GetMappedPublicPort(5671));
            return new BrokerSpace(this, id, virtualHost, token, clock, relay);
        }
        catch
        {
            try
            {
                if (relay is not null)
                    await relay.DisposeAsync();
            }
            catch (Exception)
            {
            }
            if (vhostCreated)
            {
                try
                {
                    await SendCheckedAsync(HttpMethod.Delete, $"api/vhosts/{Uri.EscapeDataString(virtualHost)}");
                }
                catch (Exception)
                {
                }
            }
            _tokens.TryRemove(token, out _);
            throw;
        }
    }

    internal async Task<(int Status, string Body)> SendAsync(
        HttpMethod method,
        string path,
        object? body = null)
    {
        var client = _management ?? throw new InvalidOperationException("the broker is not running");
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, text);
    }

    internal async Task SendCheckedAsync(HttpMethod method, string path, object? body = null)
    {
        var (status, text) = await SendAsync(method, path, body);
        if (status < 200 || status >= 300)
            throw new InvalidOperationException($"{method} {path} answered {status} {text}");
    }

    internal async Task<ExecResult> ExecAsync(string[] command)
    {
        var container = _container ?? throw new InvalidOperationException("the broker is not running");
        return await container.ExecAsync(command);
    }

    internal void ForgetToken(string token) => _tokens.TryRemove(token, out _);

    internal void RegisterToken(string token, string virtualHost) => _tokens[token] = virtualHost;

    internal void RefuseLogin(string token) => _refusingLogins[token] = true;

    internal void RefuseVirtualHost(string token) => _refusingVirtualHosts[token] = true;

    internal void RefuseResources(string token) => _refusingResources[token] = true;

    internal void AllowLogins(string token)
    {
        _refusingLogins[token] = false;
        _refusingVirtualHosts[token] = false;
    }

    internal void AllowResources(string token) => _refusingResources[token] = false;

    internal int RefusedLogins(string token) => _refusedLogins.TryGetValue(token, out int count) ? count : 0;

    private static string Config(string auth)
    {
        return $"""
            listeners.ssl.default = 5671
            ssl_options.certfile = /etc/rabbitmq/tls/cert.pem
            ssl_options.keyfile = /etc/rabbitmq/tls/key.pem
            ssl_options.verify = verify_none
            ssl_options.fail_if_no_peer_cert = false
            auth_backends.1 = http
            auth_http.user_path = {auth}/user
            auth_http.vhost_path = {auth}/vhost
            auth_http.resource_path = {auth}/resource
            auth_http.topic_path = {auth}/topic
            """;
    }

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static async Task<string> ReadLogTailAsync(IContainer container)
    {
        try
        {
            var logs = await container.GetLogsAsync();
            var text = logs.Stdout + logs.Stderr;
            const int tail = 3000;
            return text.Length <= tail ? text : text[^tail..];
        }
        catch (Exception error)
        {
            return $"could not read the container log: {error.Message}";
        }
    }

    private async Task<WebApplication> StartLoginAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.Run(HandleLoginAsync);
        try
        {
            await app.StartAsync();
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private async Task StopLoginAsync()
    {
        var app = Interlocked.Exchange(ref _login, null);
        if (app is null)
            return;
        try
        {
            await app.StopAsync(new CancellationToken(canceled: true));
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    // RabbitMQ's own user store refuses an empty password, which is what the SDK logs in with:
    // its access token as the user name and no password.
    private async Task HandleLoginAsync(HttpContext context)
    {
        var query = context.Request.Query;
        var username = query["username"].ToString();
        var password = query["password"].ToString();
        var virtualHost = query["vhost"].ToString();
        var path = context.Request.Path.Value;
        string answer;
        if (path == "/user")
        {
            if (username == ManagementUser && password == _managementPassword)
                answer = "allow administrator";
            else if (password.Length == 0 && _tokens.ContainsKey(username))
            {
                if (_refusingLogins.TryGetValue(username, out bool refusing) && refusing)
                {
                    _refusedLogins.AddOrUpdate(username, 1, (_, count) => count + 1);
                    answer = "deny";
                }
                else
                {
                    answer = "allow";
                }
            }
            else
            {
                answer = "deny";
            }
        }
        else if (path == "/vhost")
        {
            if (username == ManagementUser)
                answer = "allow";
            else if (_tokens.TryGetValue(username, out var own) && own == virtualHost)
            {
                if (_refusingVirtualHosts.TryGetValue(username, out bool refusing) && refusing)
                {
                    _refusedLogins.AddOrUpdate(username, 1, (_, count) => count + 1);
                    answer = "deny";
                }
                else
                {
                    answer = "allow";
                }
            }
            else
            {
                answer = "deny";
            }
        }
        else if (path is "/resource" or "/topic")
        {
            if (username == ManagementUser || _tokens.ContainsKey(username))
            {
                answer = path == "/resource"
                    && _refusingResources.TryGetValue(username, out bool refusing)
                    && refusing
                    ? "deny"
                    : "allow";
            }
            else
            {
                answer = "deny";
            }
        }
        else
        {
            answer = "deny";
        }
        await context.Response.WriteAsync(answer, context.RequestAborted);
    }
}
