using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Logging;

public class LoggerMessageMaskTest : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly ClientRecorder _client = new();
    private readonly TestClientFactory _clientFactory;
    private readonly FakeTimeProvider _clock = new(Start);

    public LoggerMessageMaskTest() => _clientFactory = new TestClientFactory(_client);

    [Theory]
    [InlineData("dummy-secret-7Qx9\"'\\%2f+/@")]
    [InlineData("dummy-secret-7Qx9")]
    [InlineData("123456789012345678")]
    public async Task EveryLoggerMessageMethodMasksTheToken(string token)
    {
        List<MethodInfo> methods = typeof(FeedLoggerFactory).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static |
                BindingFlags.DeclaredOnly))
            .Where(method => method.GetCustomAttribute<LoggerMessageAttribute>() is not null)
            .ToList();
        Assert.NotEmpty(methods);

        var factory = new FeedLoggerFactory(_clientFactory, new TokenMask(token), _clock);
        try
        {
            ILogger logger = factory.CreateLogger("test");
            foreach (MethodInfo method in methods)
            {
                object? instance = InstanceOf(method, logger);
                object?[] arguments = method.GetParameters()
                    .Select(parameter => Fill(parameter, logger, token))
                    .ToArray();
                method.Invoke(instance, arguments);

                ClientLine line = await _client.NextAsync($"the line of {method.DeclaringType?.Name}.{method.Name}");
                Assert.Empty(TokenForms.In(line.Text, token));
                Assert.Empty(TokenForms.In(line.StateText, token));
                Assert.Empty(TokenForms.In(line.State.ToString() ?? string.Empty, token));
                var received = Assert.IsAssignableFrom<IReadOnlyList<KeyValuePair<string, object?>>>(line.State);
                // an exception goes only to its own place: in the text of a line nothing would shorten it
                Assert.DoesNotContain("outer ", line.Text, StringComparison.Ordinal);
                Assert.DoesNotContain(received, pair => pair.Value is Exception);
                foreach (var pair in received)
                {
                    string? rendered = pair.Value switch
                    {
                        null => null,
                        string value => value,
                        Exception value => value.ToString(),
                        _ => pair.Value.ToString()
                    };
                    if (rendered is not null)
                        Assert.Empty(TokenForms.In(rendered, token));
                }

                ParameterInfo[] parameters = method.GetParameters();
                foreach (ParameterInfo parameter in parameters)
                {
                    // the values did arrive, so that the checks above looked at something
                    if (parameter.ParameterType == typeof(string) || (parameter.ParameterType == typeof(long) && long.TryParse(token, out _)))
                    {
                        Assert.Equal(
                            TokenMask.Token,
                            received.Single(pair => string.Equals(pair.Key, parameter.Name, StringComparison.OrdinalIgnoreCase)).Value);
                    }
                }

                Assert.Equal(parameters.Any(each => each.ParameterType == typeof(Exception)), line.Exception is not null);
                if (line.Exception is not null)
                {
                    foreach (Exception each in TokenForms.Reachable(line.Exception))
                    {
                        Assert.Empty(TokenForms.In(each.ToString(), token));
                        Assert.Empty(TokenForms.In(each.Message, token));
                        Assert.Empty(TokenForms.In(each.StackTrace ?? string.Empty, token));
                    }
                }
            }
        }
        finally
        {
            await factory.CloseAsync(TimeSpan.FromSeconds(5)).OrHang("the close");
        }
    }

    public void Dispose()
    {
        _clientFactory.Dispose();
        GC.SuppressFinalize(this);
    }

    private static object? InstanceOf(MethodInfo method, ILogger logger)
    {
        if (method.IsStatic)
            return null;
        Type type = method.DeclaringType
            ?? throw new InvalidOperationException($"The method {method.Name} has no declaring type.");
        ConstructorInfo? constructor = type.GetConstructor(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            new[] { typeof(ILogger) },
            null);
        if (constructor is null)
            throw new InvalidOperationException($"The test cannot create an instance of {type}.");
        return constructor.Invoke(new object[] { logger });
    }

    private static object? Fill(ParameterInfo parameter, ILogger logger, string token)
    {
        Type type = parameter.ParameterType;
        if (type == typeof(ILogger))
            return logger;
        if (type == typeof(string))
            return token;
        if (type == typeof(Exception))
            return new InvalidOperationException("outer " + token, new ArgumentException("inner " + token));
        if (type == typeof(int))
            return 1;
        if (type == typeof(long))
            return long.TryParse(token, out long number) ? number : 1L;
        if (type == typeof(bool))
            return true;
        if (type == typeof(TimeSpan))
            return TimeSpan.FromSeconds(1);
        if (type == typeof(Guid))
            return Guid.Empty;
        if (type == typeof(Oddin.OddsFeedSdk.Common.URN))
            return new Oddin.OddsFeedSdk.Common.URN("od:match:1");
        throw new InvalidOperationException(
            $"The test cannot fill parameter '{parameter.Name}' of type {type} of {parameter.Member}.");
    }
}
