using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Bots;
using TradingPlatform.Domain.Errors;
using TradingPlatform.Domain.Identity;
using TradingPlatform.Domain.Orders;
using TradingPlatform.Domain.Positions;
using TradingPlatform.Domain.Trades;
using TradingPlatform.Domain.Trading;

namespace TradingPlatform.Binance;

public sealed partial class ExchangeAccountService
{
    private void QueueHistoryPersist(
        string apiKey,
        string apiSecret,
        IReadOnlyList<LiveOpenPosition> openPositions,
        bool force = false)
    {
        if (!force && DateTimeOffset.UtcNow - LastHistoryUtc < HistoryEvery)
        {
            return;
        }

        if (!HistoryGate.Wait(0))
        {
            return;
        }

        var snapshot = openPositions.ToList();
        _ = Task.Run(async () =>
        {
            try
            {
                await using var scope = _scopes.CreateAsyncScope();
                var inner = (ExchangeAccountService)scope.ServiceProvider.GetRequiredService<IExchangeAccountService>();
                await inner.PersistHistoryLedgerAsync(apiKey, apiSecret, snapshot, CancellationToken.None);
                LastHistoryUtc = DateTimeOffset.UtcNow;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Live Isolated history persist skipped");
            }
            finally
            {
                HistoryGate.Release();
            }
        });
    }

    private async Task<List<Bot>> LoadLiveBotsAsync(CancellationToken cancellationToken)
    {
        var user = await _trading.GetFirstAdminAsync(cancellationToken);
        return (await _trading.ListWorkspaceBotsAsync(user.Id, TradingMode.Live, cancellationToken))
            .Where(bot => bot.StrategyVersion is not null)
            .ToList();
    }

    private async Task<Dictionary<string, Bot>> LoadLiveBotsBySymbolAsync(
        CancellationToken cancellationToken,
        List<Bot>? loaded = null)
    {
        var bots = loaded ?? await LoadLiveBotsAsync(cancellationToken);
        var book = await _trading.GetOpenPositionsForModeAsync(TradingMode.Live, cancellationToken);
        return bots
            .GroupBy(bot => bot.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => LiveOwnerFor(group.Key, group.ToList(), book),
                StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Keep in sync with IsolatedOccupancy.PickLiveOwner: open snapshot owns the coin;
    /// otherwise the earliest-started running bot may occupy it.
    /// </summary>
    private static Bot LiveOwnerFor(string symbol, IReadOnlyList<Bot> bots, IReadOnlyList<Position> book)
    {
        var holders = book
            .Where(row =>
                row.Quantity > 0m
                && string.Equals(row.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
            .OrderBy(row => row.OpenedAt)
            .ThenBy(row => row.BotId)
            .ToList();
        if (holders.Count > 0)
        {
            var ownerId = holders[0].BotId;
            return bots.FirstOrDefault(bot => bot.Id == ownerId) ?? bots[0];
        }

        return bots
            .OrderBy(bot => bot.Status == BotStatus.Running ? 0 : 1)
            .ThenBy(bot => bot.StartedAt ?? DateTimeOffset.MaxValue)
            .ThenBy(bot => bot.Id)
            .First();
    }

    private async Task PersistOpenLedgerAsync(
        IReadOnlyList<LiveOpenOrder> openOrders,
        IReadOnlyList<LiveOpenPosition> openPositions,
        CancellationToken cancellationToken)
    {
        var bots = await LoadLiveBotsBySymbolAsync(cancellationToken);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in openOrders.Where(item =>
                     string.Equals(item.Venue, "Futures", StringComparison.OrdinalIgnoreCase)))
        {
            if (!bots.TryGetValue(row.Symbol, out var bot) &&
                !bots.TryGetValue(row.Symbol.Trim().ToUpperInvariant(), out bot))
            {
                continue;
            }

            var qty = row.Quantity > 0m
                ? row.Quantity
                : openPositions.FirstOrDefault(item =>
                    string.Equals(item.Symbol, row.Symbol, StringComparison.OrdinalIgnoreCase))?.Quantity ?? 0m;
            await UpsertLiveOrderAsync(
                bot,
                row.Symbol,
                OrderLedger.ParseSide(row.Side),
                OrderLedger.ParseType(row.Type),
                OrderLedger.ParseStatus(row.Status),
                row.Price is > 0m ? row.Price : null,
                qty,
                row.FilledQuantity,
                row.ClientOrderId,
                row.ExchangeOrderId,
                row.CreatedAt,
                seen,
                cancellationToken);
        }

        await _trading.SaveChangesAsync(cancellationToken);
    }

    private async Task PersistHistoryLedgerAsync(
        string apiKey,
        string apiSecret,
        IReadOnlyList<LiveOpenPosition> openPositions,
        CancellationToken cancellationToken)
    {
        var liveBots = await LoadLiveBotsAsync(cancellationToken);
        var bots = await LoadLiveBotsBySymbolAsync(cancellationToken, liveBots);
        var ledgerBot = liveBots.FirstOrDefault();
        Bot? BotFor(string symbol)
        {
            var key = symbol.Trim().ToUpperInvariant();
            if (key.Length == 0)
            {
                return null;
            }

            return bots.GetValueOrDefault(key) ?? ledgerBot;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var outsideMarks = new List<ExternalBook.OutsideMark>();
        var fillsBySymbol = new Dictionary<string, List<UserTradeFill>>(StringComparer.OrdinalIgnoreCase);
        var symbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var openCoins = new HashSet<string>(
            openPositions.Where(item => item.Quantity > 0m).Select(item => item.Symbol),
            StringComparer.OrdinalIgnoreCase);
        foreach (var coin in openCoins)
        {
            symbols.Add(coin);
        }

        foreach (var row in await _trading.GetOpenPositionsForModeAsync(TradingMode.Live, cancellationToken))
        {
            if (row.Quantity > 0m && row.ClosedAt is null && !string.IsNullOrWhiteSpace(row.Symbol))
            {
                symbols.Add(row.Symbol);
            }
        }

        IReadOnlyList<IncomeRow> income = [];
        try
        {
            var incomeJson = await _signed.GetFuturesIncomeAsync(
                apiKey,
                apiSecret,
                "REALIZED_PNL",
                cancellationToken);
            income = ParseIncome(incomeJson);
            foreach (var row in income)
            {
                symbols.Add(row.Symbol);
            }
        }
        catch (Exception ex)
        {
            _logger.LogInformation("Futures realized PnL income skipped: {Message}", ex.Message);
        }

        FundingLedger? funding = null;
        try
        {
            var fundingRows = ParseIncome(await _signed.GetFuturesIncomeAsync(apiKey, apiSecret, "FUNDING_FEE", cancellationToken));
            funding = FundingLedger.From(fundingRows.Select(row => (row.Symbol, row.Pnl, row.Time)).ToList(), DateTimeOffset.UtcNow, 1000);
        }
        catch (Exception ex)
        {
            _logger.LogInformation("Futures funding income skipped. Trade funding stays unrecorded: {Message}", ex.Message);
        }

        foreach (var symbol in symbols)
        {
            var bot = BotFor(symbol);
            if (bot is null)
            {
                continue;
            }

            await PersistOrderHistoryAsync(bot, symbol, apiKey, apiSecret, seen, outsideMarks, cancellationToken);

            try
            {
                var json = await _signed.GetFuturesUserTradesAsync(
                    apiKey,
                    apiSecret,
                    symbol,
                    null,
                    cancellationToken);
                var fills = ParseUserTrades(json).ToList();
                fillsBySymbol[symbol] = fills;
                foreach (var trade in fills)
                {
                    await UpsertLiveOrderAsync(
                        bot,
                        symbol,
                        trade.Side,
                        OrderType.Market,
                        OrderStatus.Filled,
                        trade.Price,
                        trade.Quantity,
                        trade.Quantity,
                        BinanceClosedFill.TradeKey(trade.TradeId),
                        trade.OrderId,
                        trade.Time,
                        seen,
                        cancellationToken,
                        trade.Fee,
                        trade.TradeId,
                        trade.RealizedPnl,
                        trade.FeeAsset);
                }
            }
            catch (DomainException ex) when (ex.Code == ErrorCodes.ExchangeRateLimit)
            {
                _logger.LogInformation(
                    "Fill history paused at {Symbol}: the Binance weight budget is full. The remaining coins are read on the next history pass.",
                    symbol);
                break;
            }
            catch (Exception ex)
            {
                _logger.LogInformation("userTrades skipped for {Symbol}: {Message}", symbol, ex.Message);
            }
        }

        if (symbols.Count > 0)
        {
            var stored = await _trading.GetOutsideBookMarksAsync(
                symbols.ToList(),
                DateTimeOffset.UtcNow.AddDays(-60),
                cancellationToken);
            outsideMarks.AddRange(stored);
        }

        foreach (var (symbol, fills) in fillsBySymbol)
        {
            var bot = BotFor(symbol);
            if (bot is null)
            {
                continue;
            }

            var marks = outsideMarks.Where(mark => string.Equals(mark.Symbol, symbol, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var trip in BinanceClosedFill.RoundTrips(
                         symbol,
                         fills.Select(item => new BinanceClosedFill.Fill(
                             item.Side,
                             item.Price,
                             item.Quantity,
                             item.Fee,
                             item.Time,
                             item.TradeId,
                             item.RealizedPnl,
                             item.FeeAsset)).ToList()))
            {
                if (ExternalBook.TripBelongsOutside(trip.OpenedAt, trip.ClosedAt, marks))
                {
                    await ForgetOutsideTripAsync(bot, trip, cancellationToken);
                    continue;
                }

                var owner = await TripOwnerAsync(
                    ExternalBook.EntryOrderId(trip.OpenedAt, trip.EntrySide.ToString(), marks),
                    symbol,
                    liveBots,
                    cancellationToken);
                if (owner is null)
                {
                    continue;
                }

                await UpsertClosedTradeAsync(owner, trip, funding, cancellationToken);
            }

            foreach (var fill in fills)
            {
                await RepairShellCloseAsync(symbol, fill, cancellationToken);
            }
        }

        foreach (var row in income)
        {
            if (fillsBySymbol.TryGetValue(row.Symbol, out var known) && known.Count > 0)
            {
                continue;
            }

            var bot = BotFor(row.Symbol);
            if (bot is null)
            {
                continue;
            }

            var fill = MatchFill(fillsBySymbol, row);
            var opened = fill?.Time ?? row.Time;
            var marks = outsideMarks.Where(mark => string.Equals(mark.Symbol, row.Symbol, StringComparison.OrdinalIgnoreCase)).ToList();
            var trip = new BinanceClosedFill.ClosedIsolated(
                    row.Symbol,
                    fill?.Side == OrderSide.Buy ? OrderSide.Sell : OrderSide.Buy,
                    fill?.Quantity ?? 0m,
                    fill is { Quantity: > 0m, Price: > 0m }
                        ? BinanceClosedFill.EntryPrice(fill.Side, fill.Price, fill.Quantity, fill.RealizedPnl)
                        : 0m,
                    fill?.Price ?? 0m,
                    fill is not null && BinanceClosedFill.IsClosing(fill.RealizedPnl) ? fill.RealizedPnl : row.Pnl,
                    fill is null ? FeeBook.Unknown() : FeeBook.FromReport(fill.Fee, fill.FeeAsset),
                    opened,
                    opened,
                    string.IsNullOrWhiteSpace(row.TradeId) ? row.TranId.ToString() : row.TradeId);
            if (ExternalBook.TripBelongsOutside(opened, opened, marks))
            {
                await ForgetOutsideTripAsync(bot, trip, cancellationToken);
                continue;
            }

            var owner = await TripOwnerAsync(
                ExternalBook.LatestBotOrderId(opened, marks),
                row.Symbol,
                liveBots,
                cancellationToken);
            if (owner is null)
            {
                continue;
            }

            await UpsertClosedTradeAsync(owner, trip, null, cancellationToken);
        }

        await _trading.SaveChangesAsync(cancellationToken);
    }

    private async Task PersistOrderHistoryAsync(
        Bot bot,
        string symbol,
        string apiKey,
        string apiSecret,
        HashSet<string> seen,
        List<ExternalBook.OutsideMark> outsideMarks,
        CancellationToken cancellationToken)
    {
        try
        {
            var json = await _signed.GetFuturesAllOrdersAsync(apiKey, apiSecret, symbol, cancellationToken);
            foreach (var row in ParseOrders(json, "Futures"))
            {
                ExternalBook.Note(outsideMarks, symbol, row.ClientOrderId, row.Type, row.Status, row.CreatedAt, row.Side);
                await UpsertLiveOrderAsync(
                    bot,
                    symbol,
                    OrderLedger.ParseSide(row.Side),
                    OrderLedger.ParseType(row.Type),
                    OrderLedger.ParseStatus(row.Status),
                    row.Price is > 0m ? row.Price : null,
                    row.Quantity,
                    row.FilledQuantity,
                    row.ClientOrderId,
                    row.ExchangeOrderId,
                    row.CreatedAt,
                    seen,
                    cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogInformation("allOrders skipped for {Symbol}: {Message}", symbol, ex.Message);
        }

        try
        {
            var json = await _signed.GetFuturesAllAlgoOrdersAsync(apiKey, apiSecret, symbol, cancellationToken);
            foreach (var row in ParseAlgoOrders(json))
            {
                ExternalBook.Note(outsideMarks, symbol, row.ClientOrderId, row.Type, row.Status, row.CreatedAt, row.Side);
                var qty = row.Quantity > 0m ? row.Quantity : 0m;
                await UpsertLiveOrderAsync(
                    bot,
                    symbol,
                    OrderLedger.ParseSide(row.Side),
                    OrderLedger.ParseType(row.Type),
                    OrderLedger.ParseStatus(row.Status),
                    row.Price is > 0m ? row.Price : null,
                    qty,
                    OrderLedger.ParseStatus(row.Status) == OrderStatus.Filled ? qty : 0m,
                    row.ClientOrderId,
                    row.ExchangeOrderId,
                    row.CreatedAt,
                    seen,
                    cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogInformation("allAlgoOrders skipped for {Symbol}: {Message}", symbol, ex.Message);
        }
    }

    private async Task UpsertLiveOrderAsync(
        Bot bot,
        string symbol,
        OrderSide side,
        OrderType type,
        OrderStatus status,
        decimal? price,
        decimal quantity,
        decimal filled,
        string? clientOrderId,
        string? exchangeOrderId,
        DateTimeOffset createdAt,
        HashSet<string> seen,
        CancellationToken cancellationToken,
        decimal? fee = null,
        string? tradeId = null,
        decimal? realizedPnl = null,
        string? feeAsset = null)
    {
        var fillRow = !string.IsNullOrWhiteSpace(tradeId);
        var clientKey = OrderLedger.ClientKey(clientOrderId, fillRow ? null : exchangeOrderId);
        if (clientKey.Length == 0)
        {
            return;
        }

        if (!seen.Add("c:" + clientKey)
            || (!fillRow && !string.IsNullOrWhiteSpace(exchangeOrderId) && !seen.Add("x:" + exchangeOrderId)))
        {
            return;
        }

        var existing = await _trading.GetOrderByClientOrderIdAsync(clientKey, cancellationToken);
        if (existing is not null)
        {
            if (fillRow)
            {
                return;
            }

            existing.Status = status;
            existing.FilledQuantity = filled;
            existing.RemainingQuantity = Math.Max(0m, (existing.Quantity > 0m ? existing.Quantity : quantity) - filled);
            if (price is > 0m)
            {
                existing.Price = price;
                if (status == OrderStatus.Filled)
                {
                    existing.AverageFillPrice = price;
                }
            }

            if (!string.IsNullOrWhiteSpace(exchangeOrderId))
            {
                existing.ExchangeOrderId = exchangeOrderId;
            }

            if (status is OrderStatus.Filled or OrderStatus.Cancelled or OrderStatus.Rejected or OrderStatus.Failed or OrderStatus.Expired)
            {
                existing.RejectReason = null;
            }

            return;
        }

        if (!fillRow
            && !string.IsNullOrWhiteSpace(exchangeOrderId)
            && await _trading.HasKnownOrderAsync(null, exchangeOrderId, cancellationToken))
        {
            return;
        }

        if (!fillRow
            && !string.IsNullOrWhiteSpace(clientOrderId)
            && !string.Equals(clientOrderId, clientKey, StringComparison.Ordinal)
            && await _trading.HasKnownOrderAsync(clientOrderId, exchangeOrderId, cancellationToken))
        {
            return;
        }

        var order = new Order
        {
            BotId = bot.Id,
            ExchangeAccountId = bot.ExchangeAccountId,
            StrategyId = bot.StrategyVersion.StrategyId,
            StrategyVersionId = bot.StrategyVersionId,
            Symbol = symbol.ToUpperInvariant(),
            Side = side,
            Type = type,
            Status = status,
            Price = price,
            AverageFillPrice = status == OrderStatus.Filled ? price : null,
            Quantity = quantity,
            FilledQuantity = filled,
            RemainingQuantity = Math.Max(0m, quantity - filled),
            ClientOrderId = clientKey,
            IdempotencyKey = clientKey,
            ExchangeOrderId = exchangeOrderId,
            Mode = TradingMode.Live,
            CorrelationId = realizedPnl is not null
                ? fee is null
                    ? "binance-fill:" + realizedPnl.Value.ToString(CultureInfo.InvariantCulture)
                    : "binance-fill:"
                        + realizedPnl.Value.ToString(CultureInfo.InvariantCulture)
                        + ":"
                        + fee.Value.ToString(CultureInfo.InvariantCulture)
                        + ":"
                        + (feeAsset ?? "")
                : "binance-ledger",
            SubmittedAt = createdAt,
            ExchangeTimestamp = createdAt,
            CreatedAt = createdAt
        };
        await _trading.AddOrderAsync(order, cancellationToken);
        if (status == OrderStatus.Filled && filled > 0m)
        {
            await _trading.AddExecutionAsync(new Execution
            {
                OrderId = order.Id,
                Order = order,
                ExchangeTradeId = tradeId,
                Price = price ?? 0m,
                Quantity = filled,
                Fee = fee ?? 0m,
                FeeAsset = string.IsNullOrWhiteSpace(feeAsset) ? "" : feeAsset,
                FeeStatus = FeeBook.FromReport(fee, feeAsset).Status,
                IsMaker = false,
                ExchangeTimestamp = createdAt,
                CorrelationId = "binance-ledger"
            }, cancellationToken);
        }
    }

    private async Task ForgetOutsideTripAsync(
        Bot bot,
        BinanceClosedFill.ClosedIsolated trip,
        CancellationToken cancellationToken)
    {
        var nearby = await _trading.FindClosedTradesAroundAsync(trip.Symbol, trip.OpenedAt, trip.ClosedAt, cancellationToken);
        var removed = 0;
        foreach (var trade in nearby.Where(item => ClosedTripMatch.Same(
                     item.Symbol,
                     item.Quantity,
                     item.OpenedAt,
                     item.ClosedAt,
                     trip.Symbol,
                     trip.Quantity,
                     trip.OpenedAt,
                     trip.ClosedAt)))
        {
            _trading.RemoveTrade(trade);
            removed++;
        }

        var open = await _trading.GetOpenTradeAsync(bot.Id, cancellationToken);
        if (open is not null
            && string.Equals(open.Symbol, trip.Symbol, StringComparison.OrdinalIgnoreCase)
            && (open.OpenedAt - trip.OpenedAt).Duration() <= TimeSpan.FromMinutes(15))
        {
            _trading.RemoveTrade(open);
            removed++;
        }

        if (removed > 0)
        {
            _logger.LogInformation(
                "Removed {Count} {Symbol} rows from bot {BotId}. That round trip belongs to news or pump shorts.",
                removed,
                trip.Symbol,
                bot.Id);
        }
    }

    private sealed record TripOwner(Bot Bot, Guid StrategyId, Guid StrategyVersionId);

    /// <summary>
    /// The bot named by the entry order id owns the trip. The strategy is the one stamped on that order when the bot sent it,
    /// so a bot later switched to another strategy does not drag its old trips along.
    /// </summary>
    private async Task<TripOwner?> TripOwnerAsync(
        string? entryOrderId,
        string symbol,
        IReadOnlyList<Bot> bots,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(entryOrderId))
        {
            return null;
        }

        var bot = bots.FirstOrDefault(item =>
            string.Equals(item.Symbol, symbol, StringComparison.OrdinalIgnoreCase)
            && ExternalBook.IsOrderOfBot(entryOrderId, item.Id));
        if (bot?.StrategyVersion is null)
        {
            return null;
        }

        var order = await _trading.GetOrderByClientOrderIdAsync(entryOrderId, cancellationToken);
        if (order is not null
            && order.BotId == bot.Id
            && order.StrategyVersionId != Guid.Empty
            && !(order.CorrelationId ?? "").StartsWith("binance-", StringComparison.OrdinalIgnoreCase))
        {
            return new TripOwner(bot, order.StrategyId, order.StrategyVersionId);
        }

        return new TripOwner(bot, bot.StrategyVersion.StrategyId, bot.StrategyVersionId);
    }

    /// <summary>
    /// The reconciler retires a local row when the exchange is already flat, before this history pass
    /// has the fill. That row keeps a zero gross and no exit price. A closing fill prices it.
    /// A trip that already wrote the exit is left alone.
    /// </summary>
    private async Task RepairShellCloseAsync(
        string symbol,
        UserTradeFill fill,
        CancellationToken cancellationToken)
    {
        if (fill.RealizedPnl == 0m || fill.Quantity <= 0m || fill.Price <= 0m)
        {
            return;
        }

        var nearby = await _trading.FindClosedTradesAroundAsync(symbol, fill.Time, fill.Time, cancellationToken);
        var scale = Math.Max(0.00000001m, fill.Quantity * 0.0001m);
        var shell = nearby
            .Where(item =>
                item.ExitPrice is null
                && item.Quantity > 0m
                && Math.Abs(item.Quantity - fill.Quantity) <= scale
                && item.OpenedAt <= fill.Time
                && item.ClosedAt is { } closed
                && (closed - fill.Time).Duration() <= TimeSpan.FromMinutes(15))
            .OrderBy(item => (item.ClosedAt!.Value - fill.Time).Duration())
            .FirstOrDefault();
        if (shell is null)
        {
            return;
        }

        shell.ExitPrice = fill.Price;
        shell.PnL = fill.RealizedPnl;
        shell.PnLPercent = BinanceClosedFill.PnLPercent(shell.EntryPrice, shell.Quantity, fill.RealizedPnl);
        var exitOrder = await _trading.GetOrderByClientOrderIdAsync(
            BinanceClosedFill.TradeKey(fill.TradeId),
            cancellationToken);
        if (exitOrder is not null)
        {
            shell.ExitOrderId ??= exitOrder.Id;
        }

        var closeFee = FeeBook.FromReport(fill.Fee, fill.FeeAsset);
        if (shell.FeeStatus == FeeKnowledge.Uncertain
            && shell.Fees > 0m
            && closeFee is { Status: FeeKnowledge.Known, Amount: { } closeAmount, Asset: { } asset })
        {
            closeFee = FeeBook.Known(shell.Fees + closeAmount, asset);
        }

        TradeFee.Apply(shell, closeFee, replace: true);
    }

    private async Task UpsertClosedTradeAsync(
        TripOwner owner,
        BinanceClosedFill.ClosedIsolated trip,
        FundingLedger? funding,
        CancellationToken cancellationToken)
    {
        var bot = owner.Bot;
        var tripFunding = funding?.For(trip.Symbol, trip.OpenedAt, trip.ClosedAt);
        if (trip.RealizedPnl == 0m && trip.Quantity <= 0m)
        {
            return;
        }

        if (trip.ClosedAt < bot.CreatedAt)
        {
            return;
        }

        var correlationId = string.IsNullOrWhiteSpace(trip.CloseTradeId)
            ? BinanceClosedFill.TradeKey(trip.Symbol + trip.ClosedAt.ToUnixTimeMilliseconds())
            : BinanceClosedFill.TradeKey(trip.CloseTradeId);
        var nearby = await _trading.FindClosedTradesAroundAsync(
            trip.Symbol,
            trip.OpenedAt,
            trip.ClosedAt,
            cancellationToken);
        if (trip.Quantity <= 0m
            && nearby.Any(item =>
                item.Quantity > 0m
                && item.ClosedAt is { } closed
                && (closed - trip.ClosedAt).Duration() <= TimeSpan.FromMinutes(2)))
        {
            return;
        }

        var around = nearby
            .Where(item => ClosedTripMatch.Same(
                item.Symbol,
                item.Quantity,
                item.OpenedAt,
                item.ClosedAt,
                trip.Symbol,
                trip.Quantity,
                trip.OpenedAt,
                trip.ClosedAt))
            .ToList();
        var existing = around.FirstOrDefault(item =>
                           string.Equals(item.CorrelationId, correlationId, StringComparison.OrdinalIgnoreCase))
                       ?? around.FirstOrDefault(item =>
                           item.CorrelationId.StartsWith(BinanceClosedFill.TradePrefix, StringComparison.OrdinalIgnoreCase)
                           || item.CorrelationId.StartsWith(BinanceClosedFill.IncomePrefix, StringComparison.OrdinalIgnoreCase))
                       ?? around.OrderByDescending(item => item.ClosedAt).FirstOrDefault();
        foreach (var extra in around.Where(item => existing is not null && item.Id != existing.Id))
        {
            _trading.RemoveTrade(extra);
        }

        var exitOrder = await _trading.GetOrderByClientOrderIdAsync(correlationId, cancellationToken);
        var open = await _trading.GetOpenTradeAsync(bot.Id, cancellationToken);
        if (open is not null && !string.Equals(open.Symbol, trip.Symbol, StringComparison.OrdinalIgnoreCase))
        {
            open = null;
        }

        void Apply(Trade trade)
        {
            trade.BotId = bot.Id;
            trade.StrategyId = owner.StrategyId;
            trade.StrategyVersionId = owner.StrategyVersionId;
            trade.Side = trip.EntrySide;
            trade.Quantity = trip.Quantity > 0m ? trip.Quantity : trade.Quantity;
            trade.ExitPrice = trip.ExitPrice > 0m ? trip.ExitPrice : trade.ExitPrice;
            trade.EntryPrice = trip.EntryPrice > 0m ? trip.EntryPrice : trade.EntryPrice;
            trade.PnL = trip.RealizedPnl;
            trade.PnLPercent = BinanceClosedFill.PnLPercent(
                trade.EntryPrice,
                trade.Quantity,
                trip.RealizedPnl);
            trade.FundingPnL = tripFunding ?? trade.FundingPnL;
            TradeFee.Apply(trade, trip.Fee, replace: true);
            trade.OpenedAt = trip.OpenedAt;
            trade.ClosedAt = trip.ClosedAt;
            trade.CorrelationId = correlationId;
            if (exitOrder is not null)
            {
                trade.ExitOrderId ??= exitOrder.Id;
            }
        }

        if (existing is not null)
        {
            Apply(existing);
            if (open is not null && open.Id != existing.Id)
            {
                _trading.RemoveTrade(open);
            }

            return;
        }

        if (open is not null)
        {
            Apply(open);
            return;
        }

        var added = new Trade
        {
            BotId = bot.Id,
            StrategyId = owner.StrategyId,
            StrategyVersionId = owner.StrategyVersionId,
            ExitOrderId = exitOrder?.Id,
            Symbol = trip.Symbol.ToUpperInvariant(),
            Side = trip.EntrySide,
            Quantity = trip.Quantity,
            EntryPrice = trip.EntryPrice,
            ExitPrice = trip.ExitPrice,
            PnL = trip.RealizedPnl,
            PnLPercent = BinanceClosedFill.PnLPercent(trip.EntryPrice, trip.Quantity, trip.RealizedPnl),
            Fees = trip.Fee.Status == FeeKnowledge.Known ? trip.Fee.Amount ?? 0m : trip.Fee.Status == FeeKnowledge.AssetMissing ? trip.Fee.Amount ?? 0m : 0m,
            FeeStatus = trip.Fee.Status,
            FeeAsset = trip.Fee.Status == FeeKnowledge.Known ? trip.Fee.Asset : null,
            FundingPnL = tripFunding,
            OpenedAt = trip.OpenedAt,
            ClosedAt = trip.ClosedAt,
            CorrelationId = correlationId
        };
        TradePnl.Refresh(added);
        await _trading.AddTradeAsync(added, cancellationToken);
    }

    private static UserTradeFill? MatchFill(
        IReadOnlyDictionary<string, List<UserTradeFill>> fillsBySymbol,
        IncomeRow income)
    {
        if (!fillsBySymbol.TryGetValue(income.Symbol, out var fills) || fills.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(income.TradeId))
        {
            var exact = fills.FirstOrDefault(item => item.TradeId == income.TradeId);
            if (exact is not null)
            {
                return exact;
            }
        }

        return fills
            .Where(item => BinanceClosedFill.IsClosing(item.RealizedPnl) && Math.Abs((item.Time - income.Time).TotalSeconds) <= 5)
            .OrderBy(item => Math.Abs(item.RealizedPnl - income.Pnl))
            .FirstOrDefault();
    }
}
