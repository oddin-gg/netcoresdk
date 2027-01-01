using System.Globalization;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Composition;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Tests.Internal.Amqp;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Composition;

/// <summary>
/// The connection's events told to each of the feed's listeners in turn, and a session's channel
/// events bound late to its facts.
/// </summary>
public class ConnectionTeeTest
{
    private readonly List<string> _told = [];

    [Fact]
    public void EachListenerIsToldEveryEventInTurn()
    {
        var tee = new ConnectionTee(new IConnectionEvents[] { Recording("actor"), Recording("events") });

        tee.Connecting();
        tee.Up();
        tee.Down("lost");
        tee.Recovering(2, TimeSpan.FromMilliseconds(500), "refused");
        tee.Fatal("gone", null);

        Assert.Equal(
            [
                "actor connecting",
                "events connecting",
                "actor up",
                "events up",
                "actor down lost",
                "events down lost",
                "actor recovering 2 500 refused",
                "events recovering 2 500 refused",
                "actor fatal gone",
                "events fatal gone",
            ],
            _told);
    }

    [Fact]
    public void AListenerThatThrowsKeepsNoOtherFromHearing()
    {
        var throwing = new ThrowingConnectionEvents();
        var log = new RecordingLogger();
        var tee = new ConnectionTee(new IConnectionEvents[] { throwing, Recording("events") }, log);

        tee.Up();

        Assert.Equal(["events up"], _told);
        Assert.Contains("The connection listener threw on up", Assert.Single(log.Lines), StringComparison.Ordinal);
        Assert.Equal([Microsoft.Extensions.Logging.LogLevel.Error], log.Levels);
    }

    [Fact]
    public void ASessionsChannelEventsTellNothingUntilBoundThenWhatTheyAreBoundTo()
    {
        var late = new LateChannelEvents();
        late.Lost(1);
        late.Reopened(2);
        Assert.Empty(_told);

        late.Bind(new RecordingFacts(_told));
        late.Lost(3);
        late.Reopened(4);

        Assert.Equal(["lost in 3", "reopened in 4"], _told);
    }

    private RecordingConnectionEvents Recording(string who)
    {
        return new RecordingConnectionEvents(who, _told);
    }

    private sealed class RecordingConnectionEvents : IConnectionEvents
    {
        private readonly string _who;
        private readonly List<string> _told;

        internal RecordingConnectionEvents(string who, List<string> told)
        {
            _who = who;
            _told = told;
        }

        public void Connecting() => _told.Add(_who + " connecting");

        public void Up() => _told.Add(_who + " up");

        public void Down(string reason) => _told.Add(_who + " down " + reason);

        public void Recovering(int attempt, TimeSpan wait, string reason)
            => _told.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"{_who} recovering {attempt} {(long)wait.TotalMilliseconds} {reason}"));

        public void Fatal(string reason, Exception? cause) => _told.Add(_who + " fatal " + reason);
    }

    private sealed class ThrowingConnectionEvents : IConnectionEvents
    {
        public void Up() => throw new InvalidOperationException("broken");
    }

    private sealed class RecordingFacts : ISessionFacts
    {
        private readonly List<string> _told;

        internal RecordingFacts(List<string> told) => _told = told;

        public void Processed(
            long producerId, long generatedAt, long markAt, Stamp taken, long queueEpoch, long requestId, long done)
            => _told.Add("processed");

        public void Alive(long producerId, long generatedAt, long markAt, Stamp taken, long queueEpoch, bool subscribed)
            => _told.Add("alive");

        public void SnapshotComplete(long producerId, long requestId, long queueEpoch)
            => _told.Add("snapshotComplete");

        public void RecoveryDiscarded(long producerId, long requestId) => _told.Add("recoveryDiscarded");

        public void ChannelLost(long queueEpoch) => _told.Add("lost in " + queueEpoch.ToString(CultureInfo.InvariantCulture));

        public void ChannelReopened(long queueEpoch)
            => _told.Add("reopened in " + queueEpoch.ToString(CultureInfo.InvariantCulture));

        public void Closed() => _told.Add("closed");
    }
}
