using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Dispatch;

namespace Oddin.OddsFeedSdk.Tests.Internal.Dispatch;

/// <summary>Records the cache writes the dispatcher makes, and can be told to block or throw in one.</summary>
internal sealed class FakeMessageCaches : IMessageCaches
{
    private readonly object _gate = new();
    private readonly List<string> _calls = new();

    /// <summary>Runs after each write is recorded, outside the lock.</summary>
    internal Action<string>? OnWrite { get; set; }

    internal IReadOnlyList<string> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _calls.Clear();
        }
    }

    public void OddsChange(
        URN matchId,
        long producerId,
        long generatedAt,
        long ageMillis,
        long receivedAt,
        bool mayTakeOver,
        sportEventStatus status)
        => Record(string.Create(
            CultureInfo.InvariantCulture,
            $"OddsChange {matchId} {producerId} {generatedAt} {ageMillis} {receivedAt} {mayTakeOver} {status.status}"));

    public void Replayed(
        URN matchId,
        long producerId,
        long generatedAt,
        long receivedAt,
        sportEventStatus status)
        => Record(string.Create(
            CultureInfo.InvariantCulture,
            $"Replayed {matchId} {producerId} {generatedAt} {receivedAt} {status.status}"));

    public void MatchFixtureChange(URN matchId) => Record("MatchFixtureChange " + matchId);

    public void TournamentFixtureChange(URN tournamentId) => Record("TournamentFixtureChange " + tournamentId);

    private void Record(string call)
    {
        lock (_gate)
        {
            _calls.Add(call);
        }

        OnWrite?.Invoke(call);
    }
}
