using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Serialization;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Xunit;

namespace Oddin.OddsFeedSdk.TimingTests;

public class DecodeBenchmark
{
    // Long enough for the runtime to replace the first, slow code of the decoder.
    private static readonly TimeSpan Warmup = TimeSpan.FromSeconds(1);
    private const int MeasuredIterations = 1000;

    private static readonly Dictionary<string, Type> RootTypes = new(StringComparer.Ordinal)
    {
        ["alive"] = typeof(alive),
        ["bet_settlement"] = typeof(bet_settlement),
        ["odds_change"] = typeof(odds_change),
    };

    private static readonly Dictionary<Type, XmlSerializer> Serializers = new();

    private readonly ITestOutputHelper _output;

    public DecodeBenchmark(ITestOutputHelper output) => _output = output;

    private sealed record Input(string Name, byte[] Bytes, int ExpectedMarkets, double MaxBytesPerMessage);

    [Fact]
    public void DecodeTableStaysWithinTheByteBudget()
    {
        var fixtures = Path.Combine(AppContext.BaseDirectory, "fixtures");
        var inputs = new[]
        {
            new Input("alive", File.ReadAllBytes(Path.Combine(fixtures, "alive.xml")), 0, 4656),
            new Input("odds_change (fixture)", File.ReadAllBytes(Path.Combine(fixtures, "odds_change_rounds_scoreboard.xml")), 0, 13520),
            new Input("odds_change 30 markets", BuildOddsChange(30, 0x0DD5C0DE12345678UL), 30, 46392),
            new Input("odds_change 300 markets", BuildOddsChange(300, 0x0DD5C0DE87654321UL), 300, 251112),
            new Input("bet_settlement 100 markets", BuildBetSettlement(100, 0xBE75E771E0000001UL), 100, 75496),
        };

        var firstBytesBefore = GC.GetAllocatedBytesForCurrentThread();
        var firstWatch = Stopwatch.StartNew();
        var firstDecoded = Decode(inputs[1].Bytes);
        firstWatch.Stop();
        var firstBytes = GC.GetAllocatedBytesForCurrentThread() - firstBytesBefore;
        var firstMicroseconds = firstWatch.Elapsed.TotalMicroseconds;

        var table = new StringBuilder();
        table.AppendLine("input | bytes | markets | median us | allocated bytes | limit bytes");
        table.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"first decode (process) | {inputs[1].Bytes.Length} | {MarketCount(firstDecoded)} | {firstMicroseconds:F1} | {firstBytes} | -"));

        foreach (var input in inputs)
        {
            for (var start = Stopwatch.GetTimestamp(); Stopwatch.GetElapsedTime(start) < Warmup;)
                _ = Decode(input.Bytes);

            var decoded = Decode(input.Bytes);
            var markets = MarketCount(decoded);
            Assert.Equal(input.ExpectedMarkets, markets);

            var times = new double[MeasuredIterations];
            var bytesBefore = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < MeasuredIterations; i++)
            {
                var start = Stopwatch.GetTimestamp();
                _ = Decode(input.Bytes);
                var elapsed = Stopwatch.GetTimestamp() - start;
                times[i] = elapsed * 1_000_000.0 / Stopwatch.Frequency;
            }
            var bytesPerMessage = (GC.GetAllocatedBytesForCurrentThread() - bytesBefore) / (double)MeasuredIterations;
            Array.Sort(times);
            var median = times[times.Length / 2];
            var limit = input.MaxBytesPerMessage * 1.5;

            table.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{input.Name} | {input.Bytes.Length} | {markets} | {median:F1} | {bytesPerMessage:F0} | {limit:F0}"));
            Assert.True(
                bytesPerMessage <= limit,
                string.Create(CultureInfo.InvariantCulture, $"{input.Name}: {bytesPerMessage:F0} bytes per message is over the limit {limit:F0}"));
        }

        var text = table.ToString();
        _output.WriteLine(text);
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "decode-benchmark.txt"), text);
    }

    private static object Decode(byte[] body)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var stream = new MemoryStream(body, writable: false);
        using var reader = XmlReader.Create(stream, settings);
        reader.MoveToContent();
        if (reader.NodeType != XmlNodeType.Element || !RootTypes.TryGetValue(reader.LocalName, out var type))
            throw new InvalidOperationException("unknown root element");
        if (!Serializers.TryGetValue(type, out var serializer))
        {
            serializer = new XmlSerializer(type);
            Serializers[type] = serializer;
        }
        return serializer.Deserialize(reader)!;
    }

    private static int MarketCount(object decoded) => decoded switch
    {
        odds_change message => message.odds?.market.Count ?? 0,
        bet_settlement message => message.outcomes?.market.Count ?? 0,
        alive => 0,
        _ => throw new InvalidOperationException("unexpected message type"),
    };

    private sealed class Lcg
    {
        private ulong _state;

        public Lcg(ulong seed) => _state = seed;

        public uint Next()
        {
            _state = unchecked(_state * 6364136223846793005UL + 1442695040888963407UL);
            return (uint)(_state >> 33);
        }

        public int NextInt(int minInclusive, int maxExclusive) =>
            minInclusive + (int)(Next() % (uint)(maxExclusive - minInclusive));

        public double NextDouble() => (Next() % 1000000u) / 1000000.0;
    }

    private static string F(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static string? Specifiers(Lcg rng, int i)
    {
        switch (rng.NextInt(0, 10))
        {
            case 0: return null;
            case 1: return "threshold=" + F(50 + rng.NextInt(0, 200) + 0.5);
            case 2: return "mapnr=" + rng.NextInt(1, 6).ToString(CultureInfo.InvariantCulture);
            case 3: return "setnr=" + rng.NextInt(1, 8).ToString(CultureInfo.InvariantCulture);
            case 4: return "variant=way:two|way=two";
            case 5: return "total=" + F(1.5 + rng.NextInt(0, 8) + 0.5);
            case 6: return "handicap=" + F(-5 + rng.NextInt(0, 10) + 0.5);
            case 7: return "player_id=" + (1000 + rng.NextInt(0, 9000)).ToString(CultureInfo.InvariantCulture);
            case 8: return "ot=" + rng.NextInt(1, 4).ToString(CultureInfo.InvariantCulture);
            default: return "period=" + (i % 4 + 1).ToString(CultureInfo.InvariantCulture);
        }
    }

    private static string OutcomeId(Lcg rng, int marketIndex, int outcomeIndex)
    {
        switch (rng.NextInt(0, 6))
        {
            case 0: return (outcomeIndex + 1).ToString(CultureInfo.InvariantCulture);
            case 1: return "od:player:" + (1000 + rng.NextInt(0, 9000)).ToString(CultureInfo.InvariantCulture);
            case 2: return "od:competitor:" + (100 + rng.NextInt(0, 900)).ToString(CultureInfo.InvariantCulture);
            case 3: return (marketIndex * 10 + outcomeIndex + 1).ToString(CultureInfo.InvariantCulture);
            case 4: return "od:outcome:" + (5000 + rng.NextInt(0, 5000)).ToString(CultureInfo.InvariantCulture);
            default: return (outcomeIndex + 1).ToString(CultureInfo.InvariantCulture);
        }
    }

    private static void AppendPeriodScores(StringBuilder sb, Lcg rng, string indent)
    {
        sb.Append(indent).Append("<period_scores>\n");
        var count = rng.NextInt(1, 4);
        for (var p = 1; p <= count; p++)
        {
            var type = rng.NextInt(0, 4) switch
            {
                0 => "half",
                1 => "map",
                2 => "round",
                _ => "set",
            };
            sb.Append(indent).Append("    <period_score type=\"").Append(type)
                .Append("\" number=\"").Append(p.ToString(CultureInfo.InvariantCulture))
                .Append("\" match_status_code=\"").Append(rng.NextInt(0, 3).ToString(CultureInfo.InvariantCulture))
                .Append("\" home_score=\"").Append(F(rng.NextInt(0, 6) + rng.NextDouble() * 0.5))
                .Append("\" away_score=\"").Append(F(rng.NextInt(0, 6) + rng.NextDouble() * 0.5)).Append('"');
            switch (rng.NextInt(0, 6))
            {
                case 0:
                    sb.Append(" home_won_rounds=\"").Append(rng.NextInt(0, 20).ToString(CultureInfo.InvariantCulture))
                        .Append("\" away_won_rounds=\"").Append(rng.NextInt(0, 20).ToString(CultureInfo.InvariantCulture)).Append('"');
                    break;
                case 1:
                    sb.Append(" home_kills=\"").Append(rng.NextInt(0, 40).ToString(CultureInfo.InvariantCulture))
                        .Append("\" away_kills=\"").Append(rng.NextInt(0, 40).ToString(CultureInfo.InvariantCulture)).Append('"');
                    break;
                case 2:
                    sb.Append(" home_goals=\"").Append(rng.NextInt(0, 5).ToString(CultureInfo.InvariantCulture))
                        .Append("\" away_goals=\"").Append(rng.NextInt(0, 5).ToString(CultureInfo.InvariantCulture)).Append('"');
                    break;
                case 3:
                    sb.Append(" home_points=\"").Append(rng.NextInt(0, 100).ToString(CultureInfo.InvariantCulture))
                        .Append("\" away_points=\"").Append(rng.NextInt(0, 100).ToString(CultureInfo.InvariantCulture)).Append('"');
                    break;
                case 4:
                    sb.Append(" home_runs=\"").Append(rng.NextInt(0, 200).ToString(CultureInfo.InvariantCulture))
                        .Append("\" away_runs=\"").Append(rng.NextInt(0, 200).ToString(CultureInfo.InvariantCulture))
                        .Append("\" home_wickets_fallen=\"").Append(rng.NextInt(0, 10).ToString(CultureInfo.InvariantCulture))
                        .Append("\" away_wickets_fallen=\"").Append(rng.NextInt(0, 10).ToString(CultureInfo.InvariantCulture)).Append('"');
                    break;
                default:
                    sb.Append(" home_won_coin_toss=\"").Append(rng.NextInt(0, 2) == 1 ? "true" : "false").Append('"');
                    break;
            }
            sb.Append("/>\n");
        }
        sb.Append(indent).Append("</period_scores>\n");
    }

    private static void AppendScoreboard(StringBuilder sb, Lcg rng, string indent)
    {
        sb.Append(indent).Append("<scoreboard");
        switch (rng.NextInt(0, 5))
        {
            case 0:
                sb.Append(" current_ct_team=\"").Append(rng.NextInt(0, 3).ToString(CultureInfo.InvariantCulture))
                    .Append("\" current_def_team=\"").Append(rng.NextInt(0, 3).ToString(CultureInfo.InvariantCulture))
                    .Append("\" home_won_rounds=\"").Append(rng.NextInt(0, 25).ToString(CultureInfo.InvariantCulture))
                    .Append("\" away_won_rounds=\"").Append(rng.NextInt(0, 25).ToString(CultureInfo.InvariantCulture))
                    .Append("\" current_round=\"").Append(rng.NextInt(0, 25).ToString(CultureInfo.InvariantCulture)).Append('"');
                break;
            case 1:
                sb.Append(" home_kills=\"").Append(rng.NextInt(0, 50).ToString(CultureInfo.InvariantCulture))
                    .Append("\" away_kills=\"").Append(rng.NextInt(0, 50).ToString(CultureInfo.InvariantCulture))
                    .Append("\" home_destroyed_turrets=\"").Append(rng.NextInt(0, 15).ToString(CultureInfo.InvariantCulture))
                    .Append("\" away_destroyed_turrets=\"").Append(rng.NextInt(0, 15).ToString(CultureInfo.InvariantCulture))
                    .Append("\" home_destroyed_towers=\"").Append(rng.NextInt(0, 15).ToString(CultureInfo.InvariantCulture))
                    .Append("\" away_destroyed_towers=\"").Append(rng.NextInt(0, 15).ToString(CultureInfo.InvariantCulture))
                    .Append("\" home_gold=\"").Append(rng.NextInt(0, 90000).ToString(CultureInfo.InvariantCulture))
                    .Append("\" away_gold=\"").Append(rng.NextInt(0, 90000).ToString(CultureInfo.InvariantCulture)).Append('"');
                break;
            case 2:
                sb.Append(" home_goals=\"").Append(rng.NextInt(0, 6).ToString(CultureInfo.InvariantCulture))
                    .Append("\" away_goals=\"").Append(rng.NextInt(0, 6).ToString(CultureInfo.InvariantCulture))
                    .Append("\" time=\"").Append(rng.NextInt(0, 90).ToString(CultureInfo.InvariantCulture))
                    .Append("\" game_time=\"").Append(rng.NextInt(0, 120).ToString(CultureInfo.InvariantCulture))
                    .Append("\" elapsed_time=\"").Append(rng.NextInt(0, 120).ToString(CultureInfo.InvariantCulture)).Append('"');
                break;
            case 3:
                sb.Append(" home_runs=\"").Append(rng.NextInt(0, 250).ToString(CultureInfo.InvariantCulture))
                    .Append("\" away_runs=\"").Append(rng.NextInt(0, 250).ToString(CultureInfo.InvariantCulture))
                    .Append("\" home_wickets_fallen=\"").Append(rng.NextInt(0, 10).ToString(CultureInfo.InvariantCulture))
                    .Append("\" away_wickets_fallen=\"").Append(rng.NextInt(0, 10).ToString(CultureInfo.InvariantCulture))
                    .Append("\" home_overs_played=\"").Append(rng.NextInt(0, 20).ToString(CultureInfo.InvariantCulture))
                    .Append("\" away_overs_played=\"").Append(rng.NextInt(0, 20).ToString(CultureInfo.InvariantCulture))
                    .Append("\" home_balls_played=\"").Append(rng.NextInt(0, 120).ToString(CultureInfo.InvariantCulture))
                    .Append("\" away_balls_played=\"").Append(rng.NextInt(0, 120).ToString(CultureInfo.InvariantCulture))
                    .Append("\" home_batting=\"").Append(rng.NextInt(0, 2) == 1 ? "true" : "false")
                    .Append("\" away_batting=\"").Append(rng.NextInt(0, 2) == 1 ? "true" : "false")
                    .Append("\" home_won_coin_toss=\"").Append(rng.NextInt(0, 2) == 1 ? "true" : "false")
                    .Append("\" inning=\"").Append(rng.NextInt(1, 3).ToString(CultureInfo.InvariantCulture)).Append('"');
                break;
            default:
                sb.Append(" home_points=\"").Append(rng.NextInt(0, 120).ToString(CultureInfo.InvariantCulture))
                    .Append("\" away_points=\"").Append(rng.NextInt(0, 120).ToString(CultureInfo.InvariantCulture))
                    .Append("\" remaining_game_time=\"").Append(rng.NextInt(0, 300).ToString(CultureInfo.InvariantCulture))
                    .Append("\" home_games=\"").Append(rng.NextInt(0, 5).ToString(CultureInfo.InvariantCulture))
                    .Append("\" away_games=\"").Append(rng.NextInt(0, 5).ToString(CultureInfo.InvariantCulture)).Append('"');
                break;
        }
        sb.Append("/>\n");
    }

    private static byte[] BuildOddsChange(int markets, ulong seed)
    {
        var rng = new Lcg(seed);
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        var product = rng.NextInt(1, 10);
        var timestamp = 1777832981632L + rng.NextInt(0, 1000000);
        sb.Append("<odds_change product=\"").Append(product.ToString(CultureInfo.InvariantCulture))
            .Append("\" event_id=\"od:match:").Append((100000 + rng.NextInt(0, 900000)).ToString(CultureInfo.InvariantCulture))
            .Append("\" timestamp=\"").Append(timestamp.ToString(CultureInfo.InvariantCulture))
            .Append("\" request_id=\"").Append((1000000000L + rng.NextInt(0, 1000000)).ToString(CultureInfo.InvariantCulture)).Append("\">\n");

        var statuses = new[] { 0, 1, 4, 5 };
        sb.Append("    <sport_event_status home_score=\"").Append(F(rng.NextInt(0, 5) + rng.NextDouble() * 0.5))
            .Append("\" away_score=\"").Append(F(rng.NextInt(0, 5) + rng.NextDouble() * 0.5))
            .Append("\" status=\"").Append(statuses[rng.NextInt(0, statuses.Length)].ToString(CultureInfo.InvariantCulture))
            .Append("\" scoreboard_available=\"").Append(rng.NextInt(0, 2) == 1 ? "true" : "false")
            .Append("\" match_status=\"").Append(rng.NextInt(0, 4).ToString(CultureInfo.InvariantCulture)).Append('"');
        if (rng.NextInt(0, 2) == 1)
            sb.Append(" winner_id=\"od:competitor:").Append((100 + rng.NextInt(0, 900)).ToString(CultureInfo.InvariantCulture)).Append('"');
        sb.Append(">\n");
        AppendPeriodScores(sb, rng, "        ");
        AppendScoreboard(sb, rng, "        ");
        sb.Append("    </sport_event_status>\n");

        sb.Append("    <odds>\n");
        for (var i = 0; i < markets; i++)
        {
            var id = 1 + i * 3 + rng.NextInt(0, 3);
            sb.Append("        <market id=\"").Append(id.ToString(CultureInfo.InvariantCulture)).Append('"');
            var spec = Specifiers(rng, i);
            if (spec != null)
                sb.Append(" specifiers=\"").Append(spec).Append('"');
            if (rng.NextInt(0, 5) == 0)
                sb.Append(" status=\"").Append(new[] { 1, 0, -1, -2, -3, -4 }[rng.NextInt(0, 6)].ToString(CultureInfo.InvariantCulture)).Append('"');
            if (rng.NextInt(0, 8) == 0)
                sb.Append(" favourite=\"1\"");
            sb.Append(">\n");
            for (var j = 0; j < 3; j++)
            {
                sb.Append("            <outcome id=\"").Append(OutcomeId(rng, i, j)).Append('"');
                if (rng.NextInt(0, 10) < 9)
                    sb.Append(" odds=\"").Append(F(1.01 + rng.NextDouble() * 12.0)).Append('"');
                if (rng.NextInt(0, 2) == 0)
                    sb.Append(" probabilities=\"").Append(F(0.05 + rng.NextDouble() * 0.9)).Append('"');
                if (rng.NextInt(0, 10) < 8)
                    sb.Append(" active=\"").Append(rng.NextInt(0, 2).ToString(CultureInfo.InvariantCulture)).Append('"');
                sb.Append("/>\n");
            }
            sb.Append("        </market>\n");
        }
        sb.Append("    </odds>\n");
        sb.Append("</odds_change>\n");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static byte[] BuildBetSettlement(int markets, ulong seed)
    {
        var rng = new Lcg(seed);
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        var product = rng.NextInt(1, 10);
        var timestamp = 1777832981632L + rng.NextInt(0, 1000000);
        sb.Append("<bet_settlement product=\"").Append(product.ToString(CultureInfo.InvariantCulture))
            .Append("\" event_id=\"od:match:").Append((100000 + rng.NextInt(0, 900000)).ToString(CultureInfo.InvariantCulture))
            .Append("\" timestamp=\"").Append(timestamp.ToString(CultureInfo.InvariantCulture))
            .Append("\" request_id=\"").Append((1000000000L + rng.NextInt(0, 1000000)).ToString(CultureInfo.InvariantCulture)).Append("\">\n");
        sb.Append("    <outcomes>\n");
        for (var i = 0; i < markets; i++)
        {
            var id = 1 + i * 3 + rng.NextInt(0, 3);
            sb.Append("        <market id=\"").Append(id.ToString(CultureInfo.InvariantCulture)).Append('"');
            var spec = Specifiers(rng, i);
            if (spec != null)
                sb.Append(" specifiers=\"").Append(spec).Append('"');
            sb.Append(">\n");
            for (var j = 0; j < 3; j++)
            {
                sb.Append("            <outcome id=\"").Append(OutcomeId(rng, i, j)).Append('"');
                var result = rng.NextInt(0, 10) switch
                {
                    0 => -1,
                    1 or 2 or 3 => 0,
                    _ => 1,
                };
                sb.Append(" result=\"").Append(result.ToString(CultureInfo.InvariantCulture)).Append('"');
                if (rng.NextInt(0, 4) == 0)
                    sb.Append(" void_factor=\"").Append(rng.NextInt(0, 2) == 0 ? "0.5" : "1").Append('"');
                sb.Append("/>\n");
            }
            sb.Append("        </market>\n");
        }
        sb.Append("    </outcomes>\n");
        sb.Append("</bet_settlement>\n");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }
}
