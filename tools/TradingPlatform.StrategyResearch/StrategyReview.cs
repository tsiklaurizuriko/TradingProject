using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TradingPlatform.Backtesting;
using TradingPlatform.Domain.Market;
using TradingPlatform.Strategies.Engine;
using TradingPlatform.Strategies.Indicators;

namespace TradingPlatform.StrategyResearch;

/// <summary>
/// Replays a list of strategy variants on cached 5m klines, rolled up to each variant's timeframe.
/// Same flags as BacktestService. Writes one CSV row per trade; aggregation and the position cap happen downstream.
/// </summary>
internal static class StrategyReview
{
    private const decimal Capital = 10_000m;

    public static async Task<int> RunAsync(string root, string specPath, string outPath, int parallel, CancellationToken cancellationToken)
    {
        using var specDoc = JsonDocument.Parse(await File.ReadAllTextAsync(specPath, cancellationToken));
        var spec = specDoc.RootElement;
        var from = DateTimeOffset.Parse(spec.GetProperty("from").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
        var to = DateTimeOffset.Parse(spec.GetProperty("to").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
        var fetchFrom = DateTimeOffset.Parse(spec.GetProperty("fetchFrom").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
        var fee = spec.GetProperty("fee").GetDecimal();
        var slip = spec.GetProperty("slippage").GetDecimal();
        var symbols = spec.GetProperty("symbols").EnumerateArray().Select(x => x.GetString()!).ToArray();
        var variants = spec.GetProperty("variants").EnumerateArray().Select(Variant.From).ToArray();
        // "1d" loads native daily klines, so long daily histories do not need years of 5m bars. Only 1d variants run then.
        var baseFrame = spec.TryGetProperty("baseTimeframe", out var bf) ? bf.GetString() ?? "5m" : "5m";
        var cacheDir = Path.Combine(root, "artifacts", "strategy-validation-cache");
        var validator = new StrategyDefinitionValidator();

        using var http = new HttpClient { BaseAddress = new Uri("https://fapi.binance.com/"), Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("TradingPlatformStrategyReview/1.0");

        var rows = new ConcurrentBag<string>();
        var frames = variants.Select(v => v.Timeframe).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Console.WriteLine($"review {from:yyyy-MM-dd} -> {to:yyyy-MM-dd}, {variants.Length} variants, {symbols.Length} coins, frames {string.Join(",", frames)}");
        var done = 0;
        foreach (var symbol in symbols)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<MarketCandle> five;
            try
            {
                var (bars, _, _) = await ResearchKlineCache.LoadAsync(http, cacheDir, symbol, baseFrame, fetchFrom, to, cancellationToken);
                five = bars.Where(b => b.IsClosed).OrderBy(b => b.OpenTime).ToList();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"{symbol}: {ex.Message}");
                continue;
            }

            if (five.Count < (baseFrame == "1d" ? 120 : 500))
            {
                continue;
            }

            var series = baseFrame == "1d"
                ? new Dictionary<string, List<MarketCandle>>(StringComparer.OrdinalIgnoreCase) { ["1d"] = five.ToList() }
                : frames.Concat(["1h", "1d"]).Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(tf => tf, tf => Roll(five, tf), StringComparer.OrdinalIgnoreCase);
            Parallel.ForEach(variants, new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = cancellationToken }, variant =>
            {
                if (variant.Symbols is { Count: > 0 } && !variant.Symbols.Contains(symbol))
                {
                    return;
                }

                if (!series.TryGetValue(variant.Timeframe, out var bars) || bars.Count < 60)
                {
                    return;
                }

                try
                {
                    var definition = validator.Parse(variant.Definition);
                    definition.Symbol = symbol;
                    var template = definition.Template ?? "";
                    CausalIndicatorCache? higher = null;
                    if (StrategyMarketContext.NeedsHigherTimeframe(template))
                    {
                        var frame = StrategyMarketContext.HigherTimeframeFor(template) == TradingPlatform.Domain.Trading.Timeframe.OneDay ? "1d" : "1h";
                        higher = new CausalIndicatorCache(series[frame]);
                    }

                    var result = new BacktestReplay(new StrategyEngine()).Run(
                        definition,
                        bars,
                        Settings(variant, template, from, to, fee, slip),
                        new CausalIndicatorCache(bars),
                        higherTimeframeCache: higher,
                        symbol: symbol);
                    foreach (var t in result.Trades)
                    {
                        rows.Add(string.Create(CultureInfo.InvariantCulture,
                            $"{variant.Id},{symbol},{t.Side},{t.OpenedAt:O},{t.ClosedAt:O},{t.EntryPrice},{t.ExitPrice},{t.Quantity},{t.PnL},{t.Fees},{t.GrossPnl},{t.Reason.Replace(',', ';')}"));
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"{variant.Id} {symbol}: {ex.GetType().Name} {ex.Message}");
                }
            });
            done++;
            Console.WriteLine($"  {done}/{symbols.Length} {symbol} 5m={five.Count} rows={rows.Count}");
        }

        var sb = new StringBuilder("variant,symbol,side,opened,closed,entry,exit,qty,pnl,fees,gross,reason\n");
        foreach (var row in rows)
        {
            sb.Append(row).Append('\n');
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        await File.WriteAllTextAsync(outPath, sb.ToString(), cancellationToken);
        Console.WriteLine($"wrote {rows.Count} trades to {outPath}");
        return 0;
    }

    private static ReplaySettings Settings(Variant v, string template, DateTimeOffset from, DateTimeOffset to, decimal fee, decimal slip)
    {
        var maxHold = v.MaxHoldBars ?? (StrategyTemplateKeys.IsFlatRange(template)
            ? FlatRangeStrategy.MaxHoldHours
            : StrategyTemplateKeys.IsObservation(template)
                ? ObservationStrategies.MaxHoldHours(template)
                : RefactoredStrategyEvaluator.MaxHoldBars(template));
        return new ReplaySettings(
            from,
            to,
            Capital,
            v.Risk,
            v.Leverage,
            fee,
            slip,
            v.Stop,
            v.Take,
            MaxDailyLossPercent: 0m,
            MaxPortfolioRiskPercent: 100m,
            MaxSimultaneousPositions: 1,
            MaxConsecutiveLosses: 1000,
            CooldownMinutes: v.CooldownMinutes,
            MinimumLiquidationSafetyBufferPercent: 0.1m,
            HonorSuggestedStops: v.LiveBook
                ? StrategyTemplateKeys.IsFlatRange(template) || StrategyTemplateKeys.IsObservation(template)
                : StrategyTemplateKeys.IsFlatRange(template) || StrategyTemplateKeys.IsImported(template) || StrategyTemplateKeys.IsRefactored(template) || StrategyTemplateKeys.IsObservation(template),
            MaxHoldBars: maxHold,
            BookStopsOff: v.LiveBook ? false : v.BookStopsOff ?? StrategyTemplateKeys.IsImported(template),
            PreserveNullTake: !v.LiveBook && StrategyTemplateKeys.IsRefactored(template),
            BreakEvenAtR: v.BreakEvenAtR);
    }

    private static List<MarketCandle> Roll(IReadOnlyList<MarketCandle> five, string timeframe)
    {
        var minutes = timeframe switch
        {
            "5m" => 5,
            "15m" => 15,
            "30m" => 30,
            "1h" => 60,
            "2h" => 120,
            "4h" => 240,
            "1d" => 1440,
            _ => throw new ArgumentException($"timeframe {timeframe} is not rolled from 5m")
        };
        if (minutes == 5)
        {
            return five.ToList();
        }

        var span = TimeSpan.FromMinutes(minutes);
        var need = minutes / 5;
        var output = new List<MarketCandle>(five.Count / need + 1);
        MarketCandle? cur = null;
        var count = 0;
        foreach (var bar in five)
        {
            var bucket = new DateTimeOffset(bar.OpenTime.UtcTicks - bar.OpenTime.UtcTicks % span.Ticks, TimeSpan.Zero);
            if (cur is null || cur.OpenTime != bucket)
            {
                if (cur is not null && count == need)
                {
                    output.Add(cur);
                }

                cur = new MarketCandle
                {
                    OpenTime = bucket,
                    CloseTime = bucket + span - TimeSpan.FromMilliseconds(1),
                    Open = bar.Open,
                    High = bar.High,
                    Low = bar.Low,
                    Close = bar.Close,
                    Volume = bar.Volume,
                    TakerBuyVolume = bar.TakerBuyVolume,
                    IsClosed = true,
                    ExchangeTimestamp = bucket + span
                };
                count = 1;
                continue;
            }

            cur.High = Math.Max(cur.High, bar.High);
            cur.Low = Math.Min(cur.Low, bar.Low);
            cur.Close = bar.Close;
            cur.Volume += bar.Volume;
            cur.TakerBuyVolume += bar.TakerBuyVolume;
            count++;
        }

        if (cur is not null && count == need)
        {
            output.Add(cur);
        }

        return output;
    }

    private sealed record Variant(
        string Id,
        string Timeframe,
        string Definition,
        decimal Risk,
        decimal Leverage,
        decimal Stop,
        decimal Take,
        int CooldownMinutes,
        int? MaxHoldBars,
        bool? BookStopsOff,
        decimal BreakEvenAtR,
        HashSet<string>? Symbols,
        bool LiveBook)
    {
        public static Variant From(JsonElement e) => new(
            e.GetProperty("id").GetString()!,
            e.GetProperty("timeframe").GetString()!,
            e.GetProperty("definition").GetString()!,
            e.GetProperty("risk").GetDecimal(),
            e.GetProperty("leverage").GetDecimal(),
            e.GetProperty("stop").GetDecimal(),
            e.GetProperty("take").GetDecimal(),
            e.TryGetProperty("cooldownMinutes", out var cd) ? cd.GetInt32() : 30,
            e.TryGetProperty("maxHoldBars", out var mh) && mh.ValueKind == JsonValueKind.Number ? mh.GetInt32() : null,
            e.TryGetProperty("bookStopsOff", out var bs) && bs.ValueKind is JsonValueKind.True or JsonValueKind.False ? bs.GetBoolean() : null,
            e.TryGetProperty("breakEvenAtR", out var be) ? be.GetDecimal() : 0m,
            e.TryGetProperty("symbols", out var sy) && sy.ValueKind == JsonValueKind.Array
                ? sy.EnumerateArray().Select(x => x.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : null,
            e.TryGetProperty("liveBook", out var lb) && lb.ValueKind == JsonValueKind.True);
    }
}
