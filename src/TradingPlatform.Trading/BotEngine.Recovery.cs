using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingPlatform.Application.Abstractions;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Abstractions.MarketData;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Balances;
using TradingPlatform.Domain.Bots;
using TradingPlatform.Domain.Errors;
using TradingPlatform.Domain.Market;
using TradingPlatform.Domain.Orders;
using TradingPlatform.Domain.Positions;
using TradingPlatform.Domain.Risk;
using TradingPlatform.Domain.Signals;
using TradingPlatform.Domain.Trades;
using TradingPlatform.Domain.Trading;
using TradingPlatform.Research;
using TradingPlatform.Risk;
using TradingPlatform.Strategies.Engine;
using TradingPlatform.Strategies.Indicators;
using ExecutionFill = TradingPlatform.Domain.Orders.Execution;

namespace TradingPlatform.Trading;

public sealed partial class BotEngine
{
    private async Task RecoverUnresolvedOrdersAsync(CancellationToken cancellationToken)
    {
        var pending = await _store.GetUnresolvedLiveOrdersAsync(cancellationToken);
        _reconciliation.SetUnresolvedCount(pending.Count);
        var now = _clock.UtcNow;
        foreach (var order in pending)
        {
            if (!OrderRecovery.Due(order.CreatedAt, order.UpdatedAt, now))
            {
                continue;
            }

            var connector = _connectors.Create(TradingMode.Live, order.ExchangeAccountId);
            OrderLookup lookup;
            try
            {
                lookup = await connector.GetOrderAsync(order.ClientOrderId, order.ExchangeOrderId, order.Symbol, cancellationToken);
            }
            catch (Exception ex)
            {
                lookup = OrderLookup.Unavailable(ex.Message);
                _logger.LogError(
                    ex,
                    "Unresolved order lookup failed. ClientOrderId {ClientOrderId} CorrelationId {CorrelationId}. The order was not sent again.",
                    order.ClientOrderId,
                    order.CorrelationId);
            }

            order.UpdatedAt = now;
            var decision = OrderRecovery.Decide(lookup);
            _logger.LogWarning(
                "Order recovery {Kind} for {ClientOrderId} CorrelationId {CorrelationId}: {Reason}",
                decision.Kind,
                order.ClientOrderId,
                order.CorrelationId,
                decision.Reason);
            if (decision.Kind == RecoveryKind.LookupUnavailable)
            {
                Record(order, OrderStatus.Uncertain, "binance-live");
                order.RejectReason = decision.Reason;
                _reconciliation.Fail(decision.Reason, now);
                continue;
            }

            if (decision.Kind == RecoveryKind.ConfirmedAbsent || decision.Order is null)
            {
                if (order.FilledQuantity > 0m)
                {
                    Record(order, OrderStatus.Uncertain, "binance-live");
                    order.RejectReason = "The exchange no longer returns this partially filled order. The booked quantity was kept.";
                    _reconciliation.Fail(order.RejectReason, now);
                    continue;
                }

                var submittedAt = order.SubmittedAt ?? order.CreatedAt;
                if (!OrderRecovery.AbsentIsFinal(submittedAt, now, null))
                {
                    Record(order, OrderStatus.Uncertain, "binance-live");
                    order.RejectReason = $"Binance does not show this order yet. Re-checking until {(submittedAt + OrderRecovery.AbsentVerifyWindow):HH:mm:ss} UTC before calling it failed.";
                    continue;
                }

                if (await ExchangeHoldsUnbookedPositionAsync(connector, order, cancellationToken))
                {
                    Record(order, OrderStatus.Uncertain, "binance-live");
                    order.RejectReason = $"Binance does not return this order, but holds a {order.Symbol} position this project has not booked. Not marked failed.";
                    _reconciliation.Fail(order.RejectReason, now);
                    continue;
                }

                Record(order, OrderStatus.Failed, "binance-live");
                order.RejectReason = decision.Reason;
                continue;
            }

            await ApplyRecoveredFillAsync(order, decision.Order, cancellationToken);
        }

        if (pending.Count > 0)
        {
            await _store.SaveChangesAsync(cancellationToken);
        }
    }

    public static readonly TimeSpan EquityPointEvery = TimeSpan.FromMinutes(5);

    /// <summary>The drawdown halt needs a recent point; an older series means recording stopped and the peak is not trusted.</summary>
    public static readonly TimeSpan EquitySeriesMaxAge = TimeSpan.FromMinutes(15);

    private async Task RecordLiveEquityAsync(IReadOnlyList<Bot> bots, CancellationToken cancellationToken)
    {
        var live = _live.Current;
        var account = bots.FirstOrDefault(bot => bot.Mode == TradingMode.Live)?.ExchangeAccountId;
        if (account is not { } accountId || !IsolatedOccupancy.HasFreshFuturesBook(live) || live.FuturesEquity <= 0m)
        {
            return;
        }

        try
        {
            await _store.RecordEquityPointAsync(accountId, TradingMode.Live, live.FuturesEquity, _clock.UtcNow, EquityPointEvery, cancellationToken);
            await _store.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Equity point was not recorded. The drawdown halt fails closed once the series is stale.");
        }
    }

    /// <summary>Percent below the recorded peak, or null when the series is missing or stale.</summary>
    public static decimal? DrawdownPercent(decimal? peak, DateTimeOffset? lastAt, decimal equity, DateTimeOffset now)
    {
        if (peak is not > 0m || lastAt is not { } at || now - at > EquitySeriesMaxAge || equity <= 0m)
        {
            return null;
        }

        return Math.Max(0m, (peak.Value - equity) / peak.Value * 100m);
    }

    /// <summary>UTC Monday 00:00 of the week containing <paramref name="now"/>.</summary>
    public static DateTimeOffset WeekStart(DateTimeOffset now)
    {
        var day = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        return day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
    }

    /// <summary>
    /// True when Binance holds an open position on the order's coin that no local open position accounts for.
    /// An unreadable position list counts as true, so an order is never written off on missing evidence.
    /// </summary>
    private async Task<bool> ExchangeHoldsUnbookedPositionAsync(IExchangeConnector connector, Order order, CancellationToken cancellationToken)
    {
        IReadOnlyList<ExchangePosition> exchange;
        try
        {
            exchange = await connector.GetOpenPositionsAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return true;
        }

        if (!exchange.Any(row => string.Equals(row.Symbol, order.Symbol, StringComparison.OrdinalIgnoreCase) && row.Quantity > 0m))
        {
            return false;
        }

        var local = await _store.GetOpenPositionsForModeAsync(TradingMode.Live, cancellationToken);
        return !local.Any(row => row.Quantity > 0m && string.Equals(row.Symbol, order.Symbol, StringComparison.OrdinalIgnoreCase));
    }

    private async Task ApplyRecoveredFillAsync(Order order, ExchangeOrder confirmed, CancellationToken cancellationToken)
    {
        var feeRows = order.Executions?.Where(item => item.Fee > 0m || !string.IsNullOrWhiteSpace(item.FeeAsset)).ToList() ?? [];
        var feeAssets = feeRows.Select(item => item.FeeAsset).Where(item => !string.IsNullOrWhiteSpace(item)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (feeRows.Count > 0 && (feeAssets.Count != 1 || feeRows.Any(item => string.IsNullOrWhiteSpace(item.FeeAsset))))
        {
            Record(order, OrderStatus.Uncertain, "binance-live");
            order.RejectReason = "Booked commission assets disagree or are missing. The fill was not applied.";
            _reconciliation.Fail(order.RejectReason, _clock.UtcNow);
            return;
        }

        var bookedFee = feeRows.Sum(item => item.Fee);
        var previouslyBooked = order.FilledQuantity;
        var application = FillAccounting.Apply(
            new BookedFill(order.FilledQuantity, order.AverageFillPrice, bookedFee, feeAssets.SingleOrDefault()),
            order.Quantity,
            ReportOf(confirmed));
        var remainderExpired = OrderRecovery.MarketRemainderExpired(
            order.Type,
            application.Status,
            order.SubmittedAt ?? order.CreatedAt,
            _clock.UtcNow);
        Record(order, remainderExpired ? OrderStatus.Expired : application.Status, "binance-live");
        order.FilledQuantity = application.FilledQuantity;
        order.RemainingQuantity = application.RemainingQuantity;
        order.ExchangeOrderId = confirmed.ExchangeOrderId ?? order.ExchangeOrderId;
        order.AverageFillPrice = application.AverageFillPrice ?? order.AverageFillPrice;
        order.RejectReason = application.Uncertain
            ? application.Reason
            : remainderExpired
                ? "Market order is no longer working on Binance. Only the executed quantity was booked; the remainder expired."
                : order.RejectReason;
        if (application.Uncertain)
        {
            _reconciliation.Fail(application.Reason, _clock.UtcNow);
            return;
        }

        if (application.AdditionalFeeKnown)
        {
            await _store.AddExecutionAsync(new ExecutionFill
            {
                OrderId = order.Id,
                ExchangeTradeId = "local-fee:" + order.ClientOrderId + ":" + (bookedFee + application.AdditionalFee).ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + (confirmed.FeeAsset ?? ""),
                Price = order.AverageFillPrice ?? 0m,
                Quantity = 0m,
                Fee = application.AdditionalFee,
                FeeAsset = confirmed.FeeAsset ?? "",
                FeeStatus = FeeKnowledge.Known,
                ExchangeTimestamp = confirmed.ExchangeTimestamp ?? _clock.UtcNow,
                CorrelationId = order.CorrelationId
            }, cancellationToken);
        }

        if (application.NewFill is null)
        {
            return;
        }

        var price = application.NewFill.Price;
        var booked = application.NewFill.Quantity;
        var fee = application.NewFill.FeeKnown ? application.NewFill.Fee : 0m;
        var positions = (await _store.GetOpenPositionsForModeAsync(TradingMode.Live, cancellationToken))
            .Where(item => item.BotId == order.BotId && string.Equals(item.Symbol, order.Symbol, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (positions.Count > 1)
        {
            Record(order, OrderStatus.Uncertain, "binance-live");
            order.RejectReason = "More than one open position matches this coin. The fill was not applied.";
            _reconciliation.Fail(order.RejectReason, _clock.UtcNow);
            return;
        }

        var position = positions.SingleOrDefault();
        var protective = order.Type is OrderType.StopMarket or OrderType.TakeProfitMarket;
        var closes = protective || (position is not null && (
            (position.Side == PositionSide.Long && order.Side == OrderSide.Sell)
            || (position.Side == PositionSide.Short && order.Side == OrderSide.Buy)));
        if (closes && position is null)
        {
            Record(order, OrderStatus.Uncertain, "binance-live");
            order.RejectReason = "The fill cannot be matched to one open position. It was not applied.";
            _reconciliation.Fail(order.RejectReason, _clock.UtcNow);
            return;
        }

        if (closes && position is not null && order.Bot is not null)
        {
            var accountId = order.ExchangeAccountId ?? Guid.Empty;
            var usdt = await _store.GetOrCreateBalanceAsync(accountId, null, "USDT", TradingMode.Live, 0m, cancellationToken);
            var asset = await _store.GetOrCreateBalanceAsync(accountId, null, "BASE", TradingMode.Live, 0m, cancellationToken);
            await CloseFilledPositionAsync(
                order.Bot,
                position,
                order,
                booked,
                price,
                price * booked,
                application.NewFill.FeeKnown ? fee : 0m,
                usdt,
                asset,
                order.CorrelationId,
                application.NewFill.FeeKnown && !string.IsNullOrWhiteSpace(confirmed.FeeAsset),
                confirmed.FeeAsset,
                cancellationToken);
        }
        else if (position is not null
            && !closes
            && previouslyBooked <= 0m
            && position.OpenedAt >= (order.SubmittedAt ?? order.CreatedAt))
        {
            position.Quantity = application.FilledQuantity;
            position.AverageEntryPrice = price;
            position.CurrentPrice = price;
            if (application.NewFill.FeeKnown)
            {
                position.Fees += fee;
            }

            if (order.Bot is not null)
            {
                order.Bot.LastError = $"The {order.Symbol} row recorded from the exchange snapshot is this order's fill. Its size was set from the fill, not added to it.";
            }
        }
        else if (position is not null)
        {
            var total = position.Quantity + booked;
            position.AverageEntryPrice = total <= 0m
                ? price
                : ((position.AverageEntryPrice * position.Quantity) + (price * booked)) / total;
            position.Quantity = total;
            position.CurrentPrice = price;
            if (application.NewFill.FeeKnown)
            {
                position.Fees += fee;
            }
        }
            else if (order.Bot is not null && !protective)
            {
                var coinAlreadyOpen = (await _store.GetOpenPositionsForModeAsync(TradingMode.Live, cancellationToken))
                    .Any(row => row.Quantity > 0m
                        && string.Equals(row.Symbol, order.Symbol, StringComparison.OrdinalIgnoreCase));
                if (coinAlreadyOpen)
                {
                    order.Bot.LastError = $"Isolated {order.Symbol} is already open. The fill was not booked as a second position.";
                }
                else
                {
                    await _store.AddPositionAsync(new Position
                    {
                        BotId = order.BotId,
                        Symbol = order.Symbol,
                        Side = order.Side == OrderSide.Sell ? PositionSide.Short : PositionSide.Long,
                        Quantity = booked,
                        AverageEntryPrice = price,
                        CurrentPrice = price,
                        Fees = application.NewFill.FeeKnown ? fee : 0m,
                        OpenedAt = _clock.UtcNow
                    }, cancellationToken);
                    order.Bot.LastError = "A late fill was booked from the exchange. Protective orders still have to be confirmed.";
                }
            }

        await _store.AddExecutionAsync(new ExecutionFill
        {
            OrderId = order.Id,
            ExchangeTradeId = "local-fill:" + order.ClientOrderId + ":" + application.FilledQuantity.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Price = price,
            Quantity = booked,
            Fee = application.NewFill.FeeKnown ? fee : 0m,
            FeeAsset = application.NewFill.FeeKnown ? confirmed.FeeAsset ?? "" : "",
            FeeStatus = application.NewFill.FeeKnown && !string.IsNullOrWhiteSpace(confirmed.FeeAsset)
                ? FeeKnowledge.Known
                : FeeKnowledge.Unknown,
            ExchangeTimestamp = confirmed.ExchangeTimestamp ?? _clock.UtcNow,
            CorrelationId = order.CorrelationId
        }, cancellationToken);
    }

    private static ExchangeFillReport ReportOf(ExchangeOrder order) =>
        new(
            order.Status,
            order.FilledQuantity,
            order.AverageFillPrice ?? order.Price,
            order.FeeKnown ? order.Fee : null,
            order.ExchangeOrderId,
            null,
            order.CumulativeQuote,
            true,
            order.FeeKnown ? order.FeeAsset : null);

    public async Task ClosePositionAsync(Guid positionId, CancellationToken cancellationToken = default)
    {
        var (bot, position, liveOverlay) = await ResolveCloseTargetAsync(positionId, cancellationToken);
        if (bot is null || position is null)
        {
            await CloseOutsidePositionAsync(positionId, liveOverlay!, cancellationToken);
            return;
        }

        await FlattenPositionAsync(bot, position, liveOverlay, "Manual close", cancellationToken);
        bot.LastError = "Manual close submitted to Binance.";
        await _store.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// The operator closes a desk or hand position. No bot opened it, so no bot books the result:
    /// that would change the bot's PnL and loss streak.
    /// </summary>
    private async Task CloseOutsidePositionAsync(Guid positionId, LiveOpenPosition overlay, CancellationToken cancellationToken)
    {
        var accounts = await LiveAccountIdsAsync(cancellationToken);
        if (accounts.Count == 0)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "No live Binance account is saved. Close this position on Binance.");
        }

        var side = overlay.Side is "Short" or "Sell" ? PositionSide.Short : PositionSide.Long;
        foreach (var accountId in accounts)
        {
            var connector = _connectors.Create(TradingMode.Live, accountId);
            var live = (await connector.GetOpenPositionsAsync(cancellationToken)).FirstOrDefault(row =>
                row.Quantity > 0m
                && row.Side == side
                && string.Equals(row.Symbol, overlay.Symbol, StringComparison.OrdinalIgnoreCase));
            if (live is null)
            {
                continue;
            }

            var clientOrderId = ManualCloseClientOrderId(positionId, live.Quantity, _clock.UtcNow.ToUnixTimeSeconds() / 60);
            var closed = await connector.PlaceOrderAsync(
                new PlaceOrderRequest(
                    clientOrderId,
                    live.Symbol,
                    side == PositionSide.Short ? OrderSide.Buy : OrderSide.Sell,
                    OrderType.Market,
                    live.Quantity,
                    null,
                    null,
                    ReduceOnly: true),
                cancellationToken);
            _logger.LogWarning(
                "Operator closed {Symbol} {Side} {Quantity}, which no bot opened. {ClientOrderId} is {Status}, filled {Filled}.",
                live.Symbol,
                side,
                live.Quantity,
                clientOrderId,
                closed.Status,
                closed.FilledQuantity);
            if (closed.FilledQuantity < live.Quantity)
            {
                throw new DomainException(
                    ErrorCodes.ExchangeUnavailable,
                    $"The close for {live.Symbol} filled {closed.FilledQuantity} of {live.Quantity}. Check it on Binance before closing again.");
            }

            DropLiveOverlay(overlay);
            await _publisher.PublishOverviewAsync(cancellationToken);
            return;
        }

        throw new DomainException(ErrorCodes.ValidationFailed, "This position is not open.");
    }

    /// <summary>The operator's saved Binance account and any other account a live bot uses.</summary>
    private async Task<HashSet<Guid>> LiveAccountIdsAsync(CancellationToken cancellationToken)
    {
        var accounts = new HashSet<Guid>();
        if (_credentials is not null)
        {
            var admin = await _store.GetFirstAdminAsync(cancellationToken);
            if (await _credentials.GetLiveAccountAsync(admin.Id, cancellationToken) is { } saved)
            {
                accounts.Add(saved.Id);
            }
        }

        foreach (var bot in await _store.ListBotsAsync(cancellationToken))
        {
            if (bot.Mode == TradingMode.Live && bot.ExchangeAccountId is { } accountId && accountId != Guid.Empty)
            {
                accounts.Add(accountId);
            }
        }

        return accounts;
    }

    public async Task<FlattenAllReport> FlattenAllAsync(string reason, CancellationToken cancellationToken = default)
    {
        var why = string.IsNullOrWhiteSpace(reason) ? "Flatten all" : reason.Trim();
        var running = await _store.GetRunningBotsAsync(cancellationToken);
        await _store.StopAllRunningBotsAsync(why, cancellationToken);
        await _store.SaveChangesAsync(cancellationToken);
        _logger.LogCritical("Flatten all requested: {Reason}. Stopped {Count} running bots.", why, running.Count);

        var failures = new List<string>();
        var localClosed = 0;
        var accounts = new HashSet<Guid>();
        foreach (var position in await _store.GetOpenPositionsForModeAsync(TradingMode.Live, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bot = position.Bot ?? await _store.GetBotAsync(position.BotId, cancellationToken);
            if (bot is null)
            {
                failures.Add($"{position.Symbol}: bot {position.BotId} was not found.");
                continue;
            }

            if (bot.ExchangeAccountId is { } accountId && accountId != Guid.Empty)
            {
                accounts.Add(accountId);
            }

            try
            {
                await FlattenPositionAsync(bot, position, null, why, cancellationToken);
                localClosed++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failures.Add($"{position.Symbol}: {ex.Message}");
                _logger.LogError(ex, "Flatten all could not close {Symbol} for bot {BotId}", position.Symbol, bot.Id);
            }
        }

        try
        {
            accounts.UnionWith(await LiveAccountIdsAsync(cancellationToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failures.Add($"The list of Binance accounts could not be read: {ex.Message}");
        }

        if (accounts.Count == 0)
        {
            failures.Add("No live Binance account was found, so open positions could not be checked. Check them on Binance.");
        }

        var sent = 0;
        var remaining = new List<string>();
        foreach (var accountId in accounts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var outcome = await SweepAccountAsync(accountId, why, cancellationToken);
            sent += outcome.Sent;
            failures.AddRange(outcome.Failures);
            remaining.AddRange(outcome.Remaining);
        }

        await _store.SaveChangesAsync(cancellationToken);
        await _publisher.PublishOverviewAsync(cancellationToken);
        var report = new FlattenAllReport(running.Count, localClosed, sent, remaining, failures);
        if (report.Flat)
        {
            _logger.LogCritical("Flatten all finished. Binance reports no open position. {Report}", report);
        }
        else
        {
            _logger.LogCritical("Flatten all finished with open exposure or errors. {Report}", report);
        }

        return report;
    }

    private async Task<(int Sent, List<string> Failures, List<string> Remaining)> SweepAccountAsync(
        Guid accountId,
        string why,
        CancellationToken cancellationToken)
    {
        var failures = new List<string>();
        var remaining = new List<string>();
        var sent = 0;
        IExchangeConnector connector;
        IReadOnlyList<ExchangePosition> open;
        try
        {
            connector = _connectors.Create(TradingMode.Live, accountId);
            open = await connector.GetOpenPositionsAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            failures.Add($"Account {accountId}: positions could not be read: {ex.Message}");
            return (sent, failures, remaining);
        }

        var minute = _clock.UtcNow.ToUnixTimeSeconds() / 60;
        foreach (var row in open.Where(row => row.Quantity > 0m))
        {
            try
            {
                await connector.CancelAllOrdersAsync(row.Symbol, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures.Add($"{row.Symbol}: open orders not cancelled: {ex.Message}");
            }

            var clientOrderId = FlattenClientOrderId(accountId, row.Symbol, row.Side, minute);
            try
            {
                await connector.PlaceOrderAsync(
                    new PlaceOrderRequest(
                        clientOrderId,
                        row.Symbol,
                        row.Side == PositionSide.Short ? OrderSide.Buy : OrderSide.Sell,
                        OrderType.Market,
                        row.Quantity,
                        null,
                        null,
                        ReduceOnly: true),
                    cancellationToken);
                sent++;
                _logger.LogCritical(
                    "Flatten all sent reduce-only close {ClientOrderId} for {Symbol} {Side} {Quantity}: {Reason}",
                    clientOrderId,
                    row.Symbol,
                    row.Side,
                    row.Quantity,
                    why);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures.Add($"{row.Symbol}: reduce-only close failed: {ex.Message}");
            }
        }

        try
        {
            foreach (var row in await connector.GetOpenPositionsAsync(cancellationToken))
            {
                if (row.Quantity > 0m)
                {
                    remaining.Add($"{row.Symbol} {row.Side} {row.Quantity}");
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failures.Add($"Account {accountId}: positions could not be re-checked: {ex.Message}");
        }

        return (sent, failures, remaining);
    }

    /// <summary>Same id for the same coin and side within one minute, so a retried sweep can be looked up instead of guessed.</summary>
    public static string FlattenClientOrderId(Guid accountId, string symbol, PositionSide side, long unixMinute)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{accountId:N}|{symbol.ToUpperInvariant()}|{side}"));
        return "FA" + Convert.ToHexString(hash)[..16] + unixMinute.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Same position, same size, same minute: same id. A double click or a retried request cannot send two closes;
    /// Binance rejects the duplicate id and the first order is recovered by lookup.
    /// </summary>
    public static string ManualCloseClientOrderId(Guid positionId, decimal quantity, long unixMinute)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{positionId:N}|{quantity.ToString("0.############################", System.Globalization.CultureInfo.InvariantCulture)}"));
        return "MC" + Convert.ToHexString(hash)[..16] + unixMinute.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Last line of defence when a live position has no working stop and none could be placed or restored.
    /// Returns true when the reduce-only close went out.
    /// </summary>
    private async Task<bool> FlattenUnprotectedAsync(Bot bot, Position position, string why, CancellationToken cancellationToken)
    {
        if (bot.Mode != TradingMode.Live || !_options.FlattenOnProtectionFailure)
        {
            return false;
        }

        if (await CloseInFlightAsync(bot, position, cancellationToken))
        {
            bot.LastError = $"Live {bot.Symbol} has no working stop. A close is already in flight; waiting for Binance to confirm it.";
            return false;
        }

        try
        {
            await FlattenPositionAsync(bot, position, null, "No working stop: " + why, cancellationToken);
            _state.ClearProtectionFailure(position.Id);
            bot.LastError = $"Live {bot.Symbol} had no working stop ({why}). The position was closed with a reduce-only market order.";
            _logger.LogCritical(
                "Live {Symbol} bot {BotId} had no working stop ({Why}). Reduce-only close submitted.",
                bot.Symbol,
                bot.Id,
                why);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            bot.LastError = $"Live {bot.Symbol} has no working stop and the reduce-only close failed: {ex.Message}. Close it on Binance now.";
            _logger.LogCritical(ex, "Live {Symbol} bot {BotId} has no stop and could not be closed.", bot.Symbol, bot.Id);
            return false;
        }
    }

    /// <summary>For positions that already existed: flatten only after several cycles without a stop.</summary>
    private async Task<bool> FlattenAfterRepeatedProtectionFailureAsync(Bot bot, Position position, string why, CancellationToken cancellationToken)
    {
        var failures = _state.RecordProtectionFailure(position.Id);
        if (failures < Math.Max(1, _options.UnprotectedCyclesBeforeFlatten))
        {
            return false;
        }

        return await FlattenUnprotectedAsync(bot, position, $"{why} ({failures} cycles)", cancellationToken);
    }

    /// <summary>Reduce-only market close of one position, after cancelling its protective orders.</summary>
    private async Task FlattenPositionAsync(
        Bot bot,
        Position position,
        LiveOpenPosition? liveOverlay,
        string reason,
        CancellationToken cancellationToken)
    {
        var now = _clock.UtcNow;
        var correlationId = _correlation.GetOrCreate();
        var clientOrderId = ManualCloseClientOrderId(position.Id, position.Quantity, now.ToUnixTimeSeconds() / 60);
        var prior = await _store.GetOrderByClientOrderIdAsync(clientOrderId, cancellationToken);
        if (prior is { Status: OrderStatus.Failed or OrderStatus.Rejected })
        {
            clientOrderId += "R";
            prior = await _store.GetOrderByClientOrderIdAsync(clientOrderId, cancellationToken);
        }

        if (prior is not null || await CloseInFlightAsync(bot, position, cancellationToken))
        {
            throw new DomainException(
                ErrorCodes.ValidationFailed,
                $"A close for {position.Symbol} is already in flight. Waiting for Binance to confirm it before sending another.");
        }

        var lastPrice = position.CurrentPrice > 0m ? position.CurrentPrice : position.AverageEntryPrice;
        try
        {
            var marketPx = await _market.GetLastPriceAsync(position.Symbol, cancellationToken);
            if (marketPx > 0m)
            {
                if (bot.Mode == TradingMode.Live || lastPrice <= 0m || RelativeDrift(marketPx, lastPrice) <= 0.02m)
                {
                    lastPrice = marketPx;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Using marked price to close {Symbol}", position.Symbol);
        }

        _cache.SetTicker(position.Symbol, lastPrice, now);

        var market = await ResolveSymbolFiltersAsync(position.Symbol, null, cancellationToken);
        var quantity = PortfolioRisk.FloorToStep(
            position.Quantity,
            market?.StepSize ?? 0m,
            PortfolioRisk.EffectiveQuantityPrecision(market?.QuantityPrecision ?? 0, market?.StepSize ?? 0m));
        if (quantity <= 0m)
        {
            throw new DomainException(ErrorCodes.InvalidQuantity, "Position size is below the coin step size.");
        }

        var usdt = await _store.GetOrCreateBalanceAsync(
            bot.ExchangeAccountId,
            null,
            "USDT",
            TradingMode.Live,
            0m,
            cancellationToken);
        var baseAsset = await _store.GetOrCreateBalanceAsync(
            bot.ExchangeAccountId,
            null,
            market?.BaseAsset ?? position.Symbol.Replace("USDT", "", StringComparison.OrdinalIgnoreCase),
            TradingMode.Live,
            0m,
            cancellationToken);

        if (bot.Mode == TradingMode.Live)
        {
            try
            {
                await CancelLiveProtectiveOrdersAsync(bot, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Protective cancel failed before manual close of {Symbol}", position.Symbol);
            }
        }

        var closeSide = position.Side == PositionSide.Short ? OrderSide.Buy : OrderSide.Sell;
        await PlaceAndFillAsync(
            bot,
            closeSide,
            quantity,
            clientOrderId,
            correlationId,
            usdt,
            baseAsset,
            position,
            lastPrice,
            0m,
            cancellationToken,
            flatten: true);

        await _store.AddSignalAsync(new Signal
        {
            BotId = bot.Id,
            StrategyId = bot.StrategyVersion.StrategyId,
            StrategyVersionId = bot.StrategyVersionId,
            Symbol = position.Symbol,
            Timeframe = bot.Timeframe,
            SignalType = SignalType.Exit,
            Price = lastPrice,
            Timestamp = now,
            Reason = reason,
            CorrelationId = correlationId
        }, cancellationToken);

        DropLiveOverlay(liveOverlay ?? new LiveOpenPosition(
            position.Symbol,
            position.Side == PositionSide.Short ? "Short" : "Long",
            0m,
            position.AverageEntryPrice,
            lastPrice,
            0m,
            "Futures"));

        await _store.SaveChangesAsync(cancellationToken);
        await _publisher.PublishOverviewAsync(cancellationToken);
    }

    /// <summary>An unresolved live market order on the closing side means Binance has not yet confirmed the previous close.</summary>
    private async Task<bool> CloseInFlightAsync(Bot bot, Position position, CancellationToken cancellationToken)
    {
        if (bot.Mode != TradingMode.Live)
        {
            return false;
        }

        var closingSide = position.Side == PositionSide.Short ? OrderSide.Buy : OrderSide.Sell;
        return (await _store.GetUnresolvedLiveOrdersAsync(cancellationToken)).Any(order =>
            order.BotId == bot.Id
            && order.Side == closingSide
            && order.Type == OrderType.Market
            && string.Equals(order.Symbol, position.Symbol, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Bot and position are null when no bot holds the coin: a desk or the operator opened it.</summary>
    private async Task<(Bot? Bot, Position? Position, LiveOpenPosition? Overlay)> ResolveCloseTargetAsync(
        Guid positionId,
        CancellationToken cancellationToken)
    {
        var position = await _store.GetOpenPositionByIdAsync(positionId, cancellationToken);
        if (position is not null)
        {
            var owned = await _store.GetBotAsync(position.BotId, cancellationToken)
                ?? throw new DomainException(ErrorCodes.BotNotFound, "Bot for this position was not found.");
            return (owned, position, null);
        }

        var overlay = _live.Current.OpenPositions.FirstOrDefault(row =>
            StableGuid($"pos:{row.Venue}:{row.Symbol}:{row.Side}") == positionId);
        if (overlay is null)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "This position is not open.");
        }

        var overlaySide = overlay.Side is "Short" or "Sell" ? PositionSide.Short : PositionSide.Long;
        var liveBook = await _store.GetOpenPositionsForModeAsync(TradingMode.Live, cancellationToken);
        var existing = liveBook
            .Where(row =>
                string.Equals(row.Symbol, overlay.Symbol, StringComparison.OrdinalIgnoreCase) &&
                row.Side == overlaySide)
            .ToList();
        if (existing.Count > 0)
        {
            var owned = IsolatedOccupancy.IsolatedOwner(existing);
            var ownedBot = await _store.GetBotAsync(owned.BotId, cancellationToken)
                ?? throw new DomainException(ErrorCodes.BotNotFound, "Bot for this position was not found.");
            return (ownedBot, owned, overlay);
        }

        return (null, null, overlay);
    }

    private void DropLiveOverlay(LiveOpenPosition overlay)
    {
        var current = _live.Current;
        current.OpenPositions = current.OpenPositions
            .Where(row =>
                !(string.Equals(row.Symbol, overlay.Symbol, StringComparison.OrdinalIgnoreCase) &&
                  string.Equals(row.Side, overlay.Side, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        current.UpdatedAt = null;
        _live.Set(current);
    }

    private static Guid StableGuid(string seed)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        return new Guid(hash.AsSpan(0, 16));
    }

}
