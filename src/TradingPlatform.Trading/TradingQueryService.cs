using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingPlatform.Application.Abstractions;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Abstractions.MarketData;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Bots;
using TradingPlatform.Domain.Errors;
using TradingPlatform.Domain.Orders;
using TradingPlatform.Domain.Positions;
using TradingPlatform.Domain.Risk;
using TradingPlatform.Domain.Strategies;
using TradingPlatform.Domain.Trades;
using TradingPlatform.Domain.Trading;
using TradingPlatform.Risk;
using TradingPlatform.Strategies.Engine;

namespace TradingPlatform.Trading;

public sealed class TradingQueryService : ITradingQueryService
{
    private const int OverviewLedgerLimit = 120;

    private readonly ITradingStore _store;
    private readonly IMarketDataCache _cache;
    private readonly IPublicMarketDataClient _market;
    private readonly ILiveAccountCache _live;
    private readonly IExchangeAccountService _accounts;
    private readonly IStrategyEngine _strategy;
    private readonly StrategyDefinitionValidator _validator;
    private readonly LiveIsolatedReconciler _reconcile;
    private readonly TradingOptions _options;

    public TradingQueryService(
        ITradingStore store,
        IMarketDataCache cache,
        IPublicMarketDataClient market,
        ILiveAccountCache live,
        IExchangeAccountService accounts,
        IStrategyEngine strategy,
        StrategyDefinitionValidator validator,
        LiveIsolatedReconciler reconcile,
        IOptions<TradingOptions> options)
    {
        _store = store;
        _cache = cache;
        _market = market;
        _live = live;
        _accounts = accounts;
        _strategy = strategy;
        _validator = validator;
        _reconcile = reconcile;
        _options = options.Value;
    }

    public async Task<PortfolioDto> GetOverviewAsync(CancellationToken cancellationToken = default)
    {
        var bots = (await GetBotsAsync(cancellationToken)).ToList();
        var tradeRows = IsolatedOccupancy.UniqueClosedTrips(
            await _store.GetRecentTradesAsync(OverviewLedgerLimit, cancellationToken),
            t => t.Symbol,
            t => t.Quantity,
            t => t.OpenedAt,
            t => t.ClosedAt,
            t => t.CorrelationId,
            t => FeeBook.FromStored(t.FeeStatus, t.Fees, t.FeeAsset).DisplayAmount ?? 0m);
        var trades = tradeRows.Select(MapTrade).ToList();
        var signals = (await _store.GetRecentSignalsAsync(200, cancellationToken))
            .Select(s => new SignalDto(s.Id, s.BotId, s.Symbol, s.SignalType.ToString(), s.Price, s.Reason, s.Timestamp))
            .ToList();

        IReadOnlyList<RankedUsdtSpotSymbol> universe;
        try
        {
            universe = await _market.GetUsdtUniverseAsync(cancellationToken);
        }
        catch
        {
            universe = [];
        }

        foreach (var row in universe)
        {
            _cache.SetTicker(row.Symbol, row.LastPrice, DateTimeOffset.UtcNow);
        }

        var tickers = (universe.Count > 0
                ? universe.Take(40).Select((s, i) => new TickerDto(
                    s.Symbol,
                    UsdtSpotUniverse.DisplayNameOf(s.Symbol),
                    i + 1,
                    s.LastPrice,
                    DateTimeOffset.UtcNow))
                : _cache.GetTickers().Select(t => new TickerDto(
                    t.Symbol,
                    UsdtSpotUniverse.DisplayNameOf(t.Symbol),
                    0,
                    t.Price,
                    t.Timestamp)))
            .ToList();

        await RefreshLiveCacheIfStaleAsync(cancellationToken);
        await _reconcile.ReconcileAsync(cancellationToken);
        var live = _live.Current;
        var books = await GetPositionsAsync(cancellationToken);
        var         positions = IsolatedOccupancy.MergeBotAndExchange(
            books,
            live.OpenPositions,
            MapExchangePosition,
            IsolatedOccupancy.HasFreshFuturesBook(live),
            DateTimeOffset.UtcNow);
        positions = await MarkExternalPositionsAsync(positions, live, cancellationToken);
        positions = await StampMissingIsolatedProtectionAsync(positions, bots, cancellationToken);
        var orders = MapOrders(
            await _store.GetRecentOrdersAsync(OverviewLedgerLimit, cancellationToken),
            tradeRows).ToList();
        foreach (var liveOrder in live.OpenOrders)
        {
            if (orders.Any(existing => OrderLedger.Same(
                    existing.ClientOrderId,
                    existing.ExchangeOrderId,
                    liveOrder.ClientOrderId,
                    liveOrder.ExchangeOrderId)))
            {
                continue;
            }

            orders.Add(MapExchangeOrder(liveOrder));
        }

        // The whole account: bots, News, Pump Shorts, Funding Take, and positions opened by hand.
        var liveUnrealized = positions.Sum(p => p.UnrealizedPnL);
        var todayStart = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
        var liveRealized = await _store.SumClosedPnLSinceForModeAsync(TradingMode.Live, DateTimeOffset.UnixEpoch, cancellationToken);
        var liveTodays = await _store.SumClosedPnLSinceForModeAsync(TradingMode.Live, todayStart, cancellationToken) + liveUnrealized;

        var liveAvailable = live.UsdtFree ?? live.FuturesUsdt;
        var liveEquity = live.HasKeys
            ? live.SpotUsdt + live.FundingUsdt + (live.FuturesEquity > 0m ? live.FuturesEquity : live.FuturesUsdt)
            : 0m;

        TickerDto? ticker = tickers.FirstOrDefault(t => t.Symbol == "BTCUSDT") ?? tickers.FirstOrDefault();

        return new PortfolioDto(
            liveEquity,
            liveAvailable,
            liveUnrealized,
            liveRealized,
            liveTodays,
            live.HasKeys && live.CanTrade,
            ticker is null ? "Waiting for Binance public ticker" : "Healthy",
            ticker,
            tickers,
            bots,
            positions,
            orders,
            trades,
            signals,
            live.HasKeys,
            live.CanTrade,
            liveEquity,
            liveAvailable,
            liveUnrealized,
            liveTodays,
            live.SpotUsdt,
            live.FundingUsdt,
            live.FuturesUsdt,
            live.Message,
            books);
    }

    private async Task RefreshLiveCacheIfStaleAsync(CancellationToken cancellationToken)
    {
        var current = _live.Current;
        if (current.UpdatedAt is { } at && DateTimeOffset.UtcNow - at < TimeSpan.FromSeconds(20))
        {
            return;
        }

        try
        {
            await _accounts.GetStatusAsync(Guid.Empty, cancellationToken);
        }
        catch
        {
            /* keep last snapshot; paper numbers stay paper */
        }
    }

    private decimal MarkToMarket(IEnumerable<(string Asset, decimal Quantity)> holdings)
    {
        decimal value = 0m;
        foreach (var (asset, quantity) in holdings)
        {
            if (quantity <= 0m)
            {
                continue;
            }

            if (string.Equals(asset, "USDT", StringComparison.OrdinalIgnoreCase))
            {
                value += quantity;
                continue;
            }

            if (_cache.TryGetTicker($"{asset}USDT", out var px))
            {
                value += quantity * px;
            }
        }

        return value;
    }

    private async Task<List<PositionDto>> StampMissingIsolatedProtectionAsync(
        List<PositionDto> positions,
        IReadOnlyList<BotDto> bots,
        CancellationToken cancellationToken)
    {
        if (positions.TrueForAll(row => row.StopLossPrice > 0m && row.MarginUsdt > 0m))
        {
            return positions;
        }

        var books = (await _store.ListRiskProfilesAsync(cancellationToken))
            .ToDictionary(row => row.Id);
        var active = books.Values.FirstOrDefault(row => row.IsActive)
            ?? await _store.GetConservativeRiskAsync(cancellationToken);
        var liveBots = bots
            .Where(bot => string.Equals(bot.Mode, "Live", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var stamped = new List<PositionDto>(positions.Count);
        foreach (var row in positions)
        {
            if (row.BotId == Guid.Empty || ExternalBook.IsExternalSource(row.Source) || (row.StopLossPrice > 0m && row.MarginUsdt > 0m))
            {
                stamped.Add(row);
                continue;
            }

            var owned = row.BotId != Guid.Empty
                ? liveBots.FirstOrDefault(item => item.Id == row.BotId)
                : null;
            var bot = owned ?? UniqueRunningBot(liveBots, row.Symbol);
            var book = bot is not null && books.TryGetValue(bot.RiskProfileId, out var matched)
                ? matched
                : active;
            var market = await _store.GetSymbolAsync(row.Symbol, cancellationToken);
            try
            {
                stamped.Add(IsolatedOccupancy.StampProtection(
                    row,
                    book.StopLossPercent,
                    book.TakeProfitPercent,
                    book.RiskPerTradePercent,
                    book.MaxLeverage,
                    market?.TickSize ?? 0m,
                    owned?.Id));
            }
            catch (Exception)
            {
                stamped.Add(row);
            }
        }

        return stamped;
    }

    private static BotDto? UniqueRunningBot(IReadOnlyList<BotDto> bots, string symbol)
    {
        var running = bots
            .Where(bot =>
                bot.Status == "Running"
                && string.Equals(bot.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (running.Count == 0)
        {
            return null;
        }

        var strategies = running.Select(bot => bot.StrategyId).Distinct().ToList();
        return strategies.Count == 1 ? running[0] : null;
    }

    private async Task<List<PositionDto>> MarkExternalPositionsAsync(
        List<PositionDto> positions,
        LiveAccountSnapshot live,
        CancellationToken cancellationToken)
    {
        var open = positions.Where(row => row.Quantity > 0m).Select(row => row.Symbol).ToArray();
        if (open.Length == 0)
        {
            return positions;
        }

        var marks = new List<ExternalBook.OutsideMark>();
        foreach (var order in live.OpenOrders)
        {
            ExternalBook.Note(marks, order.Symbol, order.ClientOrderId, order.Type, order.Status, order.CreatedAt, order.Side);
        }

        marks.AddRange(await _store.GetOutsideBookMarksAsync(open, DateTimeOffset.UtcNow - ExternalBook.OpenMarkLookback, cancellationToken));
        var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var claims = await _store.GetStrategyEntryClaimsAsync(open, cancellationToken);
        foreach (var row in positions.Where(row => row.Quantity > 0m))
        {
            var key = row.Symbol.Trim().ToUpperInvariant();
            var botEntryAt = OpenEntryProof.ClaimedAt(claims, key)
                ?? await OpenEntryProof.TradeOpenedAtAsync(_store, row.BotId, key, row.OpenedAt, row.Side, cancellationToken);
            if (!ExternalBook.BotKeepsOpen(botEntryAt, key, row.Side, marks))
            {
                held.Add(key);
            }
        }

        if (held.Count == 0)
        {
            return positions;
        }

        return positions
            .Select(row =>
            {
                var key = row.Symbol.Trim().ToUpperInvariant();
                if (!held.Contains(key))
                {
                    return row;
                }

                var exchange = live.OpenPositions.FirstOrDefault(item =>
                    item.Quantity > 0m && string.Equals(item.Symbol, row.Symbol, StringComparison.OrdinalIgnoreCase));
                return row with
                {
                    BotId = Guid.Empty,
                    Source = ExternalBook.BookLabel(key, marks),
                    Leverage = exchange?.Leverage > 0m ? exchange.Leverage : row.Leverage,
                    MarginUsdt = exchange?.IsolatedMargin > 0m ? exchange.IsolatedMargin : row.MarginUsdt
                };
            })
            .ToList();
    }

    private static PositionDto MapExchangePosition(LiveOpenPosition position) =>
        new(
            StableGuid($"pos:{position.Venue}:{position.Symbol}:{position.Side}"),
            Guid.Empty,
            position.Symbol,
            position.Side,
            position.Quantity,
            position.EntryPrice,
            position.MarkPrice,
            position.UnrealizedPnL,
            0m,
            0m,
            DateTimeOffset.UtcNow,
            "Binance",
            0m,
            position.IsolatedMargin,
            0m,
            position.Leverage);

    private static OrderDto MapExchangeOrder(LiveOpenOrder order) =>
        new(
            StableGuid($"ord:{order.Venue}:{order.ExchangeOrderId}:{order.ClientOrderId}"),
            order.ClientOrderId ?? order.ExchangeOrderId ?? "binance",
            order.ExchangeOrderId,
            Guid.Empty,
            order.Symbol,
            order.Side,
            order.Type,
            order.Price is 0m ? null : order.Price,
            order.Quantity,
            order.FilledQuantity,
            order.Status,
            order.CreatedAt,
            "Binance",
            null,
            null,
            "Live",
            OrderLedger.Kind(order.Type));

    private static Guid StableGuid(string seed)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        return new Guid(hash.AsSpan(0, 16));
    }

    public async Task<IReadOnlyList<BotDto>> GetBotsAsync(CancellationToken cancellationToken = default) =>
        UsdtSpotUniverse.OrderBySymbol(
            (await _store.ListBotsAsync(cancellationToken)).Select(BotLifecycleService.Map),
            b => b.Symbol);

    public async Task<IReadOnlyList<OrderDto>> GetOrdersAsync(CancellationToken cancellationToken = default)
    {
        var orders = await _store.GetRecentOrdersAsync(2000, cancellationToken);
        var trades = await _store.GetRecentTradesAsync(2000, cancellationToken);
        return MapOrders(orders, trades);
    }

    private static List<OrderDto> MapOrders(IReadOnlyList<Order> orders, IReadOnlyList<Trade> trades)
    {
        var pnlByExit = trades
            .Where(t => t.ExitOrderId is not null && t.ClosedAt is not null)
            .GroupBy(t => t.ExitOrderId!.Value)
            .ToDictionary(g => g.Key, g => g.First().PnL);

        return orders
            .Select(o =>
            {
                var fill = FillLedger(o);
                var fee = OrderFee(o, fill.Fee);
                return new OrderDto(
                    o.Id,
                    o.ClientOrderId,
                    o.ExchangeOrderId,
                    o.BotId,
                    o.Symbol,
                    o.Side.ToString(),
                    o.Type.ToString(),
                    o.AverageFillPrice is > 0m ? o.AverageFillPrice : o.Price > 0m ? o.Price : null,
                    o.Quantity,
                    o.FilledQuantity,
                    o.Status.ToString(),
                    o.ExchangeTimestamp ?? o.CreatedAt,
                    "Bot",
                    fill.PnL ?? (pnlByExit.TryGetValue(o.Id, out var pnl) ? pnl : null),
                    fee.DisplayAmount,
                    o.Mode.ToString(),
                    OrderLedger.Kind(o.Type.ToString()),
                    fee.Status.ToString(),
                    fee.Status == FeeKnowledge.Known ? fee.Asset : null);
            })
            .ToList();
    }

    private static FeeBook OrderFee(Order order, FeeBook ledger)
    {
        if (order.Executions is not { Count: > 0 })
        {
            return ledger;
        }

        return FeeBook.Combine(order.Executions.Select(item =>
            FeeBook.FromStored(item.FeeStatus, item.Fee, string.IsNullOrWhiteSpace(item.FeeAsset) ? null : item.FeeAsset)));
    }

    public async Task<IReadOnlyList<PositionDto>> GetPositionsAsync(CancellationToken cancellationToken = default) =>
        (await _store.GetOpenPositionsAsync(cancellationToken))
        .Select(p => new PositionDto(
            p.Id,
            p.BotId,
            p.Symbol,
            p.Side.ToString(),
            p.Quantity,
            p.AverageEntryPrice,
            p.CurrentPrice,
            p.UnrealizedPnL,
            p.RealizedPnL,
            p.Fees,
            p.OpenedAt,
            "Bot",
            p.InitialRiskUsdt,
            p.MarginUsdt,
            p.NotionalUsdt > 0m ? p.NotionalUsdt : p.Quantity * p.AverageEntryPrice,
            p.Leverage,
            p.StopLossPercent,
            p.TakeProfitPercent,
            p.StopLossPrice,
            p.TakeProfitPrice,
            p.LiquidationPrice,
            p.RiskPerTradePercent))
        .ToList();

    public async Task<IReadOnlyList<TradeDto>> GetTradesAsync(CancellationToken cancellationToken = default) =>
        IsolatedOccupancy.UniqueClosedTrips(
            await _store.GetRecentTradesAsync(2000, cancellationToken),
            t => t.Symbol,
            t => t.Quantity,
            t => t.OpenedAt,
            t => t.ClosedAt,
            t => t.CorrelationId,
            t => FeeBook.FromStored(t.FeeStatus, t.Fees, t.FeeAsset).DisplayAmount ?? 0m)
        .Select(MapTrade)
        .ToList();

    public async Task<PerformanceDto> GetPerformanceAsync(
        string mode,
        CancellationToken cancellationToken = default,
        IReadOnlyList<PerformanceTradeRow>? deskCloses = null)
    {
        if (!string.Equals(mode, "Live", StringComparison.OrdinalIgnoreCase))
        {
            throw new DomainException(ErrorCodes.ValidationFailed, $"Trading mode '{mode}' is not supported. Only Live is accepted.");
        }

        var tradingMode = TradingMode.Live;
        var modeLabel = "Live";
        var rawTrades = await _store.GetPerformanceTradesAsync(tradingMode, cancellationToken);
        var unique = IsolatedOccupancy.UniqueClosedTrips(
            rawTrades,
            t => t.Symbol,
            t => t.Quantity,
            t => t.OpenedAt,
            t => t.ClosedAt,
            t => t.CorrelationId,
            t => FeeBook.FromStored(t.FeeStatus, t.Fees, t.FeeAsset).DisplayAmount ?? 0m);
        var rows = unique.Select(t => t with { PnL = t.NetPnL ?? t.PnL }).ToList();
        var bots = (await GetBotsAsync(cancellationToken))
            .Where(b => string.Equals(b.Mode, modeLabel, StringComparison.OrdinalIgnoreCase))
            .ToList();

        await RefreshLiveCacheIfStaleAsync(cancellationToken);
        await _reconcile.ReconcileAsync(cancellationToken);
        var live = _live.Current;
        var positions = (await _store.GetOpenPositionsForModeAsync(tradingMode, cancellationToken)).ToList();
        var liveAuth = tradingMode == TradingMode.Live && IsolatedOccupancy.HasFreshFuturesBook(live);
        var botUnrealized = positions.Sum(p => p.UnrealizedPnL);
        var unrealized = tradingMode == TradingMode.Live
            ? IsolatedOccupancy.UniqueUnrealized(positions, live.OpenPositions, liveAuth)
            : botUnrealized;
        var openPositions = tradingMode == TradingMode.Live
            ? IsolatedOccupancy.UniqueCoins(positions, live.OpenPositions, liveAuth)
            : positions.Count;

        // Desk closes belong in the result, the coin list, and the day chart. They are not chart-strategy trades.
        var strategyResults = BuildStrategyResults(rows, positions, bots);
        if (deskCloses is { Count: > 0 })
        {
            rows = rows.Concat(deskCloses).ToList();
        }

        rows = rows
            .OrderByDescending(trade => trade.ClosedAt ?? trade.OpenedAt)
            .ToList();

        // Bot gross stays the stored price PnL. Desk results are Binance realized PnL, and their fees are not certified.
        var totals = TradePnl.Totals(
            unique
                .Where(t => t.ClosedAt is not null)
                .Select(t => (t.PnL, t.NetPnL, t.FundingPnL))
                .Concat((deskCloses ?? [])
                    .Where(t => t.ClosedAt is not null)
                    .Select(t => (t.PnL, t.NetPnL, t.FundingPnL))));

        return BuildPerformance(
            modeLabel,
            rows,
            bots,
            unrealized,
            openPositions,
            0m,
            strategyResults) with
        {
            GrossPnL = RoundPerf(totals.Gross),
            NetPnL = totals.Net is { } net ? RoundPerf(net) : null,
            KnownNetPnL = RoundPerf(totals.KnownNet),
            PendingNetTrades = totals.Pending,
            FundingPnL = RoundPerf(totals.Funding),
            FundingMissingTrades = totals.FundingMissing
        };
    }

    private static (decimal? PnL, FeeBook Fee) FillLedger(Order order)
    {
        const string prefix = "binance-fill:";
        var value = order.CorrelationId;
        if (string.IsNullOrWhiteSpace(value) || !value.StartsWith(prefix, StringComparison.Ordinal))
        {
            return (null, FeeBook.Unknown());
        }

        var parts = value[prefix.Length..].Split(':');
        decimal? pnl = decimal.TryParse(parts[0], CultureInfo.InvariantCulture, out var parsedPnL) ? parsedPnL : null;
        if (parts.Length < 3 || !decimal.TryParse(parts[1], CultureInfo.InvariantCulture, out var parsedFee))
        {
            return (pnl, FeeBook.Unknown());
        }

        return (pnl, FeeBook.FromReport(parsedFee, parts[2]));
    }

    private static TradeDto MapTrade(Trade t)
    {
        var fee = FeeBook.FromStored(t.FeeStatus, t.Fees, t.FeeAsset);
        return new(
            t.Id,
            t.BotId,
            t.Symbol,
            t.Quantity,
            t.EntryPrice,
            t.ExitPrice,
            t.PnL,
            t.PnLPercent,
            fee.DisplayAmount,
            t.OpenedAt,
            t.ClosedAt,
            t.Bot?.Mode.ToString() ?? "Live",
            t.Side == OrderSide.Sell ? "Short" : "Long",
            fee.Status.ToString(),
            fee.Status == FeeKnowledge.Known ? fee.Asset : null,
            t.ClosedAt is null ? null : t.NetPnL,
            t.FundingPnL,
            t.ClosedAt is null || t.NetPnL is not null ? null : TradePnl.PendingReason(fee),
            t.Strategy?.Name ?? "");
    }

    private static TradeDto MapTrade(PerformanceTradeRow t)
    {
        var fee = FeeBook.FromStored(t.FeeStatus, t.Fees, t.FeeAsset);
        return new(
            t.Id,
            t.BotId,
            t.Symbol,
            t.Quantity,
            t.EntryPrice,
            t.ExitPrice,
            t.PnL,
            t.PnLPercent,
            fee.DisplayAmount,
            t.OpenedAt,
            t.ClosedAt,
            t.Mode,
            string.IsNullOrWhiteSpace(t.Side) ? "Long" : t.Side,
            fee.Status.ToString(),
            fee.Status == FeeKnowledge.Known ? fee.Asset : null,
            t.ClosedAt is null ? null : t.NetPnL,
            t.FundingPnL,
            t.ClosedAt is null || t.NetPnL is not null ? null : TradePnl.PendingReason(fee),
            t.StrategyName ?? "");
    }

    private static List<StrategyResultDto> BuildStrategyResults(
        IReadOnlyList<PerformanceTradeRow> uniqueTrips,
        IReadOnlyList<Position> positions,
        IReadOnlyList<BotDto> bots)
    {
        var nameByBot = bots.ToDictionary(
            bot => bot.Id,
            bot => string.IsNullOrWhiteSpace(bot.StrategyName) ? "Strategy" : bot.StrategyName);
        var map = new Dictionary<string, (int Entries, int Wins, int Losses, int Open, decimal Realized, decimal Unrealized)>(StringComparer.OrdinalIgnoreCase);

        (int Entries, int Wins, int Losses, int Open, decimal Realized, decimal Unrealized) Slot(string name)
        {
            if (!map.TryGetValue(name, out var slot))
            {
                slot = (0, 0, 0, 0, 0m, 0m);
            }

            return slot;
        }

        foreach (var trip in uniqueTrips)
        {
            var name = string.IsNullOrWhiteSpace(trip.StrategyName) ? "Strategy" : trip.StrategyName;
            var slot = Slot(name);
            slot.Entries++;
            if (trip.ClosedAt is null)
            {
                slot.Open++;
            }
            else if (trip.PnL > 0m)
            {
                slot.Wins++;
                slot.Realized += trip.PnL;
            }
            else if (trip.PnL < 0m)
            {
                slot.Losses++;
                slot.Realized += trip.PnL;
            }
            else
            {
                slot.Realized += trip.PnL;
            }

            map[name] = slot;
        }

        var openByCoin = positions
            .Where(position => position.Quantity > 0m)
            .GroupBy(position => IsolatedOccupancy.CoinKey(position.Symbol))
            .Select(group => group
                .OrderBy(position => nameByBot.ContainsKey(position.BotId) && bots.Any(bot => bot.Id == position.BotId && bot.Status == "Running") ? 0 : 1)
                .ThenBy(position => position.OpenedAt)
                .First());
        foreach (var position in openByCoin)
        {
            if (!nameByBot.TryGetValue(position.BotId, out var name))
            {
                continue;
            }

            var slot = Slot(name);
            slot.Unrealized += position.UnrealizedPnL;
            map[name] = slot;
        }

        return map
            .Select(pair => new StrategyResultDto(
                pair.Key,
                pair.Value.Entries,
                pair.Value.Wins,
                pair.Value.Losses,
                pair.Value.Open,
                RoundPerf(pair.Value.Realized),
                RoundPerf(pair.Value.Unrealized)))
            .OrderByDescending(row => row.Entries)
            .ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static PerformanceDto BuildPerformance(
        string mode,
        IReadOnlyList<PerformanceTradeRow> rows,
        IReadOnlyList<BotDto> bots,
        decimal unrealized,
        int openPositions,
        decimal startingEquity,
        IReadOnlyList<StrategyResultDto> strategyResults)
    {
        var closed = rows.Where(t => t.ClosedAt is not null).OrderBy(t => t.ClosedAt).ToList();
        var openTrades = rows.Count(t => t.ClosedAt is null);
        var wins = closed.Where(t => t.PnL > 0m).ToList();
        var losses = closed.Where(t => t.PnL < 0m).ToList();
        var realized = closed.Sum(t => t.PnL);
        var feeTotal = FeeBook.Combine(rows.Select(t => FeeBook.FromStored(t.FeeStatus, t.Fees, t.FeeAsset)));
        var fees = feeTotal.Status == FeeKnowledge.Known ? feeTotal.Amount ?? 0m : 0m;
        var grossWins = wins.Sum(t => t.PnL);
        var grossLoss = Math.Abs(losses.Sum(t => t.PnL));
        var weekStart = DateTimeOffset.UtcNow.AddDays(-7);
        var todayKey = DateTime.UtcNow.ToString("yyyy-MM-dd");
        var weekClosed = closed.Count(t => t.ClosedAt >= weekStart);
        var todayClosed = closed.Where(t => t.ClosedAt is { } at && at.UtcDateTime.Date == DateTime.UtcNow.Date).Sum(t => t.PnL);
        var winRate = closed.Count == 0 ? 0m : RoundPerf((decimal)wins.Count / closed.Count * 100m);
        var expectancy = closed.Count == 0 ? 0m : RoundPerf(realized / closed.Count);
        var profitFactor = grossLoss == 0m ? (grossWins > 0m ? 999m : 0m) : RoundPerf(grossWins / grossLoss);
        var avgWin = wins.Count == 0 ? 0m : RoundPerf(grossWins / wins.Count);
        var avgLoss = losses.Count == 0 ? 0m : RoundPerf(losses.Sum(t => t.PnL) / losses.Count);
        var best = closed.Count == 0 ? 0m : RoundPerf(closed.Max(t => t.PnL));
        var worst = closed.Count == 0 ? 0m : RoundPerf(closed.Min(t => t.PnL));
        var holds = closed
            .Where(t => t.ClosedAt is { } closedAt && closedAt > t.OpenedAt)
            .Select(t => (t.ClosedAt!.Value - t.OpenedAt).TotalHours)
            .ToList();
        double? avgHold = holds.Count == 0 ? null : Math.Round(holds.Average(), 2);
        var (winStreak, lossStreak) = Streaks(closed);
        var days = PerformanceDays(closed, unrealized, todayKey);
        var net = realized + unrealized;
        var ret = startingEquity > 0m ? RoundPerf(net / startingEquity * 100m) : 0m;
        var monthStart = new DateTimeOffset(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var monthClosed = closed.Where(t => t.ClosedAt >= monthStart).Sum(t => t.PnL);
        var botCounts = bots
            .GroupBy(b => string.IsNullOrWhiteSpace(b.StrategyName) ? "Strategy" : b.StrategyName)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        return new PerformanceDto(
            mode,
            closed.Count,
            openTrades,
            openPositions,
            wins.Count,
            losses.Count,
            weekClosed,
            RoundPerf(realized),
            RoundPerf(unrealized),
            RoundPerf(todayClosed + unrealized),
            RoundPerf(fees),
            winRate,
            expectancy,
            profitFactor,
            avgWin,
            avgLoss,
            best,
            worst,
            MaxDrawdown(closed),
            ret,
            avgHold,
            winStreak,
            lossStreak,
            days,
            Slices(closed, t => string.IsNullOrWhiteSpace(t.StrategyName) ? "Strategy" : t.StrategyName, botCounts),
            Slices(closed, t => t.Symbol, null),
            rows.Take(40).Select(MapTrade).ToList(),
            RoundPerf(monthClosed + unrealized),
            strategyResults,
            feeTotal.Status.ToString(),
            feeTotal.Status == FeeKnowledge.Known ? feeTotal.Asset : null);
    }

    private static IReadOnlyList<PerformanceDayDto> PerformanceDays(
        IReadOnlyList<PerformanceTradeRow> closed,
        decimal unrealized,
        string todayKey)
    {
        var start = DateTime.UtcNow.Date.AddDays(-6);
        var buckets = Enumerable.Range(0, 7)
            .Select(i => start.AddDays(i).ToString("yyyy-MM-dd"))
            .ToDictionary(k => k, _ => 0m);
        foreach (var trade in closed)
        {
            var key = trade.ClosedAt!.Value.UtcDateTime.Date.ToString("yyyy-MM-dd");
            if (buckets.ContainsKey(key))
            {
                buckets[key] += trade.PnL;
            }
        }

        if (buckets.ContainsKey(todayKey))
        {
            buckets[todayKey] += unrealized;
        }

        decimal cumulative = 0m;
        return buckets.Select(pair =>
        {
            cumulative += pair.Value;
            return new PerformanceDayDto(pair.Key, RoundPerf(pair.Value), RoundPerf(cumulative));
        }).ToList();
    }

    private static IReadOnlyList<PerformanceSliceDto> Slices(
        IReadOnlyList<PerformanceTradeRow> closed,
        Func<PerformanceTradeRow, string> key,
        IReadOnlyDictionary<string, int>? bots)
    {
        var groups = closed
            .GroupBy(key)
            .Select(g =>
            {
                var realized = g.Sum(t => t.PnL);
                var wins = g.Count(t => t.PnL > 0m);
                var n = g.Count();
                return new PerformanceSliceDto(
                    g.Key,
                    n,
                    wins,
                    RoundPerf(realized),
                    n == 0 ? 0m : RoundPerf((decimal)wins / n * 100m),
                    n == 0 ? 0m : RoundPerf(realized / n),
                    bots is not null && bots.TryGetValue(g.Key, out var count) ? count : 0);
            })
            .OrderByDescending(s => Math.Abs(s.Realized))
            .ThenByDescending(s => s.Closed)
            .ToList();

        if (bots is null || groups.Count > 0)
        {
            return groups;
        }

        return bots
            .OrderByDescending(pair => pair.Value)
            .Select(pair => new PerformanceSliceDto(pair.Key, 0, 0, 0m, 0m, 0m, pair.Value))
            .ToList();
    }

    private static (int WinStreak, int LossStreak) Streaks(IReadOnlyList<PerformanceTradeRow> closedNewestLast)
    {
        var newestFirst = closedNewestLast.AsEnumerable().Reverse();
        var win = 0;
        var loss = 0;
        foreach (var trade in newestFirst)
        {
            if (trade.PnL > 0m)
            {
                if (loss > 0)
                {
                    break;
                }

                win++;
            }
            else if (trade.PnL < 0m)
            {
                if (win > 0)
                {
                    break;
                }

                loss++;
            }
            else
            {
                break;
            }
        }

        return (win, loss);
    }

    private static decimal MaxDrawdown(IReadOnlyList<PerformanceTradeRow> closedOldestFirst)
    {
        decimal equity = 0m;
        decimal peak = 0m;
        decimal maxDd = 0m;
        foreach (var trade in closedOldestFirst)
        {
            equity += trade.PnL;
            if (equity > peak)
            {
                peak = equity;
            }

            var dd = peak - equity;
            if (dd > maxDd)
            {
                maxDd = dd;
            }
        }

        return RoundPerf(maxDd);
    }

    private static decimal RoundPerf(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    public async Task<RiskProfileDto> GetRiskProfileAsync(string? mode = null, CancellationToken cancellationToken = default)
    {
        _ = mode;
        return MapRisk(await _store.GetConservativeRiskAsync(cancellationToken));
    }

    public async Task<IReadOnlyList<StrategyDto>> GetStrategiesAsync(string? mode = null, CancellationToken cancellationToken = default)
    {
        _ = mode;
        return (await _store.ListStrategiesAsync(cancellationToken))
            .Select(row => MapStrategy(row, _options))
            .ToList();
    }

    public async Task<StrategyPreviewDto> PreviewStrategyAsync(
        Guid strategyId,
        string? symbol,
        int? limit,
        CancellationToken cancellationToken = default)
    {
        var strategy = await _store.GetStrategyAsync(strategyId, cancellationToken)
            ?? throw new DomainException(ErrorCodes.StrategyInvalid, "Strategy was not found.");
        var latest = strategy.Versions.OrderByDescending(v => v.VersionNumber).FirstOrDefault()
            ?? throw new DomainException(ErrorCodes.StrategyInvalid, "Strategy has no version to preview.");
        var definition = _validator.Parse(latest.DefinitionJson);
        var coin = (symbol ?? string.Empty).Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(coin))
        {
            coin = strategy.AppliesToAllSymbols
                ? "BTCUSDT"
                : SymbolScope.Parse(strategy.AllowedSymbolsCsv).FirstOrDefault() ?? "BTCUSDT";
        }

        var wanted = limit ?? 80;
        if (string.Equals(strategy.TemplateKey, StrategyTemplateKeys.TsMomentum285, StringComparison.OrdinalIgnoreCase)
            || string.Equals(strategy.TemplateKey, StrategyTemplateKeys.BtcDailyMax10, StringComparison.OrdinalIgnoreCase))
        {
            wanted = Math.Max(wanted, 500);
        }

        var bars = Math.Clamp(wanted, 20, 1500);
        var candles = await _market.GetClosedKlinesAsync(coin, latest.Timeframe, bars, cancellationToken);
        var series = new List<StrategyPreviewBarDto>();
        var open = false;
        var side = PositionSide.Long;
        var lastSignal = SignalType.NoAction;
        var lastReason = candles.Count == 0 ? "No closed candles yet." : "Waiting for enough closed candles.";
        for (var i = 1; i < candles.Count; i++)
        {
            var window = candles.Take(i + 1).ToList();
            lastSignal = _strategy.Evaluate(
                definition,
                new StrategyContext
                {
                    ClosedCandles = window,
                    CurrentPrice = window[^1].Close,
                    HasOpenPosition = open,
                    AverageEntryPrice = open ? window[^1].Close : null,
                    PositionSide = side
                },
                out lastReason);
            if (!open && lastSignal is SignalType.Buy or SignalType.Sell)
            {
                open = true;
                side = lastSignal == SignalType.Sell ? PositionSide.Short : PositionSide.Long;
            }
            else if (open && (lastSignal is SignalType.Exit
                || (side == PositionSide.Long && lastSignal == SignalType.Sell)
                || (side == PositionSide.Short && lastSignal == SignalType.Buy)))
            {
                open = false;
            }

            series.Add(new StrategyPreviewBarDto(window[^1].CloseTime, lastSignal.ToString(), window[^1].Close, lastReason));
        }

        var parsed = StrategyTemplates.Read(latest.DefinitionJson);
        return new StrategyPreviewDto(
            strategy.Id,
            strategy.Name,
            parsed.TemplateKey,
            coin,
            (latest.Timeframe).ToBinanceInterval(),
            lastSignal.ToString(),
            lastReason,
            series.TakeLast(40).ToList());
    }

    public async Task<IReadOnlyList<RiskProfileDto>> GetRiskProfilesAsync(string? mode = null, CancellationToken cancellationToken = default)
    {
        _ = mode;
        return (await _store.ListRiskProfilesAsync(cancellationToken))
            .Select(MapRisk)
            .ToList();
    }

    public async Task<StrategyDto> UpdateStrategyScopeAsync(
        Guid strategyId,
        bool appliesToAll,
        IEnumerable<string>? symbols,
        CancellationToken cancellationToken = default)
    {
        var strategy = await _store.GetStrategyAsync(strategyId, cancellationToken)
            ?? throw new DomainException(ErrorCodes.StrategyInvalid, "Strategy was not found.");
        ApplyStrategyScope(strategy, appliesToAll, symbols);
        await _store.SaveChangesAsync(cancellationToken);
        return MapStrategy(strategy, _options);
    }

    public async Task<RiskProfileDto> UpdateRiskScopeAsync(
        Guid riskProfileId,
        bool appliesToAll,
        IEnumerable<string>? symbols,
        CancellationToken cancellationToken = default)
    {
        var risk = await _store.GetRiskProfileByIdAsync(riskProfileId, cancellationToken)
            ?? throw new DomainException(ErrorCodes.ValidationFailed, "Risk profile was not found.");
        return MapRisk(risk);
    }

    public async Task<StrategyDto> CreateStrategyAsync(
        Guid userId,
        SaveStrategyRequest request,
        string? mode = null,
        CancellationToken cancellationToken = default)
    {
        _ = mode;
        var user = userId == Guid.Empty
            ? await _store.GetFirstAdminAsync(cancellationToken)
            : await _store.GetUserAsync(userId, cancellationToken) ?? await _store.GetFirstAdminAsync(cancellationToken);
        await EnsureUniqueStrategyNameAsync(request.Name, null, cancellationToken);
        if (!TimeframeExtensions.TryParseInterval(request.Timeframe, out var timeframe))
        {
            throw new DomainException(ErrorCodes.StrategyInvalid, $"Unknown timeframe '{request.Timeframe}'.");
        }

        var parameters = StrategyTemplates.Validate(ToTemplateParams(request) with { Timeframe = timeframe.ToBinanceInterval() });
        var crossSection = StrategyTemplateKeys.IsCrossSectionalReversal(parameters.TemplateKey);

        var strategy = new Strategy
        {
            UserId = user.Id,
            User = user,
            Name = request.Name.Trim(),
            Description = (request.Description ?? string.Empty).Trim(),
            TemplateKey = parameters.TemplateKey,
            AllowedSide = parameters.AllowedSide,
            IsEnabled = true,
            ValidationStatus = crossSection
                ? StrategyValidationStatuses.Researching
                : StrategyValidationStatuses.ValidationPending
        };
        ApplyStrategyScope(strategy, request.AppliesToAllSymbols, request.Symbols);
        var risk = new RiskProfile
        {
            Name = strategy.Name,
            RiskPerTradePercent = 0.5m,
            StopLossPercent = 2m,
            TakeProfitPercent = 4m,
            MaxLeverage = 3m,
            MaxDailyLossPercent = 0m,
            MaxPortfolioRiskPercent = 4m,
            MaxSimultaneousPositions = 5,
            MaxConsecutiveLosses = 5,
            CooldownMinutes = 30,
            MinimumLiquidationSafetyBufferPercent = 1m,
            AllowLive = true,
            IsActive = false,
            IsSystem = true
        };
        strategy.RiskProfile = risk;
        strategy.RiskProfileId = risk.Id;
        await _store.AddRiskProfileAsync(risk, cancellationToken);
        strategy.Versions.Add(new StrategyVersion
        {
            Strategy = strategy,
            VersionNumber = 1,
            DefinitionJson = StrategyTemplates.Build(strategy.Name, 1, parameters),
            Symbol = "BTCUSDT",
            Timeframe = timeframe
        });
        await _store.AddStrategyAsync(strategy, cancellationToken);
        await _store.SaveChangesAsync(cancellationToken);
        return MapStrategy(strategy, _options);
    }

    public async Task<StrategyDto> UpdateStrategyAsync(
        Guid strategyId,
        SaveStrategyRequest request,
        CancellationToken cancellationToken = default)
    {
        var strategy = await _store.GetStrategyAsync(strategyId, cancellationToken)
            ?? throw new DomainException(ErrorCodes.StrategyInvalid, "Strategy was not found.");
        await EnsureUniqueStrategyNameAsync(request.Name, strategy.Id, cancellationToken);
        if (!TimeframeExtensions.TryParseInterval(request.Timeframe, out var timeframe))
        {
            throw new DomainException(ErrorCodes.StrategyInvalid, $"Unknown timeframe '{request.Timeframe}'.");
        }

        var parameters = StrategyTemplates.Validate(ToTemplateParams(request) with { Timeframe = timeframe.ToBinanceInterval() });

        strategy.Name = request.Name.Trim();
        strategy.Description = (request.Description ?? string.Empty).Trim();
        strategy.TemplateKey = parameters.TemplateKey;
        strategy.AllowedSide = parameters.AllowedSide;
        ApplyStrategyScope(strategy, request.AppliesToAllSymbols, request.Symbols);

        var latest = strategy.Versions.OrderByDescending(v => v.VersionNumber).FirstOrDefault();
        var definitionChanged = latest is null
            || latest.Timeframe != timeframe
            || StrategyTemplates.Read(latest.DefinitionJson) != parameters;
        if (latest is null || (definitionChanged && latest.IsImmutable))
        {
            var versionNumber = (latest?.VersionNumber ?? 0) + 1;
            strategy.Versions.Add(new StrategyVersion
            {
                Strategy = strategy,
                VersionNumber = versionNumber,
                DefinitionJson = StrategyTemplates.Build(strategy.Name, versionNumber, parameters),
                Symbol = "BTCUSDT",
                Timeframe = timeframe
            });
        }
        else if (definitionChanged)
        {
            latest.DefinitionJson = StrategyTemplates.Build(strategy.Name, latest.VersionNumber, parameters);
            latest.Timeframe = timeframe;
        }

        await _store.SaveChangesAsync(cancellationToken);
        return MapStrategy(strategy, _options);
    }

    public async Task<StrategyDto> SetStrategyEnabledAsync(
        Guid strategyId,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        var strategy = await _store.GetStrategyAsync(strategyId, cancellationToken)
            ?? throw new DomainException(ErrorCodes.StrategyInvalid, "Strategy was not found.");
        if (enabled && strategy.IsArchived)
        {
            throw new DomainException(ErrorCodes.StrategyInvalid, $"{strategy.Name} is archived.");
        }
        strategy.IsEnabled = enabled;
        await _store.SaveChangesAsync(cancellationToken);
        return MapStrategy(strategy, _options);
    }

    public async Task<RiskProfileDto> CreateRiskProfileAsync(
        SaveRiskProfileRequest request,
        CancellationToken cancellationToken = default)
    {
        throw new DomainException(ErrorCodes.ValidationFailed, "Use LOW, MEDIUM, or HIGH. Extra risk books are not allowed.");
    }

    public async Task<RiskProfileDto> UpdateRiskProfileAsync(
        Guid riskProfileId,
        SaveRiskProfileRequest request,
        CancellationToken cancellationToken = default)
    {
        var risk = await _store.GetRiskProfileByIdAsync(riskProfileId, cancellationToken)
            ?? throw new DomainException(ErrorCodes.ValidationFailed, "Risk profile was not found.");
        ApplyRiskValues(risk, request);
        await _store.SaveChangesAsync(cancellationToken);
        return MapRisk(risk);
    }

    public async Task<RiskProfileDto> ActivateRiskProfileAsync(Guid riskProfileId, CancellationToken cancellationToken = default)
    {
        var books = await _store.ListRiskProfilesAsync(cancellationToken);
        var selected = books.FirstOrDefault(r => r.Id == riskProfileId)
            ?? throw new DomainException(ErrorCodes.ValidationFailed, "Risk profile was not found.");
        foreach (var book in books)
        {
            book.IsActive = book.Id == selected.Id;
        }

        await _store.SaveChangesAsync(cancellationToken);
        return MapRisk(selected);
    }

    public async Task<RiskPreviewDto> PreviewRiskAsync(string mode, decimal price, CancellationToken cancellationToken = default)
    {
        var profile = await _store.GetConservativeRiskAsync(cancellationToken);
        if (!string.Equals(mode, "Live", StringComparison.OrdinalIgnoreCase))
        {
            throw new DomainException(ErrorCodes.ValidationFailed, $"Trading mode '{mode}' is not supported. Risk preview uses the live wallet.");
        }

        await RefreshLiveCacheIfStaleAsync(cancellationToken);
        var available = _live.Current.UsdtFree ?? _live.Current.FuturesUsdt;

        var entry = price > 0m ? price : 100_000m;
        var open = await _store.GetOpenPositionsForModeAsync(TradingMode.Live, cancellationToken);
        var openRisk = available > 0m ? open.Sum(p => p.InitialRiskUsdt) / available * 100m : 0m;
        var plan = RiskEngine.Plan(profile, available, entry, PositionSide.Long, openRisk, null);
        return new RiskPreviewDto(
            profile.Name,
            plan.AvailableBalance,
            plan.RiskPerTradePercent,
            plan.RiskAmount,
            plan.Price,
            plan.StopLossPercent,
            plan.StopLossPrice,
            plan.TakeProfitPercent,
            plan.TakeProfitPrice,
            plan.PositionNotional,
            plan.Leverage,
            plan.IsolatedMargin,
            plan.EstimatedFee,
            plan.EstimatedEntryFee,
            plan.EstimatedExitFee,
            plan.EstimatedSlippage,
            plan.EstimatedTotalRisk,
            plan.LiquidationPrice,
            plan.PortfolioRiskBefore,
            plan.PortfolioRiskAfter,
            plan.Allowed,
            plan.Reason);
    }

    private async Task EnsureUniqueStrategyNameAsync(string name, Guid? exceptId, CancellationToken cancellationToken)
    {
        var trimmed = name.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new DomainException(ErrorCodes.StrategyInvalid, "Strategy name is required.");
        }

        var exists = (await _store.ListStrategiesAsync(cancellationToken))
            .Any(row => row.Id != exceptId && string.Equals(row.Name, trimmed, StringComparison.OrdinalIgnoreCase));
        if (exists)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "A strategy with this name already exists.");
        }
    }

    private static void ApplyStrategyScope(Strategy strategy, bool appliesToAll, IEnumerable<string>? symbols)
    {
        var list = SymbolScope.Parse(SymbolScope.Join(symbols));
        if (!appliesToAll && list.Count == 0)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "Pick at least one coin, or set this strategy to all USD-M USDT perpetuals.");
        }

        strategy.AppliesToAllSymbols = appliesToAll;
        strategy.AllowedSymbolsCsv = appliesToAll ? null : SymbolScope.Join(list);
    }

    private static void ApplyRiskValues(RiskProfile risk, SaveRiskProfileRequest request)
    {
        if (request.RiskPerTradePercent <= 0m || request.RiskPerTradePercent > 10m)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "Risk per trade % must be between 0 and 10.");
        }

        if (request.StopLossPercent <= 0m || request.TakeProfitPercent <= 0m)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "Stop loss and take profit percents must be greater than zero.");
        }

        if (request.MaxLeverage < 1m || request.MaxLeverage > 20m)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "Isolated leverage must be between 1x and 20x.");
        }

        if (request.MaxPortfolioRiskPercent <= 0m || request.MaxPortfolioRiskPercent > 50m)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "Maximum portfolio planned risk must be between 0% and 50%.");
        }

        if (request.MaxSimultaneousPositions < 1 || request.MaxSimultaneousPositions > 20)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "Maximum simultaneous positions per strategy must be between 1 and 20.");
        }

        if (request.MaxConsecutiveLosses < 0 || request.MaxConsecutiveLosses > 50)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "Consecutive loss limit must be between 0 and 50. Zero turns it off.");
        }

        if (request.CooldownMinutes < 0 || request.CooldownMinutes > 1440)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "Cooldown must be between 0 and 1440 minutes. Zero turns it off.");
        }

        if (request.MinimumLiquidationSafetyBufferPercent < 0.1m || request.MinimumLiquidationSafetyBufferPercent > 20m)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "Liquidation safety buffer must be between 0.1% and 20%.");
        }

        if (request.MaxWeeklyLossPercent is < 0m or > 50m || request.MaxDrawdownPercent is < 0m or > 80m)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "Weekly loss must be 0–50% and drawdown 0–80%. Zero turns a limit off.");
        }

        risk.MaxWeeklyLossPercent = request.MaxWeeklyLossPercent ?? risk.MaxWeeklyLossPercent;
        risk.MaxDrawdownPercent = request.MaxDrawdownPercent ?? risk.MaxDrawdownPercent;
        risk.RiskPerTradePercent = request.RiskPerTradePercent;
        risk.StopLossPercent = request.StopLossPercent;
        risk.TakeProfitPercent = request.TakeProfitPercent;
        risk.MaxLeverage = request.MaxLeverage;
        risk.MaxDailyLossPercent = request.MaxDailyLossPercent;
        risk.MaxPortfolioRiskPercent = request.MaxPortfolioRiskPercent;
        risk.MaxSimultaneousPositions = request.MaxSimultaneousPositions;
        risk.MaxConsecutiveLosses = request.MaxConsecutiveLosses;
        risk.CooldownMinutes = request.CooldownMinutes;
        risk.MinimumLiquidationSafetyBufferPercent = request.MinimumLiquidationSafetyBufferPercent;
        risk.AllowLive = request.AllowLive;
    }

    private static StrategyTemplateParams ToTemplateParams(SaveStrategyRequest request) =>
        new(
            request.TemplateKey,
            request.AllowedSide,
            request.Timeframe,
            request.EmaFast,
            request.EmaSlow,
            request.RsiPeriod,
            request.RsiMinimum,
            request.RsiLongMax,
            request.RsiOversold,
            request.RsiOverbought,
            request.MacdFast,
            request.MacdSlow,
            request.MacdSignal,
            request.BbPeriod,
            request.BbStdDev,
            request.DonchianLength,
            new StrategyQualityParams(
                request.RequireVolume,
                request.VolumeLookback,
                request.MinAtrPercent,
                request.MaxAtrPercent),
            request.EntryLookback,
            request.ExitLookback,
            request.AtrPeriod,
            request.AtrStopMultiplier,
            request.TrendEmaPeriod,
            request.VolumeFilterEnabled,
            request.RelativeVolumePeriod,
            request.MinimumRelativeVolume,
            request.MaxVwapDistanceAtr,
            request.StopAtrMultiplier,
            request.VolatilityLookback,
            request.CompressionPercentile,
            request.AtrExpansionLookback,
            request.BreakoutRelativeVolume,
            request.SupertrendPeriod,
            request.SupertrendMultiplier,
            request.AdxPeriod,
            request.MinimumAdx);

    private static void EnsureStrategyEnabled(Strategy strategy)
    {
        if (!strategy.IsEnabled)
        {
            throw new DomainException(
                ErrorCodes.StrategyInvalid,
                $"{strategy.Name} is disabled. Enable it on Strategies. The template is not deleted.");
        }
    }

    private static StrategyDto MapStrategy(Strategy strategy, TradingOptions? options = null)
    {
        var latest = strategy.Versions.OrderByDescending(v => v.VersionNumber).FirstOrDefault();
        var parsed = StrategyTemplates.Read(latest?.DefinitionJson);
        var template = StrategyTemplateKeys.Normalize(
            string.IsNullOrWhiteSpace(strategy.TemplateKey) ? parsed.TemplateKey : strategy.TemplateKey);
        var side = StrategySides.Normalize(
            string.IsNullOrWhiteSpace(strategy.AllowedSide) ? parsed.AllowedSide : strategy.AllowedSide);
        var quality = parsed.Quality ?? new StrategyQualityParams();
        return new StrategyDto(
            strategy.Id,
            strategy.Name,
            strategy.Description,
            latest?.VersionNumber ?? 1,
            (latest?.Timeframe ?? Timeframe.FiveMinutes).ToBinanceInterval(),
            strategy.AppliesToAllSymbols,
            SymbolScope.Parse(strategy.AllowedSymbolsCsv),
            template,
            StrategyTemplates.DisplayName(template),
            side,
            StrategyTemplates.Blurb(template),
            parsed.EmaFast,
            parsed.EmaSlow,
            parsed.RsiPeriod,
            parsed.RsiMinimum,
            parsed.RsiLongMax,
            parsed.RsiOversold,
            parsed.RsiOverbought,
            parsed.MacdFast,
            parsed.MacdSlow,
            parsed.MacdSignal,
            parsed.BbPeriod,
            parsed.BbStdDev,
            parsed.DonchianLength,
            quality.RequireVolume,
            quality.VolumeLookback,
            quality.MinAtrPercent,
            quality.MaxAtrPercent,
            latest?.IsImmutable ?? false,
            strategy.IsEnabled,
            string.IsNullOrWhiteSpace(strategy.ValidationStatus)
                ? StrategyValidationStatuses.ValidationPending
                : strategy.ValidationStatus,
            StrategyTemplateKeys.TimeframesFor(template),
            StrategyTemplateKeys.DirectionsFor(template),
            StrategyTemplates.DataDependencies(template),
            parsed.EntryLookback,
            parsed.ExitLookback,
            parsed.AtrPeriod,
            parsed.AtrStopMultiplier,
            parsed.TrendEmaPeriod,
            parsed.VolumeFilterEnabled,
            parsed.RelativeVolumePeriod,
            parsed.MinimumRelativeVolume,
            parsed.MaxVwapDistanceAtr,
            parsed.StopAtrMultiplier,
            parsed.VolatilityLookback,
            parsed.CompressionPercentile,
            parsed.AtrExpansionLookback,
            parsed.BreakoutRelativeVolume,
            parsed.SupertrendPeriod,
            parsed.SupertrendMultiplier,
            parsed.AdxPeriod,
            parsed.MinimumAdx,
            StrategyTemplateKeys.Family(template),
            StrategyTemplateKeys.IsNearMiss(template),
            StrategyTemplateKeys.IsNearMiss(template)
                && options?.PriceAction.Enabled == true
                && options.PriceAction.PaperEnabled
                && NearMissGate.CandidateEnabled(options.PriceAction, template),
            StrategyTemplateKeys.IsNearMiss(template)
                && options?.PriceAction.Enabled == true
                && options.PriceAction.LiveEnabled
                && NearMissGate.CandidateEnabled(options.PriceAction, template),
            StrategyTemplateKeys.NearMissHypothesisId(template),
            strategy.RiskProfileId,
            strategy.RiskProfile?.StopLossPercent ?? 0m,
            strategy.RiskProfile?.TakeProfitPercent ?? 0m,
            strategy.RiskProfile?.RiskPerTradePercent ?? 0m,
            strategy.RiskProfile?.MaxLeverage ?? 0m,
            strategy.RiskProfile?.MaxSimultaneousPositions ?? 0,
            strategy.RiskProfile?.MaxConsecutiveLosses ?? 0,
            strategy.RiskProfile?.CooldownMinutes ?? 0);
    }

    private static RiskProfileDto MapRisk(RiskProfile risk) =>
        new(
            risk.Id,
            risk.Name,
            risk.RiskPerTradePercent,
            risk.StopLossPercent,
            risk.TakeProfitPercent,
            risk.MaxLeverage,
            risk.MaxDailyLossPercent,
            risk.MaxPortfolioRiskPercent,
            risk.MaxSimultaneousPositions,
            risk.MaxConsecutiveLosses,
            risk.CooldownMinutes,
            risk.MinimumLiquidationSafetyBufferPercent,
            risk.IsActive,
            risk.AllowLive,
            risk.IsSystem,
            risk.MaxWeeklyLossPercent,
            risk.MaxDrawdownPercent);
}
