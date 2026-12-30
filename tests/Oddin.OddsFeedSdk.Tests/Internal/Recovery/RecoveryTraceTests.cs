using System.Globalization;
using System.Text.Json;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public class RecoveryTraceTests
{
    private static readonly string[] Scenarios =
    {
        "open-and-first-recovery",
        "lost-snapshot-complete",
        "connection-loss"
    };

    private static readonly string[] FormatLines =
    {
        "+0 request snapshot #1 producer=1 name=pre after=none",
        "+0 request snapshot #2 producer=1 name=pre after=1234",
        "+0 request event #3 producer=2 name=live event=od:match:1 stateful=false",
        "+0 cancel #1",
        "+0 reset session=1 number=7",
        "+0 reply #3",
        "+0 reply none",
        "+0 fail",
        "+0 status producer=1 down=false delayed=false cause=first-recovery-completed reason=first-recovery-completed at=1790856000000",
        "+0 cause producer=2 down=true delayed=true cause=connection-lost reason=other at=1790856030000",
        "+0 event-completed producer=1 event=od:match:1 #1",
        "+0 net-reset session=1 producer=2 age=300",
        "+0 net-failed session=1 producer=2 reason=a reason",
        "+0 lagging session=1 value=true",
        "+0 lagging session=1 value=false",
        "+1500 cancel #2"
    };

    private static readonly string[] NumberingLines =
    {
        "+0 request snapshot #1 producer=1 name=pre after=none",
        "+0 request event #2 producer=2 name=live event=od:match:1 stateful=true",
        "+0 cancel #1",
        "+0 reply #2",
        "+0 reply #3",
        "+0 cancel #2"
    };

    private static readonly string[] SameNumberLines =
    {
        "+0 request snapshot #1 producer=2 name=live after=none",
        "+0 request snapshot #2 producer=1 name=pre after=none",
        "+0 event-completed producer=2 event=od:match:2 #1",
        "+0 cancel #2"
    };

    [Fact(Skip = "waits for recovery-2")]
    public void OpenAndFirstRecoveryMatchesTheJavaTrace()
    {
        var actual = RecoveryTrace.OpenAndFirstRecovery(JavaCommit());
        AssertTraceEquals(ReadExpected("open-and-first-recovery"), actual);
    }

    [Fact(Skip = "waits for recovery-3")]
    public void LostSnapshotCompleteMatchesTheJavaTrace()
    {
        var actual = RecoveryTrace.LostSnapshotComplete(JavaCommit());
        AssertTraceEquals(ReadExpected("lost-snapshot-complete"), actual);
    }

    [Fact(Skip = "waits for recovery-5")]
    public void ConnectionLossMatchesTheJavaTrace()
    {
        var actual = RecoveryTrace.ConnectionLoss(JavaCommit());
        AssertTraceEquals(ReadExpected("connection-loss"), actual);
    }

    [Fact]
    public void EachExpectedTraceNamesThePinnedJavaCommit()
    {
        var commit = JavaCommit();
        foreach (var scenario in Scenarios)
        {
            var lines = ReadExpected(scenario).Split('\n');
            Assert.Equal($"# commit {commit}", lines[0]);
        }
    }

    [Fact]
    public void TheWriterEmitsEveryLineOfTheFormat()
    {
        var clock = new HarnessClock(false);
        var recorder = new TraceRecorder(clock);
        recorder.Step("lines", () =>
        {
            recorder.Request(new IOutbox.Call.Snapshot(1, "pre", 100, null));
            recorder.Request(new IOutbox.Call.Snapshot(1, "pre", 101, DateTimeOffset.FromUnixTimeMilliseconds(1234)));
            recorder.Request(new IOutbox.Call.Event(2, "live", 102, new URN("od:match:1"), false));
            recorder.Cancel(100);
            recorder.Reset(1, 7);
            recorder.Reply(102);
            recorder.Reply(null);
            recorder.Fail();
            recorder.ProducerStatus(new ProducerStatusChange(
                1, false, false, StatusCause.FirstRecoveryCompleted, 1790856000000));
            recorder.ProducerCause(new ProducerStatusChange(
                2, true, true, StatusCause.ConnectionLost, 1790856030000));
            recorder.EventRecoveryCompleted(1, new URN("od:match:1"), 100);
            recorder.SafetyNetReset(1, 2, 300);
            recorder.SafetyNetRequestFailed(1, 2, "a reason");
            recorder.Lagging(1, true);
            recorder.Lagging(1, false);
            Assert.Equal(0, TraceRecorder.UndeliveredCompletions());
            clock.Advance(TimeSpan.FromMilliseconds(1500));
            recorder.Cancel(101);
        });

        var text = recorder.Render("scenario", "commit", new RecoveryCounters());
        var lines = text.Split('\n');
        Assert.Equal("# commit commit", lines[0]);
        Assert.Equal("# scenario scenario", lines[1]);
        Assert.Equal("== lines", lines[2]);
        var output = lines.Skip(3).TakeWhile(line => line != "== counters").ToArray();
        Assert.Equal(FormatLines, output);
        Assert.Contains("== counters", lines);
    }

    [Fact]
    public void TheWriterRendersEveryCounterInOrder()
    {
        var counters = new RecoveryCounters();
        counters.SetRequested(1);
        counters.SetReissued(2);
        counters.SetFailed(3);
        counters.SetTimedOut(4);
        counters.SetAbandoned(5);
        counters.SetCompleted(6);
        counters.SetUnknownCompletions(7);
        counters.SetUnknownProducers(8);
        counters.SetEventRequested(9);
        counters.SetEventRefused(10);
        counters.SetEventExpired(11);
        counters.SetEventAbandoned(12);
        counters.SetEventCallerGone(13);
        counters.SetEventStatusesDropped(14);
        counters.SetResets(15);
        counters.SetResetDropped(16);
        counters.SetResetRequestsFailed(17);
        counters.SetFactsDropped(18);
        counters.SetFactsFailed(19);
        var recorder = new TraceRecorder(new HarnessClock(false));
        recorder.Step("empty", () => { });

        var expected =
            "# commit c\n" +
            "# scenario s\n" +
            "== empty\n" +
            "== counters\n" +
            "requested 1\n" +
            "reissued 2\n" +
            "failed 3\n" +
            "timed-out 4\n" +
            "abandoned 5\n" +
            "completed 6\n" +
            "unknown-completions 7\n" +
            "unknown-producers 8\n" +
            "event-requested 9\n" +
            "event-refused 10\n" +
            "event-expired 11\n" +
            "event-abandoned 12\n" +
            "event-caller-gone 13\n" +
            "event-statuses-dropped 14\n" +
            "resets 15\n" +
            "reset-dropped 16\n" +
            "reset-requests-failed 17\n" +
            "facts-dropped 18\n" +
            "facts-failed 19\n";

        Assert.Equal(expected, recorder.Render("s", "c", counters));
    }

    [Fact]
    public void TheWriterNumbersRequestIdsByFirstAppearance()
    {
        var recorder = new TraceRecorder(new HarnessClock(false));
        recorder.Step("numbering", () =>
        {
            recorder.Request(new IOutbox.Call.Snapshot(1, "pre", 500, null));
            recorder.Request(new IOutbox.Call.Event(2, "live", 600, new URN("od:match:1"), true));
            recorder.Cancel(500);
            recorder.Reply(600);
            recorder.Reply(700);
            recorder.Cancel(600);
        });

        var lines = recorder.Render("s", "c", new RecoveryCounters()).Split('\n');
        var output = lines.SkipWhile(line => line != "== numbering")
            .Skip(1)
            .TakeWhile(line => !line.StartsWith("==", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(NumberingLines, output);
    }

    [Fact]
    public void ARequestIdEqualToAnotherNumberInTheSameLineIsNumberedOnlyAsTheId()
    {
        var recorder = new TraceRecorder(new HarnessClock(false));
        recorder.Step("same number", () =>
        {
            recorder.Request(new IOutbox.Call.Snapshot(2, "live", 2, null));
            recorder.Request(new IOutbox.Call.Snapshot(1, "pre", 1, null));
            recorder.EventRecoveryCompleted(2, new URN("od:match:2"), 2);
            recorder.Cancel(1);
        });

        var lines = recorder.Render("s", "c", new RecoveryCounters()).Split('\n');
        var output = lines.SkipWhile(line => line != "== same number")
            .Skip(1)
            .TakeWhile(line => !line.StartsWith("==", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(SameNumberLines, output);
    }

    [Fact]
    public void ADifferenceNamesTheFirstDifferingLineAndItsStep()
    {
        var expected = new[] { "== first", "+0 a", "== second", "+0 b" };
        var actual = new[] { "== first", "+0 a", "== second", "+0 c" };

        var difference = FirstDifference(expected, actual);

        Assert.NotNull(difference);
        Assert.Contains("step 'second'", difference, StringComparison.Ordinal);
        Assert.Contains("+0 b", difference, StringComparison.Ordinal);
        Assert.Contains("+0 c", difference, StringComparison.Ordinal);
    }

    [Fact]
    public void ATraceThatStopsEarlyDiffersAtItsEnd()
    {
        var whole = new[] { "== first", "+0 a", "+0 b" };
        var early = new[] { "== first", "+0 a" };

        const string place = "line 3 in step 'first'";
        Assert.Equal($"first difference at {place}: expected '+0 b', was '<missing>'", FirstDifference(whole, early));
        Assert.Equal($"first difference at {place}: expected '<missing>', was '+0 b'", FirstDifference(early, whole));
        Assert.Null(FirstDifference(whole, whole));
    }

    internal static string? FirstDifference(IReadOnlyList<string> expected, IReadOnlyList<string> actual)
    {
        var count = Math.Max(expected.Count, actual.Count);
        for (var i = 0; i < count; i++)
        {
            var expectedLine = i < expected.Count ? expected[i] : "<missing>";
            var actualLine = i < actual.Count ? actual[i] : "<missing>";
            if (string.Equals(expectedLine, actualLine, StringComparison.Ordinal))
            {
                continue;
            }

            var step = StepAt(expected, i) ?? StepAt(actual, i) ?? "(before the first step)";
            return string.Create(
                CultureInfo.InvariantCulture,
                $"first difference at line {i + 1} in step '{step}': expected '{expectedLine}', was '{actualLine}'");
        }

        return null;
    }

    private static string? StepAt(IReadOnlyList<string> lines, int index)
    {
        for (var i = Math.Min(index, lines.Count - 1); i >= 0; i--)
        {
            if (lines[i].StartsWith("== ", StringComparison.Ordinal))
            {
                return lines[i]["== ".Length..];
            }
        }

        return null;
    }

    private static void AssertTraceEquals(string expected, string actual)
    {
        var difference = FirstDifference(WithoutComments(expected), WithoutComments(actual));
        Assert.True(difference is null, difference);
    }

    private static string[] WithoutComments(string text)
        => text.Split('\n').Where(line => !line.StartsWith('#')).ToArray();

    private static string ReadExpected(string scenario)
    {
        var path = Path.Combine(RepositoryRoot(), "java-tests", "trace", "expected", scenario + ".txt");
        return File.ReadAllText(path);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Oddin.OddsFeedSdk.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Oddin.OddsFeedSdk.slnx not found above " + AppContext.BaseDirectory);
    }

    private static string JavaCommit()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "java-reference.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var commit = document.RootElement.GetProperty("commit").GetString();
        Assert.NotNull(commit);
        return commit;
    }
}
