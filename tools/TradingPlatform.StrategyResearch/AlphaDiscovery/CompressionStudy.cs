using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TradingPlatform.Research.Alpha;
using TradingPlatform.Research.Framework;

namespace TradingPlatform.StrategyResearch.AlphaDiscovery;

/// <summary>
/// Event dump for the Compression Breakout 72h study. At every 4-hour UTC close it writes each eligible coin whose
/// 24h/720h volatility ratio is below <see cref="LooseRatio"/> and whose close is outside its prior 72h, 168h or 336h box.
/// Each row carries entry features read from bars ≤ t and the next <see cref="PathHours"/> hours of close, high, low and
/// cumulative funding relative to the entry close. The live rule is the subset ratio &lt; 0.5 with the 168h box.
/// Validation rows are written only when the pre-registration file exists; its SHA-256 is printed with the dump.
/// </summary>
internal static class CompressionStudy
{
    public const double LooseRatio = 0.8;
    public const int PathHours = 168;
    public const int Step = 4;
    public const double ResearchNotional = 5_000d;

    public static int Run(string root, string split)
    {
        var vision = Path.Combine(root, "artifacts", "data", "vision");
        var outDir = Path.Combine(root, "artifacts", "research", "compression-study");
        Directory.CreateDirectory(outDir);
        var prereg = Path.Combine(outDir, "preregistration.md");
        var passFile = Path.Combine(outDir, "validation-pass.txt");
        var isValidation = string.Equals(split, "Validation", StringComparison.OrdinalIgnoreCase);
        var isOos = string.Equals(split, "OOS", StringComparison.OrdinalIgnoreCase);
        if (!isValidation && !isOos && !string.Equals(split, "IS", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("--compression-study needs --split IS, Validation or OOS.");
            return 2;
        }

        if ((isValidation || isOos) && !File.Exists(prereg))
        {
            Console.Error.WriteLine($"Validation and OOS are locked until {prereg} exists.");
            return 3;
        }

        if (isOos && !File.Exists(passFile))
        {
            Console.Error.WriteLine($"OOS opens only for a candidate that passed Validation ({passFile}).");
            return 4;
        }

        var sw = Stopwatch.StartNew();
        var panel = HourlyPanel.Load(Path.Combine(vision, "panel-1h.bin"));
        var universe = new PanelUniverse(panel);
        var features = new PanelFeatures(universe);
        var splits = AlphaSplits.For(0, panel.Days);
        var hash = panel.Fingerprint();
        SimWindow window;
        if (isOos)
        {
            var vault = new OosVault(Path.Combine(root, "artifacts", "research", "registry", "oos-access.jsonl"));
            var ticket = vault.Open("compression-study:obs_compression_breakout_1h", hash, splits.Days,
                "Validation passed: " + File.ReadAllText(passFile).Trim());
            window = SimWindow.Oos(splits, ticket);
        }
        else
        {
            window = isValidation ? SimWindow.Validation(splits) : SimWindow.InSample(splits);
        }

        Console.WriteLine($"Panel {panel.Coins}x{panel.Hours} ({hash}) loaded in {sw.Elapsed:mm\\:ss}. {window.Split} hours {window.From}..{window.To}.");
        if (isValidation || isOos)
        {
            Console.WriteLine($"Pre-registration sha256 {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(prereg))).ToLowerInvariant()}");
        }

        var market = MarketIndex(universe);
        var btc = features.Btc;
        var tag = window.Split.ToLowerInvariant();
        File.WriteAllBytes(Path.Combine(outDir, $"{tag}-market.f64"), ToBytes(market));
        File.WriteAllBytes(Path.Combine(outDir, $"{tag}-btc.f64"), ToBytes(panel.Close[btc].Select(v => (double)v).ToArray()));

        var rows = new List<string>();
        var paths = new List<float[]>();
        var header = string.Join(',',
            "t", "coin", "symbol", "hour", "weekday", "dir72", "dir168", "dir336", "close",
            "hi72", "lo72", "hi168", "lo168", "hi336", "lo336",
            "vol24", "vol48", "vol720", "ratio", "ratio48",
            "ret24", "ret168", "ret720", "vr24", "vr4", "tk24", "tk4", "fund24", "fundz",
            "medqv", "dvol", "barrange", "avgrange168", "beta", "age",
            "btc_ret24", "btc_ret168", "btc_sma720", "btc_ratio", "breadth168", "mkt_ret168",
            "live_side", "base_side", "cons_side", "stress_side", "bucket");
        var gate = new object();
        var decisions = Enumerable.Range(window.From, window.To - window.From).Where(t => (t + 1) % Step == 0 && t > 721).ToArray();
        Parallel.ForEach(decisions, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, t =>
        {
            var local = new List<(string Row, float[] Path)>();
            MarketState? state = null;
            for (var c = 0; c < panel.Coins; c++)
            {
                if (!universe.Eligible(c, t))
                {
                    continue;
                }

                var fast = features.Vol(c, t - 1, 24);
                var slow = features.Vol(c, t - 1, 720);
                if (double.IsNaN(fast) || double.IsNaN(slow) || slow <= 0 || fast / slow >= LooseRatio)
                {
                    continue;
                }

                var close = (double)panel.Close[c][t];
                var hi72 = features.PriorHigh(c, t, 72);
                var lo72 = features.PriorLow(c, t, 72);
                var hi168 = features.PriorHigh(c, t, 168);
                var lo168 = features.PriorLow(c, t, 168);
                var hi336 = features.PriorHigh(c, t, 336);
                var lo336 = features.PriorLow(c, t, 336);
                var d72 = Dir(close, hi72, lo72);
                var d168 = Dir(close, hi168, lo168);
                var d336 = Dir(close, hi336, lo336);
                if (d72 == 0 && d168 == 0 && d336 == 0)
                {
                    continue;
                }

                state ??= features.Market(t, 168);
                var day = t / 24;
                var medqv = universe.MedianQuoteVolume[c][day];
                var dvol = universe.DailyVolatilityPercent[c][day];
                var bucket = CostProfiles.Bucket(double.IsFinite(medqv) ? (decimal)medqv : 0m);
                var live = (double)CostProfiles.TakerFeePercent + (double)CostProfiles.DefaultHalfSpreadPercent(bucket);
                var bfast = features.Vol(btc, t - 1, 24);
                var bslow = features.Vol(btc, t - 1, 720);
                var bsma = features.Sma(btc, t, 720);
                var bar = panel.Close[c][t] > 0 ? (panel.High[c][t] - panel.Low[c][t]) / (double)panel.Close[c][t] : double.NaN;
                var path = new float[PathHours * 4];
                var fund = 0d;
                for (var k = 1; k <= PathHours; k++)
                {
                    var h = t + k;
                    var o = (k - 1) * 4;
                    if (h >= window.To || float.IsNaN(panel.Close[c][h]))
                    {
                        path[o] = path[o + 1] = path[o + 2] = path[o + 3] = float.NaN;
                        continue;
                    }

                    var f = panel.Funding[c][h];
                    fund += float.IsNaN(f) ? 0d : f;
                    path[o] = (float)(panel.Close[c][h] / close);
                    path[o + 1] = (float)(panel.High[c][h] / close);
                    path[o + 2] = (float)(panel.Low[c][h] / close);
                    path[o + 3] = (float)fund;
                }

                var row = string.Join(',',
                    I(t), I(c), panel.Symbols[c], I((t + 1) % 24), I((int)panel.BarClose(t).DayOfWeek), I(d72), I(d168), I(d336), F(close),
                    F(hi72), F(lo72), F(hi168), F(lo168), F(hi336), F(lo336),
                    F(fast), F(features.Vol(c, t - 1, 48)), F(slow), F(fast / slow), F(features.Vol(c, t - 1, 48) / slow),
                    F(features.Ret(c, t, 24)), F(features.Ret(c, t, 168)), F(features.Ret(c, t, 720)),
                    F(features.VolumeRatio(c, t, 24)), F(features.VolumeRatio(c, t, 4, 168)),
                    F(features.TakerImbalance(c, t, 24)), F(features.TakerImbalance(c, t, 4)),
                    F(features.FundingSum(c, t, 24)), F(features.FundingZ(c, t)),
                    F(medqv), F(dvol), F(bar), F(features.AverageRange(c, t - 1, 168)), F(features.Beta(c, t)), I(day - universe.FirstDay[c]),
                    F(features.Ret(btc, t, 24)), F(features.Ret(btc, t, 168)), F(double.IsNaN(bsma) ? double.NaN : panel.Close[btc][t] / bsma - 1d),
                    F(double.IsNaN(bfast) || double.IsNaN(bslow) ? double.NaN : bfast / bslow), F(state.Breadth), F(state.MeanReturn),
                    F(live),
                    F(AlphaCosts.PerSidePercent(CostProfileKind.Base, medqv, dvol, ResearchNotional)),
                    F(AlphaCosts.PerSidePercent(CostProfileKind.Conservative, medqv, dvol, ResearchNotional)),
                    F(AlphaCosts.PerSidePercent(CostProfileKind.Stress, medqv, dvol, ResearchNotional)),
                    bucket.ToString());
                local.Add((row, path));
            }

            if (local.Count > 0)
            {
                lock (gate)
                {
                    foreach (var (row, path) in local)
                    {
                        rows.Add(row);
                        paths.Add(path);
                    }
                }
            }
        });

        var order = Enumerable.Range(0, rows.Count)
            .OrderBy(i => int.Parse(rows[i].AsSpan(0, rows[i].IndexOf(',')), CultureInfo.InvariantCulture))
            .ThenBy(i => rows[i])
            .ToArray();
        var csv = new StringBuilder(header).AppendLine();
        using (var bin = File.Create(Path.Combine(outDir, $"{tag}-paths.f32")))
        {
            var buffer = new byte[PathHours * 4 * sizeof(float)];
            foreach (var i in order)
            {
                csv.AppendLine(rows[i]);
                Buffer.BlockCopy(paths[i], 0, buffer, 0, buffer.Length);
                bin.Write(buffer);
            }
        }

        File.WriteAllText(Path.Combine(outDir, $"{tag}-events.csv"), csv.ToString());
        Console.WriteLine($"{rows.Count} candidate events written for {window.Split} in {sw.Elapsed:mm\\:ss}.");
        return 0;
    }

    private static int Dir(double close, double hi, double lo) =>
        double.IsNaN(hi) || double.IsNaN(lo) ? 0 : close > hi ? 1 : close < lo ? -1 : 0;

    /// <summary>Equal-weight cumulative index of eligible coins' hourly returns (1.0 at hour 0).</summary>
    private static double[] MarketIndex(PanelUniverse u)
    {
        var p = u.Panel;
        var index = new double[p.Hours];
        index[0] = 1d;
        for (var t = 1; t < p.Hours; t++)
        {
            double sum = 0;
            var n = 0;
            for (var c = 0; c < p.Coins; c++)
            {
                if (!u.Eligible(c, t))
                {
                    continue;
                }

                var a = p.Close[c][t - 1];
                var b = p.Close[c][t];
                if (float.IsNaN(a) || float.IsNaN(b) || a <= 0)
                {
                    continue;
                }

                sum += b / (double)a - 1d;
                n++;
            }

            index[t] = index[t - 1] * (1d + (n > 0 ? sum / n : 0d));
        }

        return index;
    }

    private static byte[] ToBytes(double[] values)
    {
        var bytes = new byte[values.Length * sizeof(double)];
        Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static string I(int v) => v.ToString(CultureInfo.InvariantCulture);

    private static string F(double v) => double.IsFinite(v) ? v.ToString("G7", CultureInfo.InvariantCulture) : "";
}
