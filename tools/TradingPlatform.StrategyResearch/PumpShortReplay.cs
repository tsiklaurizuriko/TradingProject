using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TradingPlatform.Domain.Market;
using TradingPlatform.News;

namespace TradingPlatform.StrategyResearch;

/// <summary>
/// Replays the live pump-short rules on Binance 1-minute history. Entry, the 15-minute turn, the follow stop,
/// wick retries and loss re-entries call <see cref="UnexplainedPumpShort"/> directly. The news check cannot be replayed:
/// every pump counts as unexplained, except coins the live model judged to have a catalyst on that day.
/// Each trade is tagged with whether its coin's current Binance bracket fits the 6.5% stop at 9x without extra margin.
/// </summary>
internal static class PumpShortReplay
{
    private const decimal TakerFeePercent = 0.05m;

    /// <summary>Every replayed trade uses this margin. The sweep scales results from it to equity-based sizes.</summary>
    private const decimal ReplayMarginUsdt = 20m;
    private static decimal SlippagePercent = 0.10m;
    private static readonly UnexplainedPumpOptions Options = new();
    private static readonly SemaphoreSlim Gate = new(4);

    private sealed record Bar(long Open, decimal O, decimal H, decimal L, decimal C, decimal QuoteVolume);

    private sealed record BracketRow(decimal Floor, decimal Cap, decimal Rate, decimal Amount, int MaxLeverage);

    private sealed class Ticket
    {
        public decimal PumpHigh;
        public decimal Entry;
        public long EnteredAt;
        public decimal Quantity;
        public decimal Notional;
        public decimal BestMark;
        public long BestMarkAt;
        public decimal TrailMark;
        public decimal DisasterStop;
        public decimal RestingStop;
        public bool Closed;
        public long ClosedAt;
        public decimal Exit;
        public string Reason = string.Empty;
        public decimal Net;
        public decimal Funding;
        public bool Cooled;
        public bool WickRetry;
        public bool FollowsWick;
        public bool LossReentry;
    }

    /// <summary>One set of rules for the sweep. The live defaults are 150%, 6.5% and 3 loss re-entries.</summary>
    private sealed record Variant(string Name, UnexplainedPumpOptions Options, decimal StopPercent, int MaxLossReentries)
    {
        public static readonly Variant Live = new("live", new UnexplainedPumpOptions(), UnexplainedPumpShort.MaxStopPercent, UnexplainedPumpShort.MaxLossReentries);

        /// <summary>Added to the loss re-entry count so the live limit of three acts as this variant's limit.</summary>
        public int ReentryOffset => UnexplainedPumpShort.MaxLossReentries - MaxLossReentries;
    }

    private sealed record Trade(
        string Coin,
        DateTimeOffset Entered,
        DateTimeOffset Closed,
        decimal Entry,
        decimal Exit,
        decimal Rise,
        decimal Leverage,
        decimal Notional,
        decimal TopUp,
        decimal Net,
        decimal Funding,
        string Reason,
        bool NeedsTopUp,
        bool NewsCatalyst);

    public static async Task<int> RunAsync(string root, int days, decimal slippagePercent, CancellationToken cancellationToken)
    {
        SlippagePercent = slippagePercent;
        var cacheDir = Path.Combine(root, "artifacts", "pump-short-replay");
        Directory.CreateDirectory(cacheDir);
        using var http = new HttpClient { BaseAddress = new Uri("https://fapi.binance.com/"), Timeout = TimeSpan.FromSeconds(30) };
        var symbols = Universe(root);
        var brackets = await BracketsAsync(cancellationToken);
        var catalysts = Catalysts(root);
        var now = DateTimeOffset.UtcNow;
        var from = now.AddDays(-days);
        Console.WriteLine($"Pump short replay: {symbols.Count} coins, {days} days from {from:yyyy-MM-dd}.");

        var episodes = new List<(string Symbol, long Start, long End)>();
        var screens = await Task.WhenAll(symbols.Select(symbol => ScreenAsync(http, symbol, days, now, Options.MinRise, cancellationToken)));
        foreach (var (symbol, windows) in screens)
        {
            episodes.AddRange(windows.Select(window => (symbol, window.Start, window.End)));
        }

        Console.WriteLine($"{episodes.Count} pump windows with a possible 150% day.");
        var trades = new List<Trade>();
        foreach (var group in episodes.GroupBy(item => item.Symbol))
        {
            var tickets = new List<Ticket>();
            foreach (var episode in group.OrderBy(item => item.Start))
            {
                var bars = await MinuteBarsAsync(http, cacheDir, episode.Symbol, episode.Start - 86_400_000L, episode.End, cancellationToken);
                if (bars.Count < 1500)
                {
                    continue;
                }

                var funding = await FundingAsync(http, cacheDir, episode.Symbol, episode.Start - 86_400_000L, episode.End, cancellationToken);
                foreach (var ticket in tickets.Where(item => item.Closed))
                {
                    ticket.Cooled = true;
                }

                trades.AddRange(Simulate(episode.Symbol, bars, FifteenMinute(bars), funding, tickets, brackets, catalysts, Variant.Live));
            }
        }

        Report(root, trades, days);
        return 0;
    }

    /// <summary>
    /// Runs every variant over the same pump windows. Each episode is read once and replayed for all variants in parallel.
    /// The screen uses the lowest rise in <paramref name="rises"/>; a higher rise is filtered again inside the replay.
    /// </summary>
    public static async Task<int> RunSweepAsync(string root, int days, decimal slippagePercent, IReadOnlyList<decimal> rises, decimal startEquity, CancellationToken cancellationToken)
    {
        SlippagePercent = slippagePercent;
        var cacheDir = Path.Combine(root, "artifacts", "pump-short-replay");
        Directory.CreateDirectory(cacheDir);
        using var http = new HttpClient { BaseAddress = new Uri("https://fapi.binance.com/"), Timeout = TimeSpan.FromSeconds(30) };
        var symbols = Universe(root);
        var brackets = await BracketsAsync(cancellationToken);
        var catalysts = Catalysts(root);
        var now = DateTimeOffset.UtcNow;
        var variants = Variants(rises);
        var screenRise = rises.Min();
        Console.WriteLine($"Pump short sweep: {variants.Count} variants, {symbols.Count} coins, {days} days, screen at {screenRise * 100m:0}%.");

        var screens = await Task.WhenAll(symbols.Select(symbol => ScreenAsync(http, symbol, days, now, screenRise, cancellationToken)));
        var episodes = screens.SelectMany(item => item.Windows.Select(window => (item.Symbol, window.Start, window.End))).ToList();
        Console.WriteLine($"{episodes.Count} pump windows.");

        var trades = variants.Select(_ => new List<Trade>()).ToArray();
        var done = 0;
        foreach (var group in episodes.GroupBy(item => item.Symbol))
        {
            var tickets = variants.Select(_ => new List<Ticket>()).ToArray();
            foreach (var episode in group.OrderBy(item => item.Start))
            {
                done++;
                var bars = await MinuteBarsAsync(http, cacheDir, episode.Symbol, episode.Start - 86_400_000L, episode.End, cancellationToken);
                if (bars.Count < 1500)
                {
                    continue;
                }

                var funding = await FundingAsync(http, cacheDir, episode.Symbol, episode.Start - 86_400_000L, episode.End, cancellationToken);
                var fifteen = FifteenMinute(bars);
                Parallel.For(0, variants.Count, v =>
                {
                    foreach (var ticket in tickets[v].Where(item => item.Closed))
                    {
                        ticket.Cooled = true;
                    }

                    trades[v].AddRange(Simulate(episode.Symbol, bars, fifteen, funding, tickets[v], brackets, catalysts, variants[v]).ToList());
                });

                if (done % 50 == 0)
                {
                    Console.WriteLine($"  {done}/{episodes.Count} windows replayed.");
                }
            }
        }

        SweepReport(root, variants, trades, now.AddDays(-days / 2.0), startEquity);
        return 0;
    }

    private static List<Variant> Variants(IReadOnlyList<decimal> rises)
    {
        var result = new List<Variant>();
        foreach (var rise in rises)
        {
            foreach (var stop in new[] { 6.5m, 9m, 11.1m })
            {
                foreach (var reentries in new[] { 0, 1, 3 })
                {
                    foreach (var (trail, tight, tightenAfter) in new[] { (30m, 20m, 30m), (20m, 15m, 20m) })
                    {
                        var options = new UnexplainedPumpOptions
                        {
                            MinRise = rise,
                            TrailPercent = trail,
                            TightTrailPercent = tight,
                            TightenAfterPercent = tightenAfter
                        };
                        var name = FormattableString.Invariant($"rise {rise * 100m:0}% stop {stop}% reentry {reentries} trail {trail}/{tight}");
                        result.Add(new Variant(name, options, stop, reentries));
                    }
                }
            }
        }

        return result;
    }

    private static void SweepReport(string root, List<Variant> variants, List<Trade>[] trades, DateTimeOffset split, decimal startEquity)
    {
        var rows = new List<(Variant Variant, int Count, decimal Net, decimal First, decimal Second, decimal Drawdown, decimal Top20, (decimal Final, decimal Drawdown)[] Compound)>();
        for (var v = 0; v < variants.Count; v++)
        {
            var list = trades[v];
            var (_, drawdown) = Compound(list, startEquity, 0m, 0m);
            rows.Add((
                variants[v],
                list.Count,
                list.Sum(item => item.Net),
                list.Where(item => item.Entered < split).Sum(item => item.Net),
                list.Where(item => item.Entered >= split).Sum(item => item.Net),
                drawdown,
                list.OrderByDescending(item => item.Net).Take(20).Sum(item => item.Net),
                [Compound(list, startEquity, 0.05m, 0m), Compound(list, startEquity, 0.07m, 0m), Compound(list, startEquity, 0.10m, 0m), Compound(list, startEquity, 0.07m, 100m)]));
        }

        var csv = new StringBuilder("variant,trades,net_fixed_20,first_half,second_half,max_dd_pct_fixed,top20_net,final_5pct,dd_5pct,final_7pct,dd_7pct,final_10pct,dd_10pct,final_7pct_cap100,dd_7pct_cap100\n");
        foreach (var row in rows)
        {
            csv.AppendLine(string.Join(',',
                "\"" + row.Variant.Name + "\"",
                row.Count,
                F(row.Net), F(row.First), F(row.Second), F(row.Drawdown), F(row.Top20),
                string.Join(',', row.Compound.Select(item => F(item.Final) + "," + F(item.Drawdown)))));
        }

        File.WriteAllText(Path.Combine(root, "artifacts", "pump-short-replay", "sweep.csv"), csv.ToString());
        Console.WriteLine();
        Console.WriteLine($"Fixed 20 USDT margin, start equity {startEquity:0}. Halves split at {split:yyyy-MM-dd}. Sorted by net. Written to artifacts/pump-short-replay/sweep.csv.");
        Console.WriteLine($"{"variant",-48} {"trades",6} {"net",8} {"1st half",9} {"2nd half",9} {"maxDD%",7} {"top20",8} | {"5% eq",10} {"dd",5} {"7% eq",10} {"dd",5} {"10% eq",10} {"dd",5} {"7% cap100",10} {"dd",5}");
        foreach (var row in rows.OrderByDescending(item => item.Net))
        {
            Console.WriteLine(
                $"{row.Variant.Name,-48} {row.Count,6} {row.Net,8:0} {row.First,9:0} {row.Second,9:0} {row.Drawdown,7:0.0} {row.Top20,8:0} | "
                + string.Join(' ', row.Compound.Select(item => $"{item.Final,10:0} {item.Drawdown,5:0}")));
        }

        static string F(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Realized equity curve. Zero <paramref name="fraction"/> keeps the 20 USDT margin; otherwise each entry uses that share of
    /// realized equity as margin, capped at <paramref name="cap"/> when it is above zero. Profit scales with margin.
    /// Returns final equity and the largest drop from a peak in percent.
    /// </summary>
    private static (decimal Final, decimal Drawdown) Compound(List<Trade> trades, decimal startEquity, decimal fraction, decimal cap)
    {
        var events = trades.Select((trade, i) => (Time: trade.Entered, Close: false, Index: i))
            .Concat(trades.Select((trade, i) => (Time: trade.Closed, Close: true, Index: i)))
            .OrderBy(item => item.Time)
            .ThenByDescending(item => item.Close)
            .ToList();
        var scale = new decimal[trades.Count];
        var equity = startEquity;
        var peak = startEquity;
        var drawdown = 0m;
        foreach (var (_, close, index) in events)
        {
            if (!close)
            {
                var margin = fraction <= 0m ? ReplayMarginUsdt : Math.Max(0m, equity * fraction);
                if (cap > 0m)
                {
                    margin = Math.Min(margin, cap);
                }

                scale[index] = margin / ReplayMarginUsdt;
                continue;
            }

            equity += trades[index].Net * scale[index];
            peak = Math.Max(peak, equity);
            drawdown = Math.Max(drawdown, peak <= 0m ? 0m : (peak - equity) / peak * 100m);
        }

        return (equity, drawdown);
    }

    private static IEnumerable<Trade> Simulate(
        string symbol,
        List<Bar> bars,
        List<MarketCandle> fifteen,
        List<(long Time, decimal Rate)> funding,
        List<Ticket> tickets,
        IReadOnlyDictionary<string, List<BracketRow>> brackets,
        HashSet<string> catalysts,
        Variant variant)
    {
        var options = variant.Options;
        var (leverage, rate, amount) = Leverage(symbol, brackets);
        var notional = ReplayMarginUsdt * leverage;
        var topUp = UnexplainedPumpShort.TopUpMargin(leverage, rate, amount, 1m, ReplayMarginUsdt);
        var window = new LinkedList<int>();
        decimal quote = 0m;
        var closedFifteen = 0;
        Ticket? open = null;
        decimal openRise = 0m;
        for (var i = 0; i < bars.Count; i++)
        {
            var bar = bars[i];
            quote += bar.QuoteVolume;
            while (window.Count > 0 && bars[window.Last!.Value].H <= bar.H)
            {
                window.RemoveLast();
            }

            window.AddLast(i);
            var first = i - 1439;
            if (first > 0)
            {
                quote -= bars[first - 1].QuoteVolume;
            }

            while (window.First!.Value < first)
            {
                window.RemoveFirst();
            }

            var closeAt = bar.Open + 60_000L;
            if (open is not null)
            {
                if (Manage(open, bar, closeAt, options))
                {
                    open.ClosedAt = closeAt;
                    open.Funding = FundingPaid(open, funding, bars);
                    open.Net = Net(open) + open.Funding;
                    Finish(open, closeAt);
                    yield return ToTrade(symbol, open, openRise, leverage, topUp, catalysts);
                    open = null;
                }

                continue;
            }

            if (first < 0 || bars[first].Open != bar.Open - 1_439L * 60_000L)
            {
                continue;
            }

            var high24 = bars[window.First.Value].H;
            var base24 = bars[first].O;
            var last = bar.C;
            var change = (last / base24 - 1m) * 100m;
            foreach (var ticket in tickets.Where(item => item.Closed && !item.Cooled && !item.WickRetry))
            {
                if (UnexplainedPumpShort.RiseHasEnded(high24, last, change, options.MinRise))
                {
                    ticket.Cooled = true;
                }
            }

            var move = UnexplainedPumpShort.Measure(high24, last, change, options.MinRise);
            if (move is null || quote < options.MinQuoteVolume)
            {
                continue;
            }

            while (closedFifteen < fifteen.Count && fifteen[closedFifteen].CloseTime.ToUnixTimeMilliseconds() < closeAt)
            {
                closedFifteen++;
            }

            var recent = fifteen.GetRange(Math.Max(0, closedFifteen - 97), Math.Min(97, closedFifteen));
            var dump = UnexplainedPumpShort.Reversal(move.PumpHigh, last, recent, options.ReversalDrop, options.MaxDropFromHigh);
            if (!dump.Confirmed || !MaySend(tickets, move.PumpHigh, variant.ReentryOffset))
            {
                continue;
            }

            var fill = last * (1m - SlippagePercent / 100m);
            var prior = tickets.ToList();
            var followsWick = prior.LastOrDefault() is { Closed: true, WickRetry: true };
            var consumed = followsWick ? prior.LastOrDefault(item => item.Closed && !item.WickRetry) : prior.LastOrDefault(item => item.Closed);
            open = new Ticket
            {
                PumpHigh = move.PumpHigh,
                Entry = fill,
                EnteredAt = closeAt,
                Notional = notional,
                Quantity = notional / fill,
                DisasterStop = UnexplainedPumpShort.StopPrice(fill, variant.StopPercent),
                FollowsWick = followsWick,
                LossReentry = consumed is not null && UnexplainedPumpShort.LossReentry(consumed.Cooled, followsWick, consumed.Net < 0m, LossReentries(prior) + variant.ReentryOffset)
            };
            open.RestingStop = open.DisasterStop;
            openRise = move.Rise;
            tickets.Add(open);
        }

        if (open is not null)
        {
            var lastBar = bars[^1];
            open.Exit = lastBar.C * (1m + SlippagePercent / 100m);
            open.Reason = "Still open at the end of the data.";
            open.ClosedAt = lastBar.Open + 60_000L;
            open.Funding = FundingPaid(open, funding, bars);
            open.Net = Net(open) + open.Funding;
            Finish(open, lastBar.Open + 60_000L);
            yield return ToTrade(symbol, open, openRise, leverage, topUp, catalysts);
        }
    }

    /// <summary>One closed 1-minute bar against an open short. The stop as it stood before the bar is checked against the bar high first.</summary>
    private static bool Manage(Ticket ticket, Bar bar, long closeAt, UnexplainedPumpOptions options)
    {
        if (ticket.RestingStop > 0m && bar.H >= ticket.RestingStop)
        {
            var through = Math.Max(ticket.RestingStop, bar.O);
            ticket.Exit = through * (1m + SlippagePercent / 100m);
            ticket.Reason = ticket.RestingStop < ticket.DisasterStop ? UnexplainedPumpShort.TurnedUp : "Disaster stop.";
            return true;
        }

        if (ticket.BestMark <= 0m || bar.L < ticket.BestMark)
        {
            ticket.BestMark = bar.L;
            ticket.BestMarkAt = bar.Open + 30_000L;
        }

        var now = DateTimeOffset.FromUnixTimeMilliseconds(closeAt);
        if (UnexplainedPumpShort.PromoteClosedLow(
                ticket.Entry,
                ticket.BestMark,
                DateTimeOffset.FromUnixTimeMilliseconds(ticket.BestMarkAt),
                ticket.TrailMark,
                now,
                options.FastTrailAfterPercent,
                out var closedLow))
        {
            ticket.TrailMark = closedLow;
        }

        var mark = bar.C;
        var follow = UnexplainedPumpShort.Follow(ticket.Entry, ticket.TrailMark, ticket.DisasterStop, options.TrailPercent, options.TightTrailPercent, options.TightenAfterPercent);
        if (follow.Following && follow.Stop > mark && follow.Stop < ticket.RestingStop)
        {
            ticket.RestingStop = follow.Stop;
        }

        if (UnexplainedPumpShort.TrailOverrun(follow, mark, ticket.RestingStop))
        {
            ticket.Exit = mark * (1m + SlippagePercent / 100m);
            ticket.Reason = UnexplainedPumpShort.TurnedUp;
            return true;
        }

        if (mark > ticket.PumpHigh * (1m + options.StopBuffer))
        {
            ticket.Exit = mark * (1m + SlippagePercent / 100m);
            ticket.Reason = "Price went through the band above the pump.";
            return true;
        }

        if (closeAt - ticket.EnteredAt >= options.MaxHoldHours * 3_600_000L)
        {
            ticket.Exit = mark * (1m + SlippagePercent / 100m);
            ticket.Reason = "Hold time elapsed.";
            return true;
        }

        return false;
    }

    private static void Finish(Ticket ticket, long closeAt)
    {
        ticket.Closed = true;
        ticket.ClosedAt = closeAt;
        if (!ticket.FollowsWick && UnexplainedPumpShort.WickStop(ticket.Entry, ticket.BestMark, TimeSpan.FromMilliseconds(closeAt - ticket.EnteredAt)))
        {
            ticket.WickRetry = true;
        }
    }

    private static bool MaySend(List<Ticket> mine, decimal pumpHigh, int reentryOffset)
    {
        var openNow = mine.Any(item => !item.Closed);
        var latest = mine.LastOrDefault();
        var wick = latest is { Closed: true, WickRetry: true };
        var consumed = wick ? mine.LastOrDefault(item => item.Closed && !item.WickRetry) : latest is { Closed: true } ? latest : null;
        return UnexplainedPumpShort.ReentryBlock(
            openNow,
            pumpHigh,
            consumed?.PumpHigh,
            consumed?.Cooled == true,
            wick,
            consumed is { Net: < 0m },
            LossReentries(mine) + reentryOffset) is null;
    }

    private static int LossReentries(IEnumerable<Ticket> mine) =>
        mine.Count(item => item.LossReentry && !item.Cooled && !item.WickRetry);

    private static decimal Net(Ticket ticket)
    {
        var gross = (ticket.Entry - ticket.Exit) * ticket.Quantity;
        var fees = (ticket.Entry + ticket.Exit) * ticket.Quantity * TakerFeePercent / 100m;
        return gross - fees;
    }

    /// <summary>A short receives a positive funding rate and pays a negative one.</summary>
    private static decimal FundingPaid(Ticket ticket, List<(long Time, decimal Rate)> funding, List<Bar> bars)
    {
        var total = 0m;
        foreach (var (time, rate) in funding)
        {
            if (time <= ticket.EnteredAt || time > ticket.ClosedAt)
            {
                continue;
            }

            var price = bars.LastOrDefault(bar => bar.Open <= time)?.C ?? ticket.Entry;
            total += rate * ticket.Quantity * price;
        }

        return total;
    }

    private static Trade ToTrade(string symbol, Ticket ticket, decimal rise, decimal leverage, decimal topUp, HashSet<string> catalysts)
    {
        var entered = DateTimeOffset.FromUnixTimeMilliseconds(ticket.EnteredAt);
        return new Trade(
            symbol,
            entered,
            DateTimeOffset.FromUnixTimeMilliseconds(ticket.ClosedAt),
            ticket.Entry,
            ticket.Exit,
            rise,
            leverage,
            ticket.Notional,
            topUp,
            ticket.Net,
            ticket.Funding,
            ticket.Reason,
            topUp > 0m,
            catalysts.Contains(symbol + "|" + entered.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
    }

    /// <summary>9x capped by the coin's max leverage, and the bracket that holds 20 USDT at that leverage.</summary>
    private static (decimal Leverage, decimal Rate, decimal Amount) Leverage(string symbol, IReadOnlyDictionary<string, List<BracketRow>> brackets)
    {
        if (!brackets.TryGetValue(symbol, out var rows) || rows.Count == 0)
        {
            return (UnexplainedPumpShort.OrderLeverage, 0.01m, 0m);
        }

        var cap = rows.Max(row => row.MaxLeverage);
        var leverage = cap > 0 ? Math.Min(cap, UnexplainedPumpShort.OrderLeverage) : UnexplainedPumpShort.OrderLeverage;
        var notional = ReplayMarginUsdt * leverage;
        var row = rows.FirstOrDefault(item => notional >= item.Floor && notional < item.Cap) ?? rows[^1];
        return (leverage, row.Rate, row.Amount);
    }

    private static List<MarketCandle> FifteenMinute(List<Bar> bars)
    {
        var result = new List<MarketCandle>();
        foreach (var group in bars.GroupBy(bar => bar.Open - bar.Open % 900_000L).OrderBy(group => group.Key))
        {
            var items = group.OrderBy(bar => bar.Open).ToList();
            result.Add(new MarketCandle
            {
                OpenTime = DateTimeOffset.FromUnixTimeMilliseconds(group.Key),
                CloseTime = DateTimeOffset.FromUnixTimeMilliseconds(group.Key + 899_999L),
                Open = items[0].O,
                High = items.Max(bar => bar.H),
                Low = items.Min(bar => bar.L),
                Close = items[^1].C,
                IsClosed = true
            });
        }

        return result;
    }

    private static List<string> Universe(string root)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src", "TradingPlatform.Api", "data", "futures-universe.json")));
        return doc.RootElement.GetProperty("Contracts").EnumerateArray()
            .Where(item => item.GetProperty("QuoteAsset").GetString() == "USDT"
                && item.GetProperty("ContractType").GetString() == "PERPETUAL"
                && item.GetProperty("Status").GetString() == "TRADING")
            .Select(item => item.GetProperty("Symbol").GetString()!)
            .ToList();
    }

    private static async Task<Dictionary<string, List<BracketRow>>> BracketsAsync(CancellationToken cancellationToken)
    {
        using var web = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        using var response = await web.PostAsync(
            "https://www.binance.com/bapi/futures/v1/friendly/future/common/brackets",
            new StringContent("{}", Encoding.UTF8, "application/json"),
            cancellationToken);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var result = new Dictionary<string, List<BracketRow>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in doc.RootElement.GetProperty("data").GetProperty("brackets").EnumerateArray())
        {
            result[item.GetProperty("symbol").GetString()!] = item.GetProperty("riskBrackets").EnumerateArray()
                .Select(row => new BracketRow(
                    row.GetProperty("bracketNotionalFloor").GetDecimal(),
                    row.GetProperty("bracketNotionalCap").GetDecimal(),
                    row.GetProperty("bracketMaintenanceMarginRate").GetDecimal(),
                    row.GetProperty("cumFastMaintenanceAmount").GetDecimal(),
                    row.GetProperty("maxOpenPosLeverage").GetInt32()))
                .OrderBy(row => row.Floor)
                .ToList();
        }

        return result;
    }

    /// <summary>Coin and UTC day pairs where the live model found a real cause. The live desk would not have shorted them.</summary>
    private static HashSet<string> Catalysts(string root)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dir = Path.Combine(root, "src", "TradingPlatform.Api", "logs");
        if (!Directory.Exists(dir))
        {
            return result;
        }

        var pattern = new Regex(@"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d+ [+-]\d{2}:\d{2}) \[INF\] UnexplainedPump (\S+) model catalyst", RegexOptions.Compiled);
        foreach (var file in Directory.EnumerateFiles(dir, "api-*.log"))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                var match = pattern.Match(line);
                if (match.Success && DateTimeOffset.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
                {
                    result.Add(match.Groups[2].Value + "|" + at.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// A 24-hour rise of 150% needs the high of two neighbouring days to be at least 2.5 times their low.
    /// Each such day becomes a window from the day before to three days after, merged when they overlap.
    /// </summary>
    private static async Task<(string Symbol, List<(long Start, long End)> Windows)> ScreenAsync(
        HttpClient http,
        string symbol,
        int days,
        DateTimeOffset now,
        decimal minRise,
        CancellationToken cancellationToken)
    {
        var daily = await KlinesAsync(http, symbol, "1d", null, null, Math.Min(1500, days + 2), cancellationToken);
        var windows = new List<(long Start, long End)>();
        var from = now.AddDays(-days).ToUnixTimeMilliseconds();
        var end = now.ToUnixTimeMilliseconds();
        for (var i = 1; i < daily.Count; i++)
        {
            if (daily[i].Open < from)
            {
                continue;
            }

            var high = Math.Max(daily[i - 1].H, daily[i].H);
            var low = Math.Min(daily[i - 1].L, daily[i].L);
            if (low <= 0m || high / low < 1m + minRise)
            {
                continue;
            }

            var start = daily[i - 1].Open;
            var stop = Math.Min(end, daily[i].Open + 4L * 86_400_000L);
            if (windows.Count > 0 && start <= windows[^1].End)
            {
                windows[^1] = (windows[^1].Start, Math.Max(windows[^1].End, stop));
            }
            else
            {
                windows.Add((start, stop));
            }
        }

        return (symbol, windows);
    }

    private static async Task<List<Bar>> MinuteBarsAsync(HttpClient http, string cacheDir, string symbol, long start, long end, CancellationToken cancellationToken)
    {
        var path = Path.Combine(cacheDir, $"{symbol}_1m_{start}_{end}.json");
        if (File.Exists(path))
        {
            return JsonSerializer.Deserialize<List<Bar>>(await File.ReadAllTextAsync(path, cancellationToken)) ?? [];
        }

        var bars = new List<Bar>();
        var cursor = start;
        while (cursor < end)
        {
            var page = await KlinesAsync(http, symbol, "1m", cursor, end, 1500, cancellationToken);
            if (page.Count == 0)
            {
                break;
            }

            bars.AddRange(page);
            cursor = page[^1].Open + 60_000L;
            if (page.Count < 1500)
            {
                break;
            }
        }

        var closed = bars.Where(bar => bar.Open + 60_000L <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            .GroupBy(bar => bar.Open)
            .Select(group => group.First())
            .OrderBy(bar => bar.Open)
            .ToList();
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(closed), cancellationToken);
        return closed;
    }

    private static async Task<List<(long Time, decimal Rate)>> FundingAsync(HttpClient http, string cacheDir, string symbol, long start, long end, CancellationToken cancellationToken)
    {
        var path = Path.Combine(cacheDir, $"{symbol}_funding_{start}_{end}.json");
        string body;
        if (File.Exists(path))
        {
            body = await File.ReadAllTextAsync(path, cancellationToken);
        }
        else
        {
            body = await GetAsync(http, $"fapi/v1/fundingRate?symbol={symbol}&startTime={start}&endTime={end}&limit=1000", cancellationToken);
            await File.WriteAllTextAsync(path, body, cancellationToken);
        }

        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return doc.RootElement.EnumerateArray()
            .Select(item => (
                item.GetProperty("fundingTime").GetInt64(),
                decimal.Parse(item.GetProperty("fundingRate").GetString()!, CultureInfo.InvariantCulture)))
            .ToList();
    }

    private static async Task<List<Bar>> KlinesAsync(HttpClient http, string symbol, string interval, long? start, long? end, int limit, CancellationToken cancellationToken)
    {
        var url = $"fapi/v1/klines?symbol={symbol}&interval={interval}&limit={limit}"
            + (start is { } s ? $"&startTime={s}" : string.Empty)
            + (end is { } e ? $"&endTime={e}" : string.Empty);
        var body = await GetAsync(http, url, cancellationToken);
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return doc.RootElement.EnumerateArray()
            .Select(row => new Bar(
                row[0].GetInt64(),
                Dec(row[1]),
                Dec(row[2]),
                Dec(row[3]),
                Dec(row[4]),
                Dec(row[7])))
            .ToList();
    }

    private static async Task<string> GetAsync(HttpClient http, string url, CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                using var response = await http.GetAsync(url, cancellationToken);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    return body;
                }

                if (attempt >= 5 || ((int)response.StatusCode != 429 && (int)response.StatusCode != 418 && (int)response.StatusCode < 500))
                {
                    return "[]";
                }

                await Task.Delay(TimeSpan.FromSeconds(30 * (attempt + 1)), cancellationToken);
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    private static decimal Dec(JsonElement value) =>
        decimal.Parse(value.GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture);

    private static void Report(string root, List<Trade> trades, int days)
    {
        var outDir = Path.Combine(root, "artifacts", "pump-short-replay");
        var csv = new StringBuilder("coin,entered_utc,closed_utc,entry,exit,rise_pct,leverage,notional,top_up,funding,net_usdt,needs_top_up,news_catalyst,reason\n");
        foreach (var trade in trades.OrderBy(item => item.Entered))
        {
            csv.AppendLine(string.Join(',',
                trade.Coin,
                trade.Entered.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                trade.Closed.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                trade.Entry.ToString("0.########", CultureInfo.InvariantCulture),
                trade.Exit.ToString("0.########", CultureInfo.InvariantCulture),
                (trade.Rise * 100m).ToString("0", CultureInfo.InvariantCulture),
                trade.Leverage.ToString("0", CultureInfo.InvariantCulture),
                trade.Notional.ToString("0", CultureInfo.InvariantCulture),
                trade.TopUp.ToString("0.00", CultureInfo.InvariantCulture),
                trade.Funding.ToString("0.00", CultureInfo.InvariantCulture),
                trade.Net.ToString("0.00", CultureInfo.InvariantCulture),
                trade.NeedsTopUp,
                trade.NewsCatalyst,
                "\"" + trade.Reason + "\""));
        }

        File.WriteAllText(Path.Combine(outDir, "trades.csv"), csv.ToString());
        Console.WriteLine();
        Console.WriteLine($"Trades over {days} days (written to artifacts/pump-short-replay/trades.csv):");
        Summary("All trades", trades);
        Summary("Fit at 9x before (old logic traded these)", trades.Where(item => !item.NeedsTopUp).ToList());
        Summary("Needed extra margin (old logic refused these)", trades.Where(item => item.NeedsTopUp).ToList());
        Summary("Needed extra margin, live model found no catalyst", trades.Where(item => item.NeedsTopUp && !item.NewsCatalyst).ToList());
        Console.WriteLine();
        Console.WriteLine("Needed extra margin, one row per trade:");
        foreach (var trade in trades.Where(item => item.NeedsTopUp).OrderBy(item => item.Entered))
        {
            Console.WriteLine(
                $"  {trade.Coin,-16} {trade.Entered.UtcDateTime:yyyy-MM-dd HH:mm}  rise {trade.Rise * 100m,5:0}%  entry {trade.Entry,12:0.########}  exit {trade.Exit,12:0.########}  "
                + $"top-up {trade.TopUp,5:0.00}  funding {trade.Funding,6:0.00}  net {trade.Net,7:0.00}{(trade.NewsCatalyst ? "  (news catalyst)" : string.Empty)}  {trade.Reason}");
        }

        Console.WriteLine();
        Console.WriteLine("By month:");
        foreach (var month in trades.GroupBy(item => item.Entered.UtcDateTime.ToString("yyyy-MM", CultureInfo.InvariantCulture)).OrderBy(group => group.Key))
        {
            Summary("  " + month.Key, month.ToList());
        }
    }

    private static void Summary(string label, List<Trade> trades)
    {
        if (trades.Count == 0)
        {
            Console.WriteLine($"{label}: no trades.");
            return;
        }

        var wins = trades.Count(item => item.Net > 0m);
        var net = trades.Sum(item => item.Net);
        var grossWin = trades.Where(item => item.Net > 0m).Sum(item => item.Net);
        var grossLoss = -trades.Where(item => item.Net < 0m).Sum(item => item.Net);
        var factor = grossLoss > 0m ? (grossWin / grossLoss).ToString("0.00", CultureInfo.InvariantCulture) : "inf";
        Console.WriteLine(
            $"{label}: {trades.Count} trades, {wins} won ({wins * 100.0 / trades.Count:0}%), net {net:0.00} USDT, "
            + $"avg {net / trades.Count:0.00}, best {trades.Max(item => item.Net):0.00}, worst {trades.Min(item => item.Net):0.00}, profit factor {factor}, funding {trades.Sum(item => item.Funding):0.00}");
    }
}
