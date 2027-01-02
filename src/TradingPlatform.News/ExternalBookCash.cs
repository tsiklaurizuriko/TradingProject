using System.Text.Json;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.News;

namespace TradingPlatform.News;

/// <summary>
/// Closed pump shorts, news trades, and funding-take trades leave the bot ledger. The account day, month, and today
/// figures still add their realized cash on the close date.
/// </summary>
public static class ExternalBookCash
{
    public readonly record struct DatedCash(DateTimeOffset At, decimal Amount);

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Closed desk trades with a known result. The same closes <see cref="Load"/> turns into cash.</summary>
    public static IReadOnlyList<PerformanceTradeRow> DeskCloses(string root, IReadOnlyList<NewsTradeExecution> news)
    {
        var rows = new List<PerformanceTradeRow>();
        rows.AddRange(PumpCloses(root));
        rows.AddRange(FundingCloses(root));
        foreach (var trade in news)
        {
            if (trade.ClosedAtUtc is { } closed && trade.RealizedPnL is { } pnl)
            {
                var opened = trade.OrderFilledAtUtc ?? closed;
                rows.Add(DeskClose(
                    ExternalBookOverview.NewsName,
                    trade.Symbol,
                    trade.Side,
                    opened,
                    closed,
                    pnl,
                    trade.Quantity,
                    trade.EntryPrice));
            }
        }

        return rows;
    }

    public static IReadOnlyList<DatedCash> Load(string root, IReadOnlyList<NewsTradeExecution> news)
    {
        var rows = new List<DatedCash>();
        rows.AddRange(Pump(root));
        rows.AddRange(Funding(root));
        foreach (var trade in news)
        {
            if (trade.ClosedAtUtc is { } closed && trade.RealizedPnL is { } pnl)
            {
                rows.Add(new DatedCash(closed, pnl));
            }
        }

        return rows;
    }

    public static decimal Sum(IEnumerable<DatedCash> cash, DateTimeOffset fromInclusive, DateTimeOffset toExclusive) =>
        cash.Where(row => row.At >= fromInclusive && row.At < toExclusive).Sum(row => row.Amount);

    public static IReadOnlyList<PerformanceDayDto> Add(IReadOnlyList<PerformanceDayDto> days, IEnumerable<DatedCash> cash)
    {
        var amounts = days.ToDictionary(day => day.Date, day => day.PnL);
        foreach (var row in cash)
        {
            var key = row.At.UtcDateTime.ToString("yyyy-MM-dd");
            if (amounts.ContainsKey(key))
            {
                amounts[key] += row.Amount;
            }
        }

        decimal cumulative = 0m;
        return days.Select(day =>
        {
            var pnl = Round(amounts[day.Date]);
            cumulative = Round(cumulative + pnl);
            return new PerformanceDayDto(day.Date, pnl, cumulative);
        }).ToList();
    }

    public static PerformanceDto Apply(PerformanceDto performance, IReadOnlyList<DatedCash> cash, DateTimeOffset now)
    {
        if (cash.Count == 0)
        {
            return performance;
        }

        var today = UtcDate(now);
        var month = new DateTimeOffset(now.UtcDateTime.Year, now.UtcDateTime.Month, 1, 0, 0, 0, TimeSpan.Zero);
        return performance with
        {
            Days = Add(performance.Days, cash),
            TodaysPnL = Round(performance.TodaysPnL + Sum(cash, today, today.AddDays(1))),
            MonthlyPnL = Round(performance.MonthlyPnL + Sum(cash, month, month.AddMonths(1))),
            RealizedPnL = Round(performance.RealizedPnL + cash.Sum(row => row.Amount))
        };
    }

    public static PortfolioDto Apply(PortfolioDto overview, IReadOnlyList<DatedCash> cash, DateTimeOffset now)
    {
        var today = UtcDate(now);
        var extra = Sum(cash, today, today.AddDays(1));
        return extra == 0m ? overview : overview with { LiveTodaysPnL = Round(overview.LiveTodaysPnL + extra) };
    }

    private static IEnumerable<DatedCash> Pump(string root)
    {
        var path = Path.Combine(root, "artifacts", "data", "pump-shorts", "state.json");
        if (!File.Exists(path))
        {
            yield break;
        }

        PumpStateFile? book;
        try
        {
            book = JsonSerializer.Deserialize<PumpStateFile>(File.ReadAllText(path), Json);
        }
        catch (JsonException)
        {
            yield break;
        }

        foreach (var ticket in book?.Tickets ?? [])
        {
            if (ticket.Closed && ticket.ClosedAt is { } closed && ticket.RealizedPnl is { } pnl)
            {
                yield return new DatedCash(closed, pnl);
            }
        }
    }

    private static IEnumerable<DatedCash> Funding(string root)
    {
        var path = Path.Combine(root, "artifacts", "data", "funding-take", "state.json");
        if (!File.Exists(path))
        {
            yield break;
        }

        FundingStateFile? book;
        try
        {
            book = JsonSerializer.Deserialize<FundingStateFile>(File.ReadAllText(path), Json);
        }
        catch (JsonException)
        {
            yield break;
        }

        foreach (var ticket in book?.Tickets ?? [])
        {
            if (ticket.Closed && ticket.ClosedAt is { } closed && ticket.RealizedPnl is { } pnl)
            {
                yield return new DatedCash(closed, pnl);
            }
        }
    }

    private static DateTimeOffset UtcDate(DateTimeOffset now) =>
        new(now.UtcDateTime.Date, TimeSpan.Zero);

    private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private sealed class PumpStateFile
    {
        public List<PumpStateTicket> Tickets { get; set; } = [];
    }

    private static IEnumerable<PerformanceTradeRow> PumpCloses(string root)
    {
        var path = Path.Combine(root, "artifacts", "data", "pump-shorts", "state.json");
        if (!File.Exists(path))
        {
            yield break;
        }

        PumpStateFile? book;
        try
        {
            book = JsonSerializer.Deserialize<PumpStateFile>(File.ReadAllText(path), Json);
        }
        catch (JsonException)
        {
            yield break;
        }

        foreach (var ticket in book?.Tickets ?? [])
        {
            if (ticket.Closed && ticket.ClosedAt is { } closed && ticket.RealizedPnl is { } pnl)
            {
                yield return DeskClose(
                    ExternalBookOverview.PumpName,
                    ticket.Symbol,
                    "Short",
                    ticket.EnteredAt ?? closed,
                    closed,
                    pnl,
                    ticket.Quantity,
                    ticket.AverageEntry > 0m ? ticket.AverageEntry : ticket.Entry);
            }
        }
    }

    private static IEnumerable<PerformanceTradeRow> FundingCloses(string root)
    {
        var path = Path.Combine(root, "artifacts", "data", "funding-take", "state.json");
        if (!File.Exists(path))
        {
            yield break;
        }

        FundingStateFile? book;
        try
        {
            book = JsonSerializer.Deserialize<FundingStateFile>(File.ReadAllText(path), Json);
        }
        catch (JsonException)
        {
            yield break;
        }

        foreach (var ticket in book?.Tickets ?? [])
        {
            if (ticket.Closed && ticket.ClosedAt is { } closed && ticket.RealizedPnl is { } pnl)
            {
                var opened = ticket.EnteredAt ?? ticket.OppositeOpenedAt ?? ticket.FundingAt ?? closed;
                yield return DeskClose(
                    ExternalBookOverview.FundingName,
                    ticket.Symbol,
                    ticket.Side,
                    opened,
                    closed,
                    pnl,
                    ticket.Quantity,
                    ticket.Entry);
            }
        }
    }

    private static PerformanceTradeRow DeskClose(
        string book,
        string symbol,
        string side,
        DateTimeOffset opened,
        DateTimeOffset closed,
        decimal pnl,
        decimal quantity,
        decimal entry) =>
        new(
            Guid.NewGuid(),
            Guid.Empty,
            symbol,
            quantity,
            entry,
            null,
            pnl,
            0m,
            0m,
            opened,
            closed,
            book,
            "Live",
            string.IsNullOrWhiteSpace(side) ? "Long" : side);

    private sealed class PumpStateTicket
    {
        public string Symbol { get; set; } = string.Empty;
        public decimal Entry { get; set; }

        /// <summary>Entry of the whole short after an add. Zero when there was none.</summary>
        public decimal AverageEntry { get; set; }
        public decimal Quantity { get; set; }
        public DateTimeOffset? EnteredAt { get; set; }
        public bool Closed { get; set; }
        public DateTimeOffset? ClosedAt { get; set; }
        public decimal? RealizedPnl { get; set; }
    }

    private sealed class FundingStateFile
    {
        public List<FundingStateTicket> Tickets { get; set; } = [];
    }

    private sealed class FundingStateTicket
    {
        public string Symbol { get; set; } = string.Empty;
        public string Side { get; set; } = "Long";
        public decimal Entry { get; set; }
        public decimal Quantity { get; set; }
        public DateTimeOffset? FundingAt { get; set; }
        public DateTimeOffset? EnteredAt { get; set; }
        public DateTimeOffset? OppositeOpenedAt { get; set; }
        public bool Closed { get; set; }
        public DateTimeOffset? ClosedAt { get; set; }
        public decimal? RealizedPnl { get; set; }
    }
}
