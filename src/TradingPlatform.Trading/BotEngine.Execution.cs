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
using OrderStateMachine = TradingPlatform.Execution.OrderStateMachine;

namespace TradingPlatform.Trading;

public sealed partial class BotEngine
{
    private async Task PlaceAndFillAsync(
        Bot bot,
        OrderSide side,
        decimal quantity,
        string clientOrderId,
        string correlationId,
        Balance usdt,
        Balance baseAsset,
        Position? position,
        decimal lastPrice,
        decimal stopLossPercent,
        CancellationToken cancellationToken,
        bool flatten = false,
        RiskPlan? plan = null)
    {
        var connector = _connectors.Create(bot.Mode, bot.ExchangeAccountId);
        var orderSymbol = flatten && position is not null ? position.Symbol : bot.Symbol;
        var market = await ResolveSymbolFiltersAsync(orderSymbol, null, cancellationToken);
        quantity = PortfolioRisk.FloorToStep(
            quantity,
            market?.StepSize ?? 0m,
            PortfolioRisk.EffectiveQuantityPrecision(market?.QuantityPrecision ?? 0, market?.StepSize ?? 0m));
        if (quantity <= 0m)
        {
            throw new DomainException(ErrorCodes.InvalidQuantity, "Order size is below the coin step size.");
        }

        var order = new Order
        {
            BotId = bot.Id,
            ExchangeAccountId = bot.ExchangeAccountId,
            StrategyId = bot.StrategyVersion.StrategyId,
            StrategyVersionId = bot.StrategyVersionId,
            Symbol = orderSymbol,
            Side = side,
            Type = OrderType.Market,
            Status = OrderStatus.New,
            Quantity = quantity,
            RemainingQuantity = quantity,
            ClientOrderId = clientOrderId,
            IdempotencyKey = clientOrderId,
            Mode = bot.Mode,
            CorrelationId = correlationId
        };
        if (bot.Mode != TradingMode.Live)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "Only a live bot can submit an order.");
        }

        var source = "binance-live";
        Record(order, OrderStatus.Submitting, source);
        order.SubmittedAt = _clock.UtcNow;
        await _store.AddOrderAsync(order, cancellationToken);
        await _store.SaveChangesAsync(cancellationToken);

        ExchangeOrder? fill = null;
        try
        {
            fill = await connector.PlaceOrderAsync(
                new PlaceOrderRequest(
                    clientOrderId,
                    orderSymbol,
                    side,
                    OrderType.Market,
                    quantity,
                    null,
                    TimeSpan.FromSeconds(5),
                    flatten),
                cancellationToken);
        }
        catch (Exception ex)
        {
            OrderLookup lookup;
            try
            {
                lookup = await connector.GetOrderAsync(clientOrderId, null, orderSymbol, cancellationToken);
            }
            catch (Exception lookupEx)
            {
                lookup = OrderLookup.Unavailable(lookupEx.Message);
                _logger.LogError(
                    lookupEx,
                    "Order lookup failed after an ambiguous submit. ClientOrderId {ClientOrderId} CorrelationId {CorrelationId}. The order was not sent again.",
                    clientOrderId,
                    correlationId);
            }

            var decision = OrderRecovery.Decide(lookup);
            _logger.LogWarning(
                "Order recovery {Kind} for {ClientOrderId} CorrelationId {CorrelationId}: {Reason}",
                decision.Kind,
                clientOrderId,
                correlationId,
                decision.Reason);
            if (decision.Kind != RecoveryKind.Confirmed || decision.Order is null)
            {
                var absent = decision.Kind == RecoveryKind.ConfirmedAbsent
                    && OrderRecovery.AbsentIsFinal(order.SubmittedAt ?? _clock.UtcNow, _clock.UtcNow, ex);
                Record(order, absent ? OrderStatus.Failed : OrderStatus.Uncertain, source);
                order.RejectReason = decision.Reason + " " + ex.Message;
                order.UpdatedAt = _clock.UtcNow;
                await _store.SaveChangesAsync(cancellationToken);
                if (!absent)
                {
                    bot.LastError = decision.Reason;
                    _reconciliation.Fail(decision.Reason, _clock.UtcNow);
                    return;
                }

                throw;
            }

            fill = decision.Order;
        }

        if (fill is null)
        {
            Record(order, OrderStatus.Uncertain, source);
            order.RejectReason = "The exchange response was empty. The order was not sent again.";
            await _store.SaveChangesAsync(cancellationToken);
            bot.LastError = order.RejectReason;
            return;
        }

        var confirmed = fill;
        var application = FillAccounting.Apply(
            new BookedFill(order.FilledQuantity, order.AverageFillPrice, 0m),
            quantity,
            ReportOf(confirmed));
        Record(order, application.Status, source);
        order.FilledQuantity = application.FilledQuantity;
        order.RemainingQuantity = application.RemainingQuantity;
        order.ExchangeOrderId = confirmed.ExchangeOrderId;
        order.ExchangeTimestamp = confirmed.ExchangeTimestamp;
        order.RejectReason = application.Uncertain ? application.Reason : order.RejectReason;
        if (application.NewFill is null)
        {
            await _store.SaveChangesAsync(cancellationToken);
            bot.LastError = application.Reason;
            if (application.Uncertain || application.Status is OrderStatus.Rejected or OrderStatus.Failed or OrderStatus.Expired or OrderStatus.Cancelled)
            {
                if (application.Status is not OrderStatus.Cancelled)
                {
                    throw new DomainException(
                        application.Uncertain ? ErrorCodes.ReconciliationRequired : ErrorCodes.OrderRejected,
                        application.Reason);
                }
            }

            return;
        }

        quantity = application.NewFill.Quantity;
        var fillPrice = application.NewFill.Price;
        order.Price = fillPrice;
        order.AverageFillPrice = application.AverageFillPrice ?? fillPrice;

        if (!flatten && fillPrice <= 0m)
        {
            await _store.SaveChangesAsync(cancellationToken);
            bot.LastError =
                "Live fill has no usable price. Automatic close is disabled; waiting for Binance reconciliation before attaching SL/TP.";
            _logger.LogCritical(
                "Live fill has no usable price for bot {BotId} {Symbol}. The project will not auto-close it; Binance reconciliation must recover and protect it.",
                bot.Id,
                bot.Symbol);
            return;
        }
        var notional = fillPrice * quantity;
        var feeKnown = application.NewFill.FeeKnown && !string.IsNullOrWhiteSpace(confirmed.FeeAsset);
        var fee = feeKnown ? application.NewFill.Fee : 0m;
        await _store.AddExecutionAsync(new ExecutionFill
        {
            OrderId = order.Id,
            Order = order,
            ExchangeTradeId = "local-fill:" + order.ClientOrderId + ":" + application.FilledQuantity.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Price = fillPrice,
            Quantity = quantity,
            Fee = fee,
            FeeAsset = feeKnown ? confirmed.FeeAsset! : "",
            FeeStatus = feeKnown ? FeeKnowledge.Known : FeeKnowledge.Unknown,
            IsMaker = false,
            ExchangeTimestamp = confirmed.ExchangeTimestamp ?? _clock.UtcNow,
            CorrelationId = correlationId
        }, cancellationToken);

        if (flatten && position is not null)
        {
            await CloseFilledPositionAsync(
                bot,
                position,
                order,
                quantity,
                fillPrice,
                notional,
                fee,
                usdt,
                baseAsset,
                correlationId,
                feeKnown,
                confirmed.FeeAsset,
                cancellationToken);
            await _store.SaveChangesAsync(cancellationToken);
            return;
        }

        if (!flatten)
        {
            var openedSide = side == OrderSide.Sell ? PositionSide.Short : PositionSide.Long;
            var openedMargin = 0m;
            var leverage = plan?.Leverage ?? Math.Max(1m, bot.RiskProfile.MaxLeverage);
            var slPercent = plan?.StopLossPercent ?? stopLossPercent;
            var tpPercent = plan?.TakeProfitPercent ?? 0m;
            openedMargin = plan?.IsolatedMargin ?? PortfolioRisk.IsolatedMargin(notional, leverage);

            decimal slPrice;
            decimal tpPrice;
            try
            {
                (slPrice, tpPrice) = LiveProtectivePrices.FromEntry(
                    fillPrice,
                    slPercent,
                    tpPercent,
                    market?.TickSize ?? 0m,
                    openedSide);
                tpPrice = ProtectiveRatchet.OpeningTake(
                    TemplateKey(bot),
                    openedSide,
                    fillPrice,
                    slPrice,
                    tpPrice,
                    fillPrice,
                    market?.TickSize ?? 0m);
                if (fillPrice > 0m && tpPrice > 0m)
                {
                    tpPercent = Math.Abs(tpPrice - fillPrice) / fillPrice * 100m;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Could not compute Isolated SL/TP from fill {Fill} R {Stop}%/{Take}% tick {Tick} for {Symbol}",
                    fillPrice,
                    slPercent,
                    tpPercent,
                    market?.TickSize ?? 0m,
                    bot.Symbol);
                slPrice = 0m;
                tpPrice = 0m;
            }
            var opened = new Position
            {
                BotId = bot.Id,
                Symbol = bot.Symbol,
                Side = openedSide,
                Quantity = quantity,
                AverageEntryPrice = fillPrice,
                CurrentPrice = fillPrice,
                UnrealizedPnL = 0m,
                Fees = fee,
                StopLossPercent = slPercent,
                TakeProfitPercent = tpPercent,
                InitialRiskUsdt = plan is { ActualRiskAmount: > 0m }
                    ? plan.ActualRiskAmount
                    : quantity * fillPrice * (slPercent / 100m),
                MarginUsdt = openedMargin,
                AvailableBalanceAtEntry = plan?.AvailableBalance ?? 0m,
                RiskPerTradePercent = plan?.RiskPerTradePercent ?? 0m,
                StopLossPrice = slPrice,
                TakeProfitPrice = tpPrice,
                NotionalUsdt = notional,
                Leverage = leverage,
                EquityAtEntry = usdt.Free + usdt.Locked,
                LiquidationPrice = plan?.LiquidationPrice ?? 0m,
                EstimatedEntryFee = plan?.EstimatedEntryFee ?? fee,
                EstimatedExitFee = plan?.EstimatedExitFee ?? 0m,
                EstimatedSlippage = plan?.EstimatedSlippage ?? 0m,
                EstimatedTotalRisk = plan?.EstimatedTotalRisk ?? 0m,
                OpenedAt = _clock.UtcNow
            };
            opened.Events.Add(new PositionEvent
            {
                EventType = "OPEN",
                Quantity = quantity,
                Price = fillPrice,
                CorrelationId = correlationId
            });
            await _store.AddPositionAsync(opened, cancellationToken);
            await _store.AddTradeAsync(new Trade
            {
                BotId = bot.Id,
                StrategyId = bot.StrategyVersion.StrategyId,
                StrategyVersionId = bot.StrategyVersionId,
                EntryOrderId = order.Id,
                Symbol = bot.Symbol,
                Side = side,
                Quantity = quantity,
                EntryPrice = fillPrice,
                Fees = fee,
                FeeStatus = feeKnown ? FeeKnowledge.Known : FeeKnowledge.Unknown,
                FeeAsset = feeKnown ? confirmed.FeeAsset : null,
                OpenedAt = _clock.UtcNow,
                CorrelationId = correlationId,
                HypothesisId = NearMissHypothesis(bot),
                StrategyFamily = NearMissFamily(bot),
                SignalAt = opened.OpenedAt
            }, cancellationToken);
            await _store.SaveChangesAsync(cancellationToken);

            if (bot.Mode == TradingMode.Live)
            {
                var closeSide = openedSide == PositionSide.Short ? OrderSide.Buy : OrderSide.Sell;
                var stops = await AttachLiveProtectiveStopsAsync(
                    bot,
                    connector,
                    slPrice,
                    tpPrice,
                    openedSide,
                    cancellationToken);
                await PersistProtectiveOrdersAsync(
                    bot,
                    closeSide,
                    slPrice,
                    tpPrice,
                    quantity,
                    correlationId,
                    stops,
                    cancellationToken);
                await _store.SaveChangesAsync(cancellationToken);
                if (!stops.HasWorkingStop)
                {
                    _logger.LogCritical(
                        "Binance STOP_MARKET failed after live fill for bot {BotId} {Symbol} trigger {Stop}: {Error}.",
                        bot.Id,
                        bot.Symbol,
                        slPrice,
                        stops.StopError);
                    if (!await FlattenUnprotectedAsync(bot, opened, $"stop {slPrice} after entry fill failed: {stops.StopError}", cancellationToken)
                        && !_options.FlattenOnProtectionFailure)
                    {
                        bot.LastError =
                            $"Live {(openedSide == PositionSide.Short ? "sell" : "buy")} filled at {fillPrice}. STOP trigger {slPrice} failed. Automatic close is off; protection will be retried. {stops.StopError}";
                    }

                    return;
                }

                bot.LastError = stops.TakePlaced
                    ? $"Live {(openedSide == PositionSide.Short ? "short" : "buy")} filled at {fillPrice}. Isolated SL {slPrice} / TP {tpPrice} placed."
                    : $"Live {(openedSide == PositionSide.Short ? "short" : "buy")} filled at {fillPrice}. Isolated SL {slPrice} placed. TP {tpPrice} failed: {stops.TakeError}";
            }
            return;
        }

        if (position is not null)
        {
            await CloseFilledPositionAsync(
                bot,
                position,
                order,
                quantity,
                fillPrice,
                notional,
                fee,
                usdt,
                baseAsset,
                correlationId,
                feeKnown,
                confirmed.FeeAsset,
                cancellationToken);
        }

        await _store.SaveChangesAsync(cancellationToken);
    }

    private async Task CloseFilledPositionAsync(
        Bot bot,
        Position position,
        Order order,
        decimal quantity,
        decimal fillPrice,
        decimal notional,
        decimal fee,
        Balance usdt,
        Balance baseAsset,
        string correlationId,
        bool feeKnown,
        string? feeAsset,
        CancellationToken cancellationToken)
    {
        var commission = feeKnown && !string.IsNullOrWhiteSpace(feeAsset)
            ? FeeBook.Known(fee, feeAsset)
            : FeeBook.Unknown();
        if (!feeKnown)
        {
            fee = 0m;
        }

        var usdtFee = TradePnl.UsdtFee(commission) ?? 0m;
        var booking = PositionFillBook.Exit(
            position.Side,
            position.Quantity,
            position.AverageEntryPrice,
            quantity,
            fillPrice,
            0m);
        var direction = position.Side == PositionSide.Short ? -1m : 1m;
        var pnl = booking.RealizedPnl;
        if (!booking.Closed)
        {
            position.Quantity = booking.RemainingQuantity;
            position.CurrentPrice = fillPrice;
            position.RealizedPnL += pnl;
            if (feeKnown)
            {
                position.Fees += fee;
            }
            position.Events.Add(new PositionEvent
            {
                EventType = booking.EventType,
                Quantity = quantity,
                Price = fillPrice,
                RealizedPnLDelta = pnl,
                CorrelationId = correlationId
            });
            var partialTrade = await _store.GetOpenTradeAsync(bot.Id, cancellationToken);
            if (partialTrade is not null
                && string.Equals(partialTrade.Symbol, position.Symbol, StringComparison.OrdinalIgnoreCase))
            {
                partialTrade.PnL += pnl;
                TradeFee.Apply(partialTrade, commission, replace: false);
            }

            return;
        }

        if (bot.Mode != TradingMode.Live)
        {
            if (position.MarginUsdt > 0m)
            {
                var margin = Math.Min(position.MarginUsdt, usdt.Locked);
                usdt.Locked -= margin;
                usdt.Free += margin + pnl - usdtFee;
            }
            else if (position.Side == PositionSide.Long)
            {
                usdt.Free += notional - usdtFee;
                baseAsset.Free = Math.Max(0m, baseAsset.Free - quantity);
            }
            else
            {
                usdt.Free += pnl - usdtFee;
            }
        }

        position.Quantity = 0m;
        position.CurrentPrice = fillPrice;
        position.UnrealizedPnL = 0m;
        position.RealizedPnL += pnl;
        if (feeKnown)
        {
            position.Fees += fee;
        }
        position.ClosedAt = _clock.UtcNow;
        position.Events.Add(new PositionEvent
        {
            EventType = "CLOSE",
            Quantity = quantity,
            Price = fillPrice,
            RealizedPnLDelta = pnl,
            CorrelationId = correlationId
        });

        var pnlPercent = position.AverageEntryPrice == 0m
            ? 0m
            : direction * (fillPrice - position.AverageEntryPrice) / position.AverageEntryPrice * 100m;
        var openTrade = await _store.GetOpenTradeAsync(bot.Id, cancellationToken);
        if (openTrade is not null &&
            !string.Equals(openTrade.Symbol, position.Symbol, StringComparison.OrdinalIgnoreCase))
        {
            openTrade = null;
        }

        var sibling = (await _store.FindClosedTradesAroundAsync(
                position.Symbol,
                position.OpenedAt,
                _clock.UtcNow,
                cancellationToken))
            .FirstOrDefault(item =>
                (openTrade is null || item.Id != openTrade.Id)
                && ClosedTripMatch.Same(
                    item.Symbol,
                    item.Quantity,
                    item.OpenedAt,
                    item.ClosedAt,
                    position.Symbol,
                    quantity,
                    position.OpenedAt,
                    _clock.UtcNow));
        if (sibling is not null)
        {
            if (openTrade is not null)
            {
                _store.RemoveTrade(openTrade);
            }

            return;
        }

        if (openTrade is not null)
        {
            openTrade.ExitOrderId = order.Id;
            openTrade.ExitPrice = fillPrice;
            openTrade.PnL += pnl;
            openTrade.PnLPercent = pnlPercent;
            TradeFee.Apply(openTrade, commission, replace: false);
            openTrade.ClosedAt = _clock.UtcNow;
            openTrade.MaxFavorableExcursion = position.MaxFavorableExcursion;
            openTrade.MaxAdverseExcursion = position.MaxAdverseExcursion;
            return;
        }

        var closedTrade = new Trade
        {
            BotId = bot.Id,
            StrategyId = bot.StrategyVersion.StrategyId,
            StrategyVersionId = bot.StrategyVersionId,
            ExitOrderId = order.Id,
            Symbol = position.Symbol,
            Side = position.Side == PositionSide.Short ? OrderSide.Sell : OrderSide.Buy,
            Quantity = quantity,
            EntryPrice = position.AverageEntryPrice,
            ExitPrice = fillPrice,
            PnL = pnl,
            PnLPercent = pnlPercent,
            Fees = commission.Status == FeeKnowledge.Known ? commission.Amount ?? 0m : 0m,
            FeeStatus = commission.Status,
            FeeAsset = commission.Status == FeeKnowledge.Known ? commission.Asset : null,
            OpenedAt = position.OpenedAt,
            ClosedAt = _clock.UtcNow,
            CorrelationId = correlationId,
            HypothesisId = NearMissHypothesis(bot),
            StrategyFamily = NearMissFamily(bot),
            SignalAt = position.OpenedAt,
            MaxFavorableExcursion = position.MaxFavorableExcursion,
            MaxAdverseExcursion = position.MaxAdverseExcursion
        };
        TradePnl.Refresh(closedTrade);
        await _store.AddTradeAsync(closedTrade, cancellationToken);
    }

    private static void Record(Order order, OrderStatus to, string source)
    {
        var from = order.Status;
        order.Status = OrderStateMachine.Transition(from, to);
        order.Events.Add(new OrderEvent
        {
            FromStatus = from,
            ToStatus = order.Status,
            Source = source,
            CorrelationId = order.CorrelationId
        });
    }
}
