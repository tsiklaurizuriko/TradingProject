using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Abstractions.MarketData;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Positions;
using TradingPlatform.Domain.Risk;
using TradingPlatform.Domain.Trading;
using TradingPlatform.News;
using TradingPlatform.Risk;
using TradingPlatform.Trading;

using TradingPlatform.Bots;

namespace TradingPlatform.Bots;

public sealed partial class FundingTakeWorker
{
    private async Task ArmAsync(
        IServiceProvider services,
        IExchangeConnector connector,
        IPublicMarketDataClient market,
        LiveAccountSnapshot account,
        TradingOptions trading,
        RankedUsdtSpotSymbol filter,
        FundingTakeDecision decision,
        FundingTakeCheckRow check,
        FundingTakeOptions options,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var fundingAt = decision.FundingAt!.Value;
        var store = services.GetRequiredService<ITradingStore>();
        var source = await store.GetNewsRiskAsync(cancellationToken);
        var (equity, available, equityBlock) = NewsTradeAdapter.LiveEquity(account, now, TimeSpan.FromMinutes(2));
        if (equityBlock is not null)
        {
            check.OrderState = "Rejected";
            check.Reason = equityBlock;
            return;
        }

        // The flip order opens the opposite side while the receiving side's margin is being released, so twice the margin must be free.
        if (available < options.EntryMarginUsdt * 2m * 1.02m)
        {
            check.OrderState = "Rejected";
            check.Reason = "Available balance is under twice the " + options.EntryMarginUsdt.ToString("0.##", CultureInfo.InvariantCulture) + " USDT entry. No order.";
            return;
        }

        int openCount;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            openCount = _book.Tickets.Count(ticket => !ticket.Closed);
        }
        finally
        {
            _gate.Release();
        }

        var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var openLoss = Math.Min(0m, account.OpenPositions.Sum(position => position.UnrealizedPnL));
        var dailyPnl = await store.SumClosedPnLSinceForModeAsync(TradingMode.Live, dayStart, cancellationToken) + openLoss;
        var weeklyPnl = await store.SumClosedPnLSinceForModeAsync(TradingMode.Live, BotEngine.WeekStart(now), cancellationToken) + openLoss;
        var streak = await store.GetLossStreakForModeAsync(TradingMode.Live, cancellationToken);
        var admin = await store.GetFirstAdminAsync(cancellationToken);
        var liveAccount = await services.GetRequiredService<IExchangeCredentialStore>().GetLiveAccountAsync(admin.Id, cancellationToken);
        decimal? drawdown = null;
        if (liveAccount is not null)
        {
            var (peak, lastPointAt) = await store.GetEquityPeakAsync(liveAccount.Id, TradingMode.Live, now.AddDays(-Math.Max(1, trading.EquityPeakLookbackDays)), cancellationToken);
            drawdown = BotEngine.DrawdownPercent(peak, lastPointAt, account.FuturesEquity, now);
        }

        var exchangeCap = await connector.GetMaxIsolatedLeverageAsync(decision.Symbol, cancellationToken);
        var leverage = Math.Max(1m, options.Leverage);
        if (exchangeCap > 0)
        {
            leverage = Math.Min(leverage, exchangeCap);
        }

        var side = decision.Signal == FundingTakeSignals.Short ? PositionSide.Short : PositionSide.Long;
        var stopPercent = Math.Max(0.1m, options.ShortStopPercent);

        // Risk per trade is set to the planned stop loss of the full margin, so the entry is sized by margin, not shrunk by the percent budget.
        var plannedLoss = options.EntryMarginUsdt * leverage * stopPercent / 100m;
        var riskPercent = Math.Ceiling(plannedLoss / available * 100m * 1.02m * 100m) / 100m;
        if (riskPercent > 100m)
        {
            check.OrderState = "Rejected";
            check.Reason = "The planned loss is larger than the available balance. No order.";
            return;
        }

        var profile = Copy(source, options, leverage, stopPercent, riskPercent);
        var snapshot = new RiskSnapshot
        {
            Equity = equity,
            AvailableBalance = available,
            Symbol = decision.Symbol,
            Price = decision.MarkPrice,
            Side = side,
            AccountDailyPnL = dailyPnl,
            AccountWeeklyPnL = weeklyPnl,
            DrawdownPercent = drawdown,
            SymbolAlreadyOpen = false,
            OpenPositionCount = openCount,
            ConsecutiveLosses = streak.ConsecutiveLosses,
            LastLossAt = streak.LastLossAt,
            MarketDataAgeMs = 0,
            Sizing = new RiskSizingHints
            {
                StepSize = filter.StepSize,
                MinQuantity = filter.MinQuantity,
                MinNotional = filter.MinNotional,
                QuantityPrecision = filter.QuantityPrecision,
                MaxMarginUsdt = options.EntryMarginUsdt,
                ExchangeMaxLeverage = exchangeCap,
                TakerFeePercent = await connector.GetTakerFeePercentAsync(decision.Symbol, cancellationToken) ?? RiskEngine.DefaultTakerFeePercent,
                SlippagePercent = RiskEngine.DefaultSlippagePercent
            }
        };

        var risk = services.GetRequiredService<IRiskEngine>();
        var clientId = FundingTake.ClientOrderId(decision.Symbol, fundingAt);
        var handoff = NewsTradeAdapter.Handoff(
            decision.Signal,
            decision.MarkPrice,
            filter.TickSize,
            profile,
            snapshot,
            risk,
            now,
            true,
            true,
            clientId);
        if (handoff.RiskDecision == "Approved")
        {
            var block = RiskLiveGuard.Reject(
                TradingMode.Live,
                profile,
                new LiveRiskFacts(
                    equity,
                    0m,
                    openCount,
                    0,
                    dailyPnl,
                    profile.RiskPerTradePercent,
                    handoff.Leverage,
                    profile.StopLossPercent,
                    handoff.Quantity,
                    handoff.Notional,
                    filter.MinQuantity,
                    filter.MinNotional,
                    available,
                    handoff.Margin,
                    trading.KillSwitchEnabled,
                    streak.ConsecutiveLosses,
                    streak.LastLossAt,
                    now,
                    profile.MaxDrawdownPercent <= 0m || drawdown is not null,
                    weeklyPnl,
                    drawdown));
            if (block is not null)
            {
                handoff = NewsTradeAdapter.Rejected(decision.Signal, block);
            }
        }

        if (handoff.RiskDecision != "Approved" || handoff.Request is null || handoff.Quantity <= 0m)
        {
            check.OrderState = "Rejected";
            check.Reason = handoff.RiskReason;
            _logger.LogInformation("FundingTake {Symbol} rejected. {Reason}", decision.Symbol, handoff.RiskReason);
            return;
        }

        await connector.PrepareSymbolRiskAsync(decision.Symbol, MarginMode.Isolated, (int)Math.Max(1m, Math.Floor(handoff.Leverage)), cancellationToken);

        if (!ClockFresh() && !await SyncClockAsync(market, cancellationToken))
        {
            check.OrderState = "Rejected";
            check.Reason = "The Binance clock could not be read, so the entry second cannot be timed. No order.";
            return;
        }

        if (ServerNow() > FundingTake.EntryAt(fundingAt, options).AddSeconds(-1))
        {
            check.OrderState = "Rejected";
            check.Reason = "Preparing took too long. The entry second has passed. No order.";
            return;
        }

        var ticket = new FundingTicket
        {
            Symbol = decision.Symbol.ToUpperInvariant(),
            Side = side == PositionSide.Short ? "Short" : "Long",
            Phase = FundingTakePhases.Armed,
            Quantity = handoff.Quantity,
            Entry = decision.MarkPrice,
            FundingRate = decision.Rate,
            FundingAt = fundingAt,
            ArmedAt = ServerNow(),
            ClientOrderId = clientId,
            Leverage = handoff.Leverage,
            TickSize = filter.TickSize
        };

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_book.Tickets.Any(item => item.Symbol.Equals(ticket.Symbol, StringComparison.OrdinalIgnoreCase) && (!item.Closed || item.FundingAt == fundingAt))
                || _book.Tickets.Count(item => !item.Closed) >= Math.Max(1, options.MaxOpen))
            {
                check.Reason = "Another Funding Take trade took this slot. No order.";
                return;
            }

            _book.Tickets.Add(ticket);
            await SaveLockedAsync();
        }
        finally
        {
            _gate.Release();
        }

        Launch(ticket);
        check.OrderState = "Armed";
        check.Quantity = ticket.Quantity;
        check.Reason = decision.Reason + " "
            + handoff.Leverage.ToString("0", CultureInfo.InvariantCulture) + "x. Entry at "
            + FundingTake.EntryAt(fundingAt, options).ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " UTC (Binance time).";
        _logger.LogInformation(
            "FundingTake {Symbol} armed: {Side} {Quantity} at {EntryAt:HH:mm:ss.fff}, flip at {FlipAt:HH:mm:ss.fff}. Funding {Rate}.",
            ticket.Symbol,
            ticket.Side,
            ticket.Quantity,
            FundingTake.EntryAt(fundingAt, options),
            FundingTake.FlipAt(fundingAt, options),
            decision.Rate);
    }

    private async Task<bool> EnterAsync(
        IServiceProvider services,
        IExchangeConnector connector,
        FundingTicket ticket,
        EventRun run,
        FundingTakeOptions options,
        CancellationToken cancellationToken)
    {
        if (ticket.EntrySent)
        {
            await AdoptEntryAsync(connector, ticket, null, ticket.EntrySentAt ?? FundingTake.EntryAt(ticket.FundingAt, options), cancellationToken);
            return !ticket.Closed;
        }

        var entryAt = FundingTake.EntryAt(ticket.FundingAt, options);

        // Warms the signed connection, the key read and the request clock, and confirms the coin is still flat.
        await WaitUntilAsync(entryAt.AddSeconds(-2), cancellationToken);
        using var coin = await DeskEntryGate.HoldAsync(ticket.Symbol, cancellationToken);
        if (await DeskEntryGate.BusyAsync(connector, ticket.Symbol, cancellationToken) is { } busy)
        {
            await SkipAsync(ticket, busy);
            return false;
        }

        await WaitUntilAsync(entryAt.AddSeconds(-1), cancellationToken);
        var blocked = run.CancelReason;
        if (blocked is null && (!(_options.CurrentValue?.Enabled ?? false)
            || !await DeskRunSwitch.IsOnAsync(services.GetRequiredService<ITradingStore>(), DeskRunSwitch.FundingKey, cancellationToken)))
        {
            blocked = "Funding Take was switched off before the entry.";
        }

        if (blocked is null)
        {
            var trading = services.GetRequiredService<IOptions<TradingOptions>>().Value;
            var reconciliation = services.GetRequiredService<ReconciliationState>();
            blocked = LiveEntryGate.Block(EntryFacts(trading, reconciliation));
        }

        if (blocked is not null)
        {
            await SkipAsync(ticket, blocked);
            return false;
        }

        await MutateAsync(() => ticket.EntrySent = true);
        await WaitUntilAsync(entryAt, cancellationToken);
        if (run.CancelReason is { } late)
        {
            // No order went out, so a position that shows up now is not this ticket.
            await SkipAsync(ticket, late);
            return false;
        }

        var sentAt = ServerNow();
        if (sentAt > FundingTake.LatestEntryAt(ticket.FundingAt, options))
        {
            await SkipAsync(ticket, "The entry second was missed.");
            return false;
        }

        var sending = SendAsync(
            connector,
            new PlaceOrderRequest(
                ticket.ClientOrderId + FundingTake.EntrySuffix,
                ticket.Symbol,
                FundingTake.IsLong(ticket.Side) ? OrderSide.Buy : OrderSide.Sell,
                OrderType.Market,
                ticket.Quantity,
                null,
                TimeSpan.FromSeconds(5)),
            cancellationToken);
        await MutateAsync(() => ticket.EntrySentAt = sentAt);

        // The connector re-reads fills for seconds after a market order. The flip cannot wait for that, so after
        // this deadline the fill is read from the order lookup or the position instead.
        var deadline = FundingTake.FlipAt(ticket.FundingAt, options).AddSeconds(-2) - ServerNow();
        if (deadline > TimeSpan.Zero)
        {
            await Task.WhenAny(sending, Task.Delay(deadline, cancellationToken));
        }

        var order = sending.IsCompletedSuccessfully ? sending.Result : null;
        await AdoptEntryAsync(connector, ticket, order, sentAt, cancellationToken);
        return !ticket.Closed;
    }

    /// <summary>
    /// Settles what the entry order did. The order result is used when it came back; otherwise Binance is asked by
    /// client id and then by position, so a sent order is never forgotten. The ticket stays open until Binance answers.
    /// </summary>
    private async Task AdoptEntryAsync(
        IExchangeConnector connector,
        FundingTicket ticket,
        ExchangeOrder? order,
        DateTimeOffset sentAt,
        CancellationToken cancellationToken)
    {
        OrderLookup? lookup = null;
        if (order is null || order.FilledQuantity <= 0m)
        {
            lookup = await LookupAsync(connector, ticket.ClientOrderId + FundingTake.EntrySuffix, ticket.Symbol, cancellationToken);
            if (lookup?.Order is { FilledQuantity: > 0m } found)
            {
                order = found;
            }
        }

        var fullyFilled = order is not null && order.FilledQuantity >= ticket.Quantity && ticket.Quantity > 0m;
        var (read, position) = fullyFilled
            ? (false, null)
            : await ReadPositionAsync(connector, ticket.Symbol, 3, cancellationToken);
        var filled = order?.FilledQuantity ?? 0m;

        // Binance needs a moment to list a new order. Until then "no such order" does not prove it will not fill.
        var ended = lookup is { Kind: OrderLookupKind.ConfirmedAbsent }
            || lookup?.Order?.Status is OrderStatus.Cancelled or OrderStatus.Rejected or OrderStatus.Expired or OrderStatus.Failed;
        var settled = ended && ServerNow() - sentAt > EntrySettle;
        if (filled <= 0m && !settled && read && position is not null
            && ExternalBook.DeskOwnsPosition(Signal(ticket.Side), ticket.Quantity, LiveSide(position), position.Quantity))
        {
            filled = position.Quantity;
        }

        if (filled <= 0m)
        {
            if (!settled)
            {
                _logger.LogWarning("FundingTake {Symbol} entry state is not known yet. It is checked again.", ticket.Symbol);
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
                return;
            }

            await SkipAsync(ticket, "The entry order was not filled.");
            return;
        }

        var price = order?.AverageFillPrice is > 0m ? order.AverageFillPrice.Value : position?.EntryPrice ?? 0m;
        var quantity = read && position is not null
            && ExternalBook.DeskOwnsPosition(Signal(ticket.Side), ticket.Quantity, LiveSide(position), position.Quantity)
                ? position.Quantity
                : filled;
        var filledAt = order?.ExchangeTimestamp ?? sentAt;
        await MutateAsync(() =>
        {
            ticket.Phase = FundingTakePhases.Receive;
            ticket.Quantity = quantity;
            if (price > 0m)
            {
                ticket.Entry = price;
            }

            ticket.EnteredAt = filledAt;
            ticket.FundingMissed = filledAt >= ticket.FundingAt;
        });
        _logger.LogInformation(
            "FundingTake {Symbol} {Side} {Quantity} filled at {Price}. Sent {Sent:+0.000;-0.000}s, filled {Filled:+0.000;-0.000}s from settlement.",
            ticket.Symbol,
            ticket.Side,
            quantity,
            price,
            (sentAt - ticket.FundingAt).TotalSeconds,
            (filledAt - ticket.FundingAt).TotalSeconds);
    }

    private async Task FlipAsync(IExchangeConnector connector, FundingTicket ticket, FundingTakeOptions options, CancellationToken cancellationToken)
    {
        var receive = FundingTake.IsLong(ticket.Side) ? PositionSide.Long : PositionSide.Short;
        ExchangeOrder? order = null;
        if (!ticket.FlipSent)
        {
            var flipAt = FundingTake.FlipAt(ticket.FundingAt, options);
            await WaitUntilAsync(flipAt.AddSeconds(-1.5), cancellationToken);
            var (read, position) = await ReadPositionAsync(connector, ticket.Symbol, 1, cancellationToken);
            if (read && position is null)
            {
                await MarkClosedAsync(ticket, "The position was already closed before the flip (stop, liquidation or manual close).");
                return;
            }

            if (read && position!.Side != receive)
            {
                await CloseAsync(connector, ticket, "The position was on the wrong side before the flip, so it was closed.", cancellationToken);
                return;
            }

            if (read && position!.Quantity != ticket.Quantity)
            {
                var actual = position.Quantity;
                await MutateAsync(() => ticket.Quantity = actual);
            }

            await MutateAsync(() => ticket.FlipSent = true);
            await WaitUntilAsync(flipAt, cancellationToken);
            var sentAt = ServerNow();
            if (sentAt > FundingTake.LatestFlipAt(ticket.FundingAt, options))
            {
                await CloseAsync(connector, ticket, "The flip second was missed, so the position was closed at the market.", cancellationToken);
                return;
            }

            var sending = SendAsync(
                connector,
                new PlaceOrderRequest(
                    ticket.ClientOrderId + FundingTake.FlipSuffix,
                    ticket.Symbol,
                    receive == PositionSide.Long ? OrderSide.Sell : OrderSide.Buy,
                    OrderType.Market,
                    ticket.Quantity * 2m,
                    null,
                    TimeSpan.FromSeconds(5)),
                cancellationToken);
            await MutateAsync(() => ticket.FlipSentAt = sentAt);
            await Task.WhenAny(sending, Task.Delay(TimeSpan.FromSeconds(3), cancellationToken));
            order = sending.IsCompletedSuccessfully ? sending.Result : null;
            _logger.LogInformation(
                "FundingTake {Symbol} flip sent {Sent:+0.000;-0.000}s from settlement. Filled {Filled} of {Quantity}.",
                ticket.Symbol,
                (sentAt - ticket.FundingAt).TotalSeconds,
                order?.FilledQuantity,
                ticket.Quantity * 2m);
        }

        await SettleFlipAsync(connector, ticket, order, options, cancellationToken);
    }

    /// <summary>The position on Binance decides what the flip did; the order result is only a fallback.</summary>
    private async Task SettleFlipAsync(
        IExchangeConnector connector,
        FundingTicket ticket,
        ExchangeOrder? order,
        FundingTakeOptions options,
        CancellationToken cancellationToken)
    {
        var receive = FundingTake.IsLong(ticket.Side) ? PositionSide.Long : PositionSide.Short;
        var (read, position) = await ReadPositionAsync(connector, ticket.Symbol, 5, cancellationToken);
        if (!read)
        {
            if (order is null)
            {
                order = (await LookupAsync(connector, ticket.ClientOrderId + FundingTake.FlipSuffix, ticket.Symbol, cancellationToken))?.Order;
            }

            if (order is null)
            {
                _logger.LogWarning("FundingTake {Symbol} flip result is unknown. Checking again.", ticket.Symbol);
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                return;
            }

            var (receiveLeft, oppositeOpen) = FundingTake.AfterFlip(ticket.Quantity, order.FilledQuantity);
            position = receiveLeft > 0m
                ? new ExchangePosition(ticket.Symbol, receive, receiveLeft, ticket.Entry, 0m)
                : oppositeOpen > 0m
                    ? new ExchangePosition(ticket.Symbol, receive == PositionSide.Long ? PositionSide.Short : PositionSide.Long, oppositeOpen, order.AverageFillPrice ?? 0m, 0m)
                    : null;
        }

        if (position is null)
        {
            await MarkClosedAsync(ticket, "The flip only closed the funding side; no opposite side opened.");
            return;
        }

        if (position.Side == receive)
        {
            await CloseAsync(connector, ticket, "The flip did not fill, so the funding side was closed at the market.", cancellationToken);
            return;
        }

        var entry = position.EntryPrice > 0m ? position.EntryPrice : order?.AverageFillPrice ?? 0m;
        var openedAt = order?.ExchangeTimestamp ?? ticket.FlipSentAt ?? ServerNow();
        await MutateAsync(() =>
        {
            ticket.Phase = FundingTakePhases.Opposite;
            ticket.OppositeQuantity = position.Quantity;
            ticket.OppositeEntry = entry;
            ticket.OppositeOpenedAt = openedAt;
        });
        _logger.LogInformation(
            "FundingTake {Symbol} flipped to {Side} {Quantity} at {Entry}, {At:+0.000;-0.000}s from settlement.",
            ticket.Symbol,
            position.Side,
            position.Quantity,
            entry,
            (openedAt - ticket.FundingAt).TotalSeconds);
        await PlaceStopAsync(connector, ticket, options, cancellationToken);
    }

}
