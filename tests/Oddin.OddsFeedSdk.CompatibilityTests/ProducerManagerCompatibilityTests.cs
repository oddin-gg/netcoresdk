using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Managers;
using Oddin.OddsFeedSdk.Managers.Abstractions;
using Xunit;
using ProducersStore = Oddin.OddsFeedSdk.Internal.Producers.Producers;

namespace Oddin.OddsFeedSdk.CompatibilityTests;

public class ProducerManagerCompatibilityTests
{
    private const string ApiHost = "https://api.example.invalid";

    private static readonly ProducerSpec[] Specs =
    [
        new(1, "pre", "Prematch feed", true, "https://api.example.invalid/v1/pre", "prematch", 4320),
        new(2, "live", "Live feed", true, "https://api.example.invalid/v1/live", "live|prematch", 4320),
    ];

    private static readonly ProducerSpec[] InactiveSpecs =
    [
        new(1, "pre", "Prematch feed", false, "https://api.example.invalid/v1/pre", "prematch", 4320),
    ];

    private static readonly string[] PrematchScopes = ["Prematch"];
    private static readonly string[] LivePrematchScopes = ["Live", "Prematch"];
    private static readonly int[] ProducerIds = [1, 2];

    [Fact]
    public void TheSameStepsOn1139And20GiveTheSameOutcome()
    {
        var now = LocalNow();
        var when = now.AddHours(-1);
        var future = now.AddDays(1);
        var tooOld = now.AddDays(-10);
        var oldMessages = RunSteps("1.1.39", when, future, tooOld);
        var currentMessages = RunSteps("2.0", when, future, tooOld);

        Assert.Equal(oldMessages.Keys, currentMessages.Keys);
        foreach (var (name, oldMessage) in oldMessages)
        {
            var currentMessage = currentMessages[name];
            if (name == TooOldCase)
            {
                Assert.Equal(FixedBeforeOldest(oldMessage), FixedBeforeOldest(currentMessage));
            }
            else
            {
                Assert.Equal(oldMessage, currentMessage);
            }
        }
    }

    [Theory]
    [InlineData("1.1.39")]
    [InlineData("2.0")]
    public void AnInactiveProducerIsUnavailableAndDisabled(string version)
    {
        var side = Side.For(version, InactiveSpecs, ApiHost);
        var producer = side.Get(1);

        Assert.False(side.BoolProperty(producer, "IsAvailable"));
        Assert.True(side.BoolProperty(producer, "IsDisabled"));
    }

    private const string TooOldCase = "add too old";
    private const string TooOldMarker = "Timestamp must be greater then ";

    private static string FixedBeforeOldest(string message)
    {
        var at = message.IndexOf(TooOldMarker, StringComparison.Ordinal);
        Assert.True(at >= 0, "the too-old message names the oldest timestamp: " + message);
        return message[..(at + TooOldMarker.Length)];
    }

    private static Dictionary<string, string> RunSteps(
        string version,
        DateTime when,
        DateTime future,
        DateTime tooOld)
    {
        var messages = new Dictionary<string, string>(StringComparer.Ordinal);
        var side = Side.For(version, Specs, ApiHost);

        // every member of a fresh producer except ProcessingQueDelay
        var fresh = side.Get(1);
        Assert.Equal(1, side.IntProperty(fresh, "Id"));
        Assert.Equal("pre", side.StringProperty(fresh, "Name"));
        Assert.Equal("Prematch feed", side.StringProperty(fresh, "Description"));
        Assert.Equal(0L, side.LongProperty(fresh, "LastMessageTimestamp"));
        Assert.True(side.BoolProperty(fresh, "IsAvailable"));
        Assert.False(side.BoolProperty(fresh, "IsDisabled"));
        Assert.True(side.BoolProperty(fresh, "IsProducerDown"));
        Assert.Equal("https://api.example.invalid/v1/pre", side.StringProperty(fresh, "ApiUrl"));
        Assert.Equal(PrematchScopes, side.ProducerScopes(fresh));
        Assert.Equal(0L, side.LongProperty(fresh, "LastProcessedMessageGenTimestamp"));
        Assert.Equal(0L, side.LongProperty(fresh, "TimestampForRecovery"));
        Assert.Equal(4320, side.IntProperty(fresh, "StatefulRecoveryWindowInMinutes"));
        Assert.Null(side.ProducerProperty(fresh, "RecoveryInfo"));
        var live = side.Get(2);
        Assert.Equal(LivePrematchScopes, side.ProducerScopes(live));

        // Exists and Get by name in another case
        Assert.True(side.Exists(1));
        Assert.True(side.Exists(2));
        Assert.False(side.Exists(3));
        Assert.True(side.Exists("PRE"));
        Assert.True(side.Exists("Live"));
        Assert.False(side.Exists("other"));
        Assert.Equal(1, side.IntProperty(side.Get("PRE"), "Id"));
        Assert.Equal(2, side.IntProperty(side.Get("LiVe"), "Id"));
        Assert.Equal(99, side.IntProperty(side.Get("other"), "Id"));
        Assert.Equal(99, side.IntProperty(side.Get(3), "Id"));
        Assert.Same(fresh, side.Get("PRE"));
        Assert.Same(fresh, side.Get(1));
        Assert.Same(fresh, side.Producers[0]);
        Assert.Equal(ProducerIds, side.Producers.Select(producer => side.IntProperty(producer, "Id")).ToArray());

        // DisableProducer: the object already held reads IsDisabled true
        side.DisableProducer(1);
        Assert.True(side.BoolProperty(fresh, "IsDisabled"));
        Assert.True(side.BoolProperty(side.Get(1), "IsDisabled"));
        Assert.False(side.BoolProperty(live, "IsDisabled"));
        side.DisableProducer(0);
        side.DisableProducer(12345);
        Assert.False(side.BoolProperty(live, "IsDisabled"));

        // add and remove a timestamp and read TimestampForRecovery on the object already held
        var held = side.Get(2);
        Assert.Equal(0L, side.LongProperty(held, "TimestampForRecovery"));
        side.AddTimestampBeforeDisconnect(2, when);
        var expected = new DateTimeOffset(when).ToUnixTimeMilliseconds();
        Assert.Equal(expected, side.LongProperty(held, "TimestampForRecovery"));
        Assert.Equal(expected, side.LongProperty(side.Get(2), "TimestampForRecovery"));
        side.RemoveTimestampBeforeDisconnect(2);
        Assert.Equal(0L, side.LongProperty(held, "TimestampForRecovery"));
        side.AddTimestampBeforeDisconnect(12345, when);
        Assert.Equal(0L, side.LongProperty(held, "TimestampForRecovery"));
        side.RemoveTimestampBeforeDisconnect(12345);
        Assert.Equal(0L, side.LongProperty(held, "TimestampForRecovery"));

        // each exception's type and parameter name before Lock
        messages["add id 0"] = AssertException<ArgumentException>(
            () => side.AddTimestampBeforeDisconnect(0, when), null);
        messages["add id -1"] = AssertException<ArgumentException>(
            () => side.AddTimestampBeforeDisconnect(-1, when), null);
        messages["add future"] = AssertException<ArgumentOutOfRangeException>(
            () => side.AddTimestampBeforeDisconnect(1, future), "timestamp");
        messages[TooOldCase] = AssertException<ArgumentOutOfRangeException>(
            () => side.AddTimestampBeforeDisconnect(1, tooOld), "timestamp");
        messages["remove id 0"] = AssertException<ArgumentException>(
            () => side.RemoveTimestampBeforeDisconnect(0), null);
        messages["remove id -1"] = AssertException<ArgumentException>(
            () => side.RemoveTimestampBeforeDisconnect(-1), null);

        // Lock throws when no producer is both available and enabled, and leaves the producers changeable
        var allDisabled = Side.For(version, Specs, ApiHost);
        allDisabled.DisableProducer(1);
        allDisabled.DisableProducer(2);
        messages["lock none"] = AssertException<InvalidOperationException>(() => allDisabled.Lock(), null);
        allDisabled.AddTimestampBeforeDisconnect(1, when);

        // Lock opens the producers; calling it twice is fine; calls after it throw
        var locked = Side.For(version, Specs, ApiHost);
        locked.Lock();
        locked.Lock();
        messages["opened add"] = AssertException<InvalidOperationException>(
            () => locked.AddTimestampBeforeDisconnect(1, when), null);
        messages["opened add id 0"] = AssertException<InvalidOperationException>(
            () => locked.AddTimestampBeforeDisconnect(0, when), null);
        messages["opened add future"] = AssertException<InvalidOperationException>(
            () => locked.AddTimestampBeforeDisconnect(1, future), null);
        messages["opened remove"] = AssertException<InvalidOperationException>(
            () => locked.RemoveTimestampBeforeDisconnect(1), null);
        messages["opened remove id 0"] = AssertException<InvalidOperationException>(
            () => locked.RemoveTimestampBeforeDisconnect(0), null);
        messages["opened disable"] = AssertException<InvalidOperationException>(
            () => locked.DisableProducer(1), null);
        Assert.False(locked.BoolProperty(locked.Get(1), "IsDisabled"));
        return messages;
    }

    [Fact]
    public void TheUnknownProducerIsDisabledIn20Unlike1139()
    {
        var old = Side.For("1.1.39", Specs, ApiHost);
        var current = Side.For("2.0", Specs, ApiHost);
        var oldUnknown = old.Get(999);
        var currentUnknown = current.Get(999);

        Assert.False(old.BoolProperty(oldUnknown, "IsDisabled"));
        Assert.True(current.BoolProperty(currentUnknown, "IsDisabled"));

        // everything else is the same
        Assert.Equal(99, old.IntProperty(oldUnknown, "Id"));
        Assert.Equal(99, current.IntProperty(currentUnknown, "Id"));
        Assert.Equal("Unknown", old.StringProperty(oldUnknown, "Name"));
        Assert.Equal("Unknown", current.StringProperty(currentUnknown, "Name"));
        Assert.Equal("Unknown producer", old.StringProperty(oldUnknown, "Description"));
        Assert.Equal("Unknown producer", current.StringProperty(currentUnknown, "Description"));
        Assert.True(old.BoolProperty(oldUnknown, "IsAvailable"));
        Assert.True(current.BoolProperty(currentUnknown, "IsAvailable"));
        Assert.True(old.BoolProperty(oldUnknown, "IsProducerDown"));
        Assert.True(current.BoolProperty(currentUnknown, "IsProducerDown"));
        Assert.Equal(ApiHost, old.StringProperty(oldUnknown, "ApiUrl"));
        Assert.Equal(ApiHost, current.StringProperty(currentUnknown, "ApiUrl"));
        Assert.Equal(LivePrematchScopes, old.ProducerScopes(oldUnknown));
        Assert.Equal(LivePrematchScopes, current.ProducerScopes(currentUnknown));
        Assert.Equal(4320, old.IntProperty(oldUnknown, "StatefulRecoveryWindowInMinutes"));
        Assert.Equal(4320, current.IntProperty(currentUnknown, "StatefulRecoveryWindowInMinutes"));
    }

    [Fact]
    public void AUtcTimeIsJudgedAsAnInstant()
    {
        // 1.1.39 reads the machine's clock and zone, so its side cannot be set up here; this runs 2.0 alone.
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test+02", TimeSpan.FromHours(2), "Test+02", "Test+02");
        var clock = new FixedZoneTimeProvider(new DateTimeOffset(2026, 9, 30, 12, 0, 0, TimeSpan.Zero), zone);
        var side = Side.For("2.0", Specs, ApiHost, clock);

        // 11:30 UTC is 30 minutes ago as an instant, though its wall time is 2.5 hours behind the local 14:00
        var past = new DateTime(2026, 9, 30, 11, 30, 0, DateTimeKind.Utc);
        side.AddTimestampBeforeDisconnect(1, past);
        Assert.Equal(
            new DateTimeOffset(2026, 9, 30, 11, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            side.LongProperty(side.Get(1), "TimestampForRecovery"));

        // 12:30 UTC is 30 minutes ahead as an instant, though its wall time is behind the local 14:00
        var future = new DateTime(2026, 9, 30, 12, 30, 0, DateTimeKind.Utc);
        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => side.AddTimestampBeforeDisconnect(1, future));
        Assert.Equal("timestamp", exception.ParamName);
    }

    private static string AssertException<T>(Action action, string? parameterName)
        where T : Exception
    {
        var exception = Assert.Throws<T>(action);
        if (exception is ArgumentException argument)
        {
            Assert.Equal(parameterName, argument.ParamName);
        }
        else
        {
            Assert.Null(parameterName);
        }

        return exception.Message;
    }

    private static DateTime LocalNow()
    {
#pragma warning disable RS0030 // 1.1.39 reads the machine's clock; the test compares both sides with that clock.
        return DateTime.Now;
#pragma warning restore RS0030
    }

    private static TimeProvider SystemClock()
    {
#pragma warning disable RS0030 // 1.1.39 reads the machine's clock; the test compares both sides with that clock.
        return TimeProvider.System;
#pragma warning restore RS0030
    }

    private sealed record ProducerSpec(
        int Id,
        string Name,
        string Description,
        bool Active,
        string ApiUrl,
        string Scopes,
        int Window);

    private sealed class Side
    {
        private readonly Type _managerType;
        private readonly Type _producerType;
        private readonly object _manager;

        private Side(object manager, Type managerType, Type producerType)
        {
            _manager = manager;
            _managerType = managerType;
            _producerType = producerType;
        }

        internal static Side For(string version, ProducerSpec[] specs, string apiHost, TimeProvider? clock = null)
        {
            if (version == "1.1.39")
            {
                var baseline = CompatibilityTests.BaselineAssembly.Load();
                var assembly = baseline.Assembly;
                return new Side(
                    CreateBaselineManager(baseline, assembly, specs, apiHost),
                    assembly.GetType("Oddin.OddsFeedSdk.Managers.Abstractions.IProducerManager")!,
                    assembly.GetType("Oddin.OddsFeedSdk.API.Entities.Abstractions.IProducer")!);
            }

            if (version == "2.0")
            {
                return new Side(
                    CreateCurrentManager(specs, apiHost, clock ?? SystemClock()),
                    typeof(IProducerManager),
                    typeof(IProducer));
            }

            throw new ArgumentOutOfRangeException(nameof(version), version, "unknown version");
        }

        internal List<object> Producers
            => ((IEnumerable)GetProperty("Producers", _managerType, _manager)!).Cast<object>().ToList();

        internal object Get(int id) => Invoke("Get", [typeof(int)], id)!;

        internal object Get(string? name) => Invoke("Get", [typeof(string)], name)!;

        internal bool Exists(int id) => (bool)Invoke("Exists", [typeof(int)], id)!;

        internal bool Exists(string? name) => (bool)Invoke("Exists", [typeof(string)], name)!;

        internal void DisableProducer(int id) => Invoke("DisableProducer", [typeof(int)], id);

        internal void AddTimestampBeforeDisconnect(int id, DateTime timestamp)
            => Invoke("AddTimestampBeforeDisconnect", [typeof(int), typeof(DateTime)], id, timestamp);

        internal void RemoveTimestampBeforeDisconnect(int id)
            => Invoke("RemoveTimestampBeforeDisconnect", [typeof(int)], id);

        internal void Lock() => Invoke("Lock", Type.EmptyTypes);

        internal object? ProducerProperty(object producer, string name)
            => GetProperty(name, _producerType, producer);

        internal int IntProperty(object producer, string name)
            => (int)ProducerProperty(producer, name)!;

        internal long LongProperty(object producer, string name)
            => (long)ProducerProperty(producer, name)!;

        internal bool BoolProperty(object producer, string name)
            => (bool)ProducerProperty(producer, name)!;

        internal string StringProperty(object producer, string name)
            => (string)ProducerProperty(producer, name)!;

        internal List<string> ProducerScopes(object producer)
            => ((IEnumerable)ProducerProperty(producer, "ProducerScopes")!)
                .Cast<object>()
                .Select(scope => scope.ToString()!)
                .ToList();

        private object? Invoke(string name, Type[] parameters, params object?[] args)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var method = _managerType.GetMethod(name, flags, null, parameters, null)
                ?? throw new InvalidOperationException("no method " + name);
            try
            {
                return method.Invoke(_manager, args);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
                throw;
            }
        }

        private static object? GetProperty(string name, Type type, object target)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var property = type.GetProperty(name, flags)
                ?? throw new InvalidOperationException("no property " + name);
            try
            {
                return property.GetValue(target);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
                throw;
            }
        }

        private static object CreateBaselineManager(
            CompatibilityTests.BaselineAssembly baseline,
            Assembly assembly,
            ProducerSpec[] specs,
            string apiHost)
        {
            var apiClientType = assembly.GetType("Oddin.OddsFeedSdk.API.Abstractions.IApiClient")!;
            var configurationType = assembly.GetType("Oddin.OddsFeedSdk.Configuration.Abstractions.IFeedConfiguration")!;
            var producerInterfaceType = assembly.GetType("Oddin.OddsFeedSdk.API.Entities.Abstractions.IProducer")!;
            var producerType = assembly.GetType("Oddin.OddsFeedSdk.API.Entities.Producer")!;
            var dataType = assembly.GetType("Oddin.OddsFeedSdk.API.Entities.ProducerData")!;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var dataConstructor = dataType.GetConstructor(
                flags,
                null,
                [typeof(int), typeof(string), typeof(string), typeof(bool), typeof(string), typeof(string), typeof(int)],
                null)!;
            var producerConstructor = producerType.GetConstructor(flags, null, [dataType], null)!;
            var producers = Array.CreateInstance(producerInterfaceType, specs.Length);
            for (var i = 0; i < specs.Length; i++)
            {
                var spec = specs[i];
                var data = dataConstructor.Invoke(
                    [spec.Id, spec.Name, spec.Description, spec.Active, spec.ApiUrl, spec.Scopes, spec.Window]);
                producers.SetValue(producerConstructor.Invoke([data]), i);
            }

            var apiClient = baseline.CreateDispatchProxy(
                apiClientType,
                (method, _) => method.Name == "GetProducers" ? producers : DefaultValue(method.ReturnType));
            var configuration = baseline.CreateDispatchProxy(
                configurationType,
                (method, _) => method.Name == "get_ApiHost" ? apiHost : DefaultValue(method.ReturnType));
            var managerType = assembly.GetType("Oddin.OddsFeedSdk.Managers.ProducerManager")!;
            var managerConstructor = managerType.GetConstructor(
                flags,
                null,
                [apiClientType, configurationType],
                null)
                ?? throw new InvalidOperationException(
                    "no constructor: " + string.Join("; ", managerType.GetConstructors(flags).Select(c => c.ToString())));
            return managerConstructor.Invoke([apiClient, configuration]);
        }

        private static ProducerManager CreateCurrentManager(ProducerSpec[] specs, string apiHost, TimeProvider clock)
        {
            var descriptions = specs.Select(spec => new ProducerDescription(
                spec.Id,
                spec.Name,
                spec.Description,
                spec.ApiUrl,
                spec.Active,
                spec.Scopes,
                spec.Window));
            var producers = new ProducersStore(descriptions, clock);
            var settings = new FeedSettings(
                "token",
                CultureInfo.InvariantCulture,
                ExceptionHandlingStrategy.THROW,
                "mq.invalid",
                apiHost,
                5672,
                false,
                false,
                null,
                TimeSpan.FromSeconds(30),
                20,
                360,
                null,
                null,
                new FeedOptions());
            return new ProducerManager(producers, settings, clock);
        }

        private static object? DefaultValue(Type type)
            => type == typeof(void) ? null : type.IsValueType ? Activator.CreateInstance(type) : null;
    }

    private sealed class FixedZoneTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _now;
        private readonly TimeZoneInfo _zone;

        internal FixedZoneTimeProvider(DateTimeOffset now, TimeZoneInfo zone)
        {
            _now = now;
            _zone = zone;
        }

        public override DateTimeOffset GetUtcNow() => _now;

        public override TimeZoneInfo LocalTimeZone => _zone;
    }
}
