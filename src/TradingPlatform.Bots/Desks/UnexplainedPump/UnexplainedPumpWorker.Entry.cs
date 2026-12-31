using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Abstractions.MarketData;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Errors;
using TradingPlatform.Domain.Market;
using TradingPlatform.Domain.Positions;
using TradingPlatform.Domain.Risk;
using TradingPlatform.Domain.Trading;
using TradingPlatform.News;
using TradingPlatform.Risk;
using TradingPlatform.Trading;

using TradingPlatform.Bots;

namespace TradingPlatform.Bots;

public sealed partial class UnexplainedPumpWorker
{
    private async Task ConsiderAsync(
        MarketScanRow row,
        IPublicMarketDataClient market,
        HttpClient http,
        IReadOnlyList<NewsEvent> events,
        PumpBook book,
        List<UnexplainedPumpCheckRow> checks,
        UnexplainedPumpOptions pump,
        IReadOnlyDictionary<string, RankedUsdtSpotSymbol> filters,
        TradingOptions trading,
        IExchangeConnector? connector,
        LiveAccountSnapshot account,
        IServiceProvider services,
        DateTimeOffset now,
        bool liveEntries,
        CancellationToken cancellationToken)
    {
        var symbol = row.Contract.Symbol;
        var move = UnexplainedPumpShort.Measure(row.High24h, row.LastPrice, row.PriceChangePercent, pump.MinRise);
        if (move is null)
        {
            return;
        }

        var young = UnexplainedPumpShort.ListingBlock(await ListedAtAsync(market, symbol, pump.MinListedDays, now, cancellationToken), now, pump.MinListedDays);
        if (young is not null)
        {
            checks.Add(new UnexplainedPumpCheckRow
            {
                At = now,
                Coin = symbol,
                Signal = UnexplainedPumpSignals.NoTrade,
                Reason = young,
                Rise = move.Rise,
                DaySpan = move.DaySpan,
                PumpHigh = move.PumpHigh,
                Entry = row.LastPrice
            });
            _logger.LogInformation("UnexplainedPump {Symbol} NO_TRADE {Reason}", symbol, young);
            return;
        }

        var bars = await market.GetClosedKlinesAsync(symbol, Timeframe.FifteenMinutes, 97, cancellationToken);
        var dump = UnexplainedPumpShort.Reversal(move.PumpHigh, row.LastPrice, bars, pump.ReversalDrop, pump.MaxDropFromHigh);
        var news = await NewsAsync(http, symbol, row.Contract.BaseAsset, events, move, book, now, cancellationToken);
        var decision = UnexplainedPumpShort.Decide(symbol, move, dump, news, row.LastPrice, row.QuoteVolume24h, pump);
        var check = new UnexplainedPumpCheckRow
        {
            At = now,
            Coin = symbol,
            Signal = decision.Signal,
            OrderState = "NotSent",
            Reason = decision.Reason,
            Rise = decision.Rise,
            DaySpan = decision.DaySpan,
            PumpHigh = decision.PumpHigh,
            Entry = decision.EntryPrice,
            ValidUntil = UnexplainedPumpShort.ValidUntil(bars, move.PumpHigh, pump.MinRise, now)
        };
        checks.Add(check);
        _logger.LogInformation("UnexplainedPump {Symbol} {Signal} {Reason}", symbol, decision.Signal, decision.Reason);
        if (decision.Signal != UnexplainedPumpSignals.Short)
        {
            return;
        }

        var day = now.UtcDateTime.ToString("yyyy-MM-dd");
        if (!MaySend(book, symbol, decision.PumpHigh, now, out var block))
        {
            check.OrderState = "Filled";
            check.Reason = block;
            return;
        }

        if (!liveEntries || connector is null)
        {
            check.Reason = decision.Reason + " Live entries are off, so no order was sent.";
            _logger.LogInformation("UnexplainedPump {Symbol} short is ready. Live entries are off, so no order was sent.", symbol);
            return;
        }

        if (account.OpenPositions.Any(position => position.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase) && position.Quantity > 0m)
            || account.OpenOrders.Any(order => order.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase)))
        {
            check.OrderState = "Filled";
            check.Reason = "This coin already has an open position.";
            _logger.LogInformation("UnexplainedPump {Symbol} already has an open position. No second order.", symbol);
            return;
        }

        decimal fresh;
        try
        {
            fresh = await market.GetLastPriceAsync(symbol, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            check.OrderState = "Rejected";
            check.Reason = "The price could not be read again before the order. No order.";
            _logger.LogWarning(ex, "UnexplainedPump {Symbol} price could not be read again before the order. No order.", symbol);
            return;
        }

        if (!UnexplainedPumpShort.InEntryZone(decision.PumpHigh, fresh, pump.ReversalDrop, pump.MaxDropFromHigh))
        {
            check.OrderState = "Rejected";
            check.Reason = "Price moved to " + fresh.ToString(CultureInfo.InvariantCulture) + ", outside the entry zone, before the order. No order.";
            _logger.LogInformation("UnexplainedPump {Symbol} price moved to {Price}, outside the entry zone. No order.", symbol, fresh);
            return;
        }

        await SubmitAsync(services, connector, account, trading, filters, book, decision with { EntryPrice = fresh }, check, now, day, cancellationToken);
    }

    private static bool MaySend(PumpBook book, string symbol, decimal pumpHigh, DateTimeOffset now, out string block)
    {
        var mine = book.Tickets
            .Where(ticket => ticket.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
            .OrderBy(ticket => ticket.EnteredAt)
            .ToList();
        var open = mine.Any(ticket => !ticket.Closed);
        var latest = mine.LastOrDefault();
        var wick = latest is { Closed: true, WickRetry: true };
        var consumed = wick
            ? mine.LastOrDefault(ticket => ticket.Closed && !ticket.WickRetry)
            : latest is { Closed: true } ? latest : null;
        var lost = consumed?.RealizedPnl is < 0m;
        var reason = UnexplainedPumpShort.ReentryBlock(
            open, pumpHigh, consumed?.PumpHigh, consumed?.Cooled == true, wick, lost, LossReentries(mine));
        block = reason ?? string.Empty;
        return reason is null;
    }

    /// <summary>Shorts taken after a loss in the pump that is still running. Cooling marks them and ends the count.</summary>
    private static int LossReentries(IEnumerable<PumpTicket> mine) =>
        mine.Count(ticket => ticket.LossReentry && !ticket.Cooled && !ticket.WickRetry);

    /// <summary>Marks a closed short. A wick leaves the high open for one retry and does not count as cooled.</summary>
    private static bool Finish(PumpTicket ticket, DateTimeOffset now, string reason)
    {
        ticket.Closed = true;
        ticket.ClosedAt ??= now;
        ticket.CloseReason ??= reason;
        if (!ticket.FollowsWick && UnexplainedPumpShort.WickStop(ticket.Entry, ticket.BestMark, now - ticket.EnteredAt))
        {
            ticket.WickRetry = true;
        }

        return ticket.WickRetry;
    }

    /// <summary>A coin whose last finished short is still hot cools when its 24-hour rise prints under the pump line.</summary>
    private static List<string> NoteCooling(PumpBook book, IReadOnlyList<MarketScanRow> rows, decimal minRise)
    {
        var bySymbol = new Dictionary<string, MarketScanRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            bySymbol.TryAdd(row.Contract.Symbol, row);
        }

        var cooled = new List<string>();
        foreach (var ticket in book.Tickets)
        {
            if (!ticket.Closed || ticket.Cooled || ticket.WickRetry || string.IsNullOrWhiteSpace(ticket.Symbol))
            {
                continue;
            }

            if (!bySymbol.TryGetValue(ticket.Symbol, out var row))
            {
                continue;
            }

            if (!UnexplainedPumpShort.RiseHasEnded(row.High24h, row.LastPrice, row.PriceChangePercent, minRise))
            {
                continue;
            }

            ticket.Cooled = true;
            if (!cooled.Contains(ticket.Symbol, StringComparer.OrdinalIgnoreCase))
            {
                cooled.Add(ticket.Symbol);
            }
        }

        return cooled;
    }

    private static int SameDayOrders(PumpBook book, string symbol, DateTimeOffset now) =>
        book.Tickets.Count(ticket =>
            ticket.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase)
            && ticket.Day == now.UtcDateTime.ToString("yyyy-MM-dd"));

    private async Task SubmitAsync(
        IServiceProvider services,
        IExchangeConnector connector,
        LiveAccountSnapshot account,
        TradingOptions trading,
        IReadOnlyDictionary<string, RankedUsdtSpotSymbol> filters,
        PumpBook book,
        UnexplainedPumpDecision decision,
        UnexplainedPumpCheckRow check,
        DateTimeOffset now,
        string day,
        CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<ITradingStore>();
        var source = await store.GetNewsRiskAsync(cancellationToken);
        var stopPercent = UnexplainedPumpShort.MaxStopPercent;
        if (stopPercent <= 0m)
        {
            check.OrderState = "Rejected";
            check.Reason = "Stop above the high does not fit Isolated margin. No order.";
            _logger.LogInformation("UnexplainedPump {Symbol} stop above the high does not fit Isolated margin. No order.", decision.Symbol);
            return;
        }

        // 10% of equity as margin at 9x, at most 500 USDT. The 50% band above the high still closes the short in software; the exchange stop is the 9x cap.
        var profile = Copy(source, stopPercent, 80m, UnexplainedPumpShort.OrderLeverage);
        profile.RiskPerTradePercent = UnexplainedPumpShort.RiskPerTradePercent;
        profile.MaxPortfolioRiskPercent = UnexplainedPumpShort.MaxPortfolioRiskPercent;
        var (equity, available, equityBlock) = NewsTradeAdapter.LiveEquity(account, now, TimeSpan.FromMinutes(2));
        if (equityBlock is not null)
        {
            check.OrderState = "Rejected";
            check.Reason = equityBlock;
            _logger.LogInformation("UnexplainedPump {Symbol} {Reason}", decision.Symbol, equityBlock);
            return;
        }

        filters.TryGetValue(decision.Symbol, out var filter);
        if (filter is null)
        {
            check.OrderState = "Rejected";
            check.Reason = "No Binance USD-M filters. No order.";
            _logger.LogInformation("UnexplainedPump {Symbol} has no Binance USD-M filters. No order.", decision.Symbol);
            return;
        }

        var openLoss = Math.Min(0m, account.OpenPositions.Sum(position => position.UnrealizedPnL));
        var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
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

        var entryMargin = UnexplainedPumpShort.EntryMargin(equity);
        var exchangeCap = await connector.GetMaxIsolatedLeverageAsync(decision.Symbol, cancellationToken);
        var leverageCeiling = exchangeCap > 0 ? Math.Min(exchangeCap, UnexplainedPumpShort.OrderLeverage) : UnexplainedPumpShort.OrderLeverage;
        var bracket = await connector.GetMaintenanceBracketAsync(
            decision.Symbol, entryMargin * leverageCeiling, cancellationToken);
        var maintenanceRate = bracket?.Rate ?? RiskEngine.DefaultMaintenanceMarginRate;
        var liquidationBuffer = profile.MinimumLiquidationSafetyBufferPercent > 0m ? profile.MinimumLiquidationSafetyBufferPercent : 1m;
        var topUp = UnexplainedPumpShort.TopUpMargin(leverageCeiling, maintenanceRate, bracket?.Amount ?? 0m, liquidationBuffer, entryMargin);
        if (topUp > 0m)
        {
            _logger.LogInformation(
                "UnexplainedPump {Symbol} maintenance margin is {Rate}. {TopUp} USDT is added to the position after the fill so the stop clears liquidation.",
                decision.Symbol,
                maintenanceRate,
                topUp);
        }

        var openPump = book.Tickets.Count(ticket =>
            !ticket.Closed
            && account.OpenPositions.Any(position => position.Symbol.Equals(ticket.Symbol, StringComparison.OrdinalIgnoreCase) && position.Side == "Short"));
        var snapshot = new RiskSnapshot
        {
            Equity = equity,
            AvailableBalance = available,
            Symbol = decision.Symbol,
            Price = decision.EntryPrice,
            Side = PositionSide.Short,
            AccountDailyPnL = dailyPnl,
            AccountWeeklyPnL = weeklyPnl,
            DrawdownPercent = drawdown,
            SymbolAlreadyOpen = false,
            OpenPositionCount = openPump,
            ConsecutiveLosses = streak.ConsecutiveLosses,
            LastLossAt = streak.LastLossAt,
            MarketDataAgeMs = 0,
            Sizing = new RiskSizingHints
            {
                StepSize = filter.StepSize,
                MinQuantity = filter.MinQuantity,
                MinNotional = filter.MinNotional,
                QuantityPrecision = filter.QuantityPrecision,
                MaxMarginUsdt = entryMargin,
                ExchangeMaxLeverage = exchangeCap,
                MaintenanceMarginRate = bracket?.Rate ?? 0m,
                MaintenanceAmount = bracket?.Amount ?? 0m,
                ExtraIsolatedMarginUsdt = topUp,
                TakerFeePercent = await connector.GetTakerFeePercentAsync(decision.Symbol, cancellationToken) ?? RiskEngine.DefaultTakerFeePercent,
                SlippagePercent = RiskEngine.DefaultSlippagePercent
            }
        };
        var risk = services.GetRequiredService<IRiskEngine>();
        var handoff = NewsTradeAdapter.Handoff(
            "SHORT",
            decision.EntryPrice,
            filter.TickSize,
            profile,
            snapshot,
            risk,
            now,
            true,
            true,
            UnexplainedPumpShort.ClientOrderId(decision.Symbol, now, SameDayOrders(book, decision.Symbol, now)));
        if (handoff.RiskDecision == "Approved")
        {
            var block = RiskLiveGuard.Reject(
                TradingMode.Live,
                profile,
                new LiveRiskFacts(
                    equity,
                    0m,
                    openPump,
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
                handoff = NewsTradeAdapter.Rejected("SHORT", block);
            }
        }

        if (handoff.RiskDecision != "Approved" || handoff.Request is null)
        {
            check.OrderState = "Rejected";
            check.Reason = handoff.RiskReason;
            _logger.LogInformation("UnexplainedPump {Symbol} rejected. {Reason}", decision.Symbol, handoff.RiskReason);
            return;
        }

        // Held until the order is settled, so another desk cannot enter the same coin between this read and the fill.
        using var coin = await DeskEntryGate.HoldAsync(decision.Symbol, cancellationToken);
        var late = await DeskEntryGate.BusyAsync(connector, decision.Symbol, cancellationToken);
        if (late is null && !await ScanningAsync(_options.CurrentValue.UnexplainedPump ?? new UnexplainedPumpOptions(), cancellationToken))
        {
            late = "Pump Shorts was switched off before the order. No order.";
        }

        if (late is not null)
        {
            check.OrderState = "Rejected";
            check.Reason = late;
            _logger.LogInformation("UnexplainedPump {Symbol} order was not sent. {Reason}", decision.Symbol, late);
            return;
        }

        var reconciliation = services.GetRequiredService<ReconciliationState>();
        var leverage = (int)Math.Max(1m, Math.Floor(handoff.Leverage));
        await connector.PrepareSymbolRiskAsync(decision.Symbol, MarginMode.Isolated, leverage, cancellationToken);

        // Reconciliation runs every few seconds while this cycle reads news, so freshness is judged at send time, not cycle start.
        var entryFacts = new LiveEntryFacts(
            TradingMode.Live,
            trading.EntriesEnabled,
            trading.KillSwitchEnabled,
            reconciliation.IsFresh(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(Math.Max(1, trading.ReconciliationMaxAgeSeconds))),
            reconciliation.BlockReason is not null,
            true,
            true,
            true,
            false);
        var gate = LiveEntryGate.Block(entryFacts);
        if (gate is not null)
        {
            check.OrderState = "Rejected";
            check.Reason = gate;
            _logger.LogWarning("UnexplainedPump {Symbol} order was not sent. {Reason}", decision.Symbol, gate);
            return;
        }

        var prior = book.Tickets
            .Where(ticket => ticket.Symbol.Equals(decision.Symbol, StringComparison.OrdinalIgnoreCase))
            .OrderBy(ticket => ticket.EnteredAt)
            .ToList();
        var followsWick = prior.LastOrDefault() is { Closed: true, WickRetry: true };
        var consumed = followsWick
            ? prior.LastOrDefault(ticket => ticket.Closed && !ticket.WickRetry)
            : prior.LastOrDefault(ticket => ticket.Closed);
        var lossReentry = consumed is not null && UnexplainedPumpShort.LossReentry(
            consumed.Cooled,
            followsWick,
            consumed.RealizedPnl is < 0m,
            LossReentries(prior));

        // On disk before the order goes out, so a timeout or a crash cannot leave a short nobody knows about.
        var path = StatePath(RepoRoot.Find(_environment.ContentRootPath));
        var ticket = new PumpTicket
        {
            Symbol = decision.Symbol,
            Day = day,
            PumpHigh = decision.PumpHigh,
            Entry = decision.EntryPrice,
            EnteredAt = DateTimeOffset.UtcNow,
            ClientOrderId = handoff.Request.ClientOrderId,
            Quantity = handoff.Request.Quantity,
            StopExposed = true,
            FollowsWick = followsWick,
            LossReentry = lossReentry,
            Pending = true
        };
        book.Tickets.Add(ticket);
        await SaveAsync(path, book, cancellationToken);

        ExchangeOrder? fill;
        try
        {
            fill = await NewsTradeAdapter.SubmitAsync(connector, handoff.Request, entryFacts, cancellationToken);
        }
        catch (DomainException ex) when (ex.Code != ErrorCodes.ExchangeUnavailable)
        {
            // Binance refused it, or it never left this process.
            book.Tickets.Remove(ticket);
            await SaveAsync(path, book, cancellationToken);
            check.OrderState = "Rejected";
            check.Reason = "The order was not accepted: " + ex.Message;
            _logger.LogWarning(ex, "UnexplainedPump {Symbol} order was not accepted.", decision.Symbol);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            check.OrderState = "Unknown";
            check.Reason = "Binance did not confirm the order. It is checked again in a few seconds.";
            _logger.LogWarning(ex, "UnexplainedPump {Symbol} order result is unknown. It is looked up by client id on the next check.", decision.Symbol);
            return;
        }

        if (fill is null || EndedWithoutFill(fill))
        {
            book.Tickets.Remove(ticket);
            await SaveAsync(path, book, cancellationToken);
            check.OrderState = "Rejected";
            check.Reason = "The order was not filled.";
            _logger.LogWarning("UnexplainedPump {Symbol} order was not filled.", decision.Symbol);
            return;
        }

        if (fill.FilledQuantity <= 0m)
        {
            check.OrderState = "Unknown";
            check.Reason = "Binance accepted the order but has not reported a fill yet. It is checked again in a few seconds.";
            _logger.LogWarning("UnexplainedPump {Symbol} order was accepted with no fill yet.", decision.Symbol);
            return;
        }

        TakeFill(ticket, fill);
        await SaveAsync(path, book, cancellationToken);
        var fillPrice = ticket.Entry;
        var stopPrice = ticket.DisasterStop;
        string? marginNote = null;
        if (topUp > 0m)
        {
            var added = false;
            try
            {
                added = await connector.AddIsolatedMarginAsync(decision.Symbol, topUp, cancellationToken);
                if (!added)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                    added = await connector.AddIsolatedMarginAsync(decision.Symbol, topUp, cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "UnexplainedPump {Symbol} margin was not added.", decision.Symbol);
            }

            if (added)
            {
                ticket.MarginAdded = topUp;
                ticket.MarginAddedAt = DateTimeOffset.UtcNow;
                marginNote = "Added " + topUp.ToString("0.00", CultureInfo.InvariantCulture) + " USDT margin so the stop clears liquidation.";
            }
            else
            {
                var liquidation = UnexplainedPumpShort.ShortLiquidationPercent(
                    handoff.Leverage, maintenanceRate, bracket?.Amount ?? 0m, fill.FilledQuantity * fillPrice);
                var inside = UnexplainedPumpShort.FallbackStopPercent(liquidation, liquidationBuffer);
                if (inside > 0m)
                {
                    stopPrice = UnexplainedPumpShort.StopPrice(fillPrice, inside);
                }

                marginNote = "Extra margin was not accepted. The stop sits "
                    + inside.ToString("0.##", CultureInfo.InvariantCulture) + "% above the fill, inside liquidation.";
                _logger.LogWarning("UnexplainedPump {Symbol} {Note}", decision.Symbol, marginNote);
            }
        }

        try
        {
            var info = await connector.GetSymbolInformationAsync(decision.Symbol, cancellationToken);
            stopPrice = LiveProtectivePrices.RoundToTick(stopPrice, info.TickSize, down: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "UnexplainedPump {Symbol} tick size was not read. The stop uses the raw price.", decision.Symbol);
        }

        ticket.DisasterStop = stopPrice;
        ProtectiveStopsResult stops;
        try
        {
            stops = await connector.PlaceClosePositionStopsAsync(
                decision.Symbol,
                OrderSide.Buy,
                stopPrice,
                handoff.TakeProfitPrice,
                handoff.Request.ClientOrderId + "-sl",
                handoff.Request.ClientOrderId + "-tp",
                cancellationToken,
                placeTake: false,
                lastPriceTrigger: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            stops = new ProtectiveStopsResult(false, false, ex.Message);
        }

        ticket.RestingStop = stops.HasWorkingStop ? stopPrice : 0m;
        ticket.StopExposed = !stops.HasWorkingStop;
        await SaveAsync(path, book, cancellationToken);
        check.OrderState = "Filled";
        if (!stops.HasWorkingStop)
        {
            check.Reason = "Filled. The exchange stop was not accepted (" + stops.StopError + "). The short stays open.";
            _logger.LogWarning(
                "UnexplainedPump {Symbol} exchange stop was not accepted ({Error}). The short stays open.",
                decision.Symbol,
                stops.StopError);
        }
        else if (marginNote is not null)
        {
            check.Reason = decision.Reason + " " + marginNote;
        }

        check.Entry = fillPrice;
        check.Quantity = fill.FilledQuantity;
        check.Stop = stopPrice;
        _logger.LogInformation(
            "UnexplainedPump {Symbol} short filled at {Entry}. Stop is {Stop}.",
            decision.Symbol,
            fillPrice,
            stopPrice);
        if (lossReentry)
        {
            _logger.LogInformation(
                "UnexplainedPump {Symbol} lost the previous short in this pump, so it is shorted again.",
                decision.Symbol);
        }
    }

}
