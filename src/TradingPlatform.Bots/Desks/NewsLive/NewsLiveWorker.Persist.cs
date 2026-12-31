using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingPlatform.Application.Abstractions;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Abstractions.MarketData;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Errors;
using TradingPlatform.Domain.Market;
using TradingPlatform.Domain.News;
using TradingPlatform.Domain.Risk;
using TradingPlatform.Domain.Trading;
using TradingPlatform.Infrastructure.Persistence;
using TradingPlatform.News;
using TradingPlatform.Risk;
using TradingPlatform.Trading;

using TradingPlatform.Bots;

namespace TradingPlatform.Bots;

public sealed partial class NewsLiveWorker
{
    private async Task PersistSignalsAsync(
        TradingDbContext trades,
        NewsDatabase database,
        IReadOnlyList<NewsEvent> events,
        NewsLiveReport report,
        NewsTradingSession session,
        RiskProfile profile,
        IRiskEngine risk,
        IExchangeConnector? connector,
        NewsLiveContext live,
        DateTimeOffset now,
        NewsOptions options,
        TradingOptions trading,
        ReconciliationState reconciliation,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<MarketCandle>>> marketBooks,
        IReadOnlyDictionary<string, NewsMarketFacts> facts,
        CancellationToken cancellationToken)
    {
        var eventsById = events.ToDictionary(item => item.EventId, StringComparer.Ordinal);
        var (equity, available, equityBlock) = NewsTradeAdapter.LiveEquity(live.Account, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(2));
        var filters = new Dictionary<string, RankedUsdtSpotSymbol>(StringComparer.OrdinalIgnoreCase);
        if (session.Running)
        {
            foreach (var row in await live.Market.GetUsdtUniverseAsync(cancellationToken))
            {
                filters[row.Symbol] = row;
            }
        }
        var counted = DateTimeOffset.UtcNow;
        var heldCoins = live.Account.HasKeys && live.Account.FuturesBookFresh && live.Account.UpdatedAt is { } readAt && counted - readAt <= TimeSpan.FromMinutes(2)
            ? live.Account.OpenPositions.Where(row => row.Quantity > 0m).Select(row => row.Symbol).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        var approved = await database.OpenPositionCountAsync(heldCoins, counted, cancellationToken);
        var analyses = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var finals = new List<NewsMarketDecision>();
        foreach (var initial in report.Decisions)
        {
            var decision = initial;
            var eventId = decision.EventId ?? decision.Record?.EventId ?? "";
            if (!eventsById.TryGetValue(eventId, out var source)
                && !events.Any())
            {
                continue;
            }

            source ??= events.FirstOrDefault(item => item.AffectedAssets.Any(asset =>
                string.Equals(asset.Symbol, decision.Symbol, StringComparison.OrdinalIgnoreCase)
                || string.Equals(asset.BaseAsset + "USDT", decision.Symbol, StringComparison.OrdinalIgnoreCase)));
            if (source is null)
            {
                continue;
            }

            var stored = await database.AddEventAsync(new StoredNewsEvent
            {
                DedupKey = source.EventId,
                PrimaryAsset = source.PrimaryAsset,
                MarketScope = source.MarketScope.ToString(),
                Direction = source.Direction.ToString(),
                Impact = source.ImpactScore,
                Confidence = source.ConfidenceScore,
                EventType = source.EventType.ToString(),
                PublishedAtUtc = source.PublishedAtUtc,
                ArticleIds = string.Join(',', source.OriginalArticles.Select(article => article.Id))
            }, cancellationToken);
            if (await database.HasCommittedSignalAsync(stored.Id, decision.Symbol, cancellationToken))
            {
                LogNews(source, decision.Symbol, "NO_TRADE", NewsRejection.EventAlreadyTraded, "NewsTradeRejected");
                continue;
            }

            var positionOpen = live.Account.OpenPositions.Any(p => string.Equals(p.Symbol, decision.Symbol, StringComparison.OrdinalIgnoreCase))
                || live.Account.OpenOrders.Any(p => string.Equals(p.Symbol, decision.Symbol, StringComparison.OrdinalIgnoreCase));
            var cooldown = await database.SymbolOccupiedAsync(
                decision.Symbol,
                NewsTradeAdapter.Decision(decision.Signal),
                now.AddMinutes(-options.Strategy.SignalCooldownMinutes),
                cancellationToken);
            if (options.Ai.Enabled)
            {
                marketBooks.TryGetValue(decision.Symbol, out var book);
                facts.TryGetValue(decision.Symbol, out var fact);
                decision = NewsTradeDecisionEngine.Decide(
                    source,
                    new NewsAssetContext(decision.Symbol, NewsAssetCatalog.BaseFromSymbol(decision.Symbol)),
                    now,
                    book ?? new Dictionary<string, IReadOnlyList<MarketCandle>>(StringComparer.OrdinalIgnoreCase),
                    fact ?? NewsMarketFacts.Missing(decision.Symbol),
                    options,
                    new NewsDecisionContext(false, positionOpen, cooldown, false));
                LogNews(source, decision.Symbol, NewsTradeAdapter.Decision(decision.Signal), decision.RejectionCode, decision.Signal == NewsMarketSignals.NoTrade ? "NewsTradeRejected" : "NewsDecisionCreated");
            }

            finals.Add(decision);
            var proposed = NewsTradeAdapter.Decision(decision.Signal);
            var direction = proposed;
            var occupied = positionOpen || cooldown;
            var price = decision.Record?.ReferencePrice ?? 0m;
            DateTimeOffset? priceAt = null;
            if (session.Running && direction != "NO_TRADE")
            {
                try
                {
                    var fresh = await live.Market.GetLastPriceAsync(decision.Symbol, cancellationToken);
                    if (fresh > 0m)
                    {
                        price = fresh;
                        priceAt = DateTimeOffset.UtcNow;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Age below stays at the candle close, which the risk check treats as stale.
                }
            }

            filters.TryGetValue(decision.Symbol, out var filter);
            var snapshot = new RiskSnapshot
            {
                Equity = equity,
                AvailableBalance = available,
                Symbol = decision.Symbol,
                Price = price,
                AccountDailyPnL = live.DailyRealizedPnl,
                AccountWeeklyPnL = live.WeeklyRealizedPnl,
                DrawdownPercent = live.DrawdownPercent,
                SymbolAlreadyOpen = occupied,
                OpenPositionCount = approved,
                MarketDataAgeMs = decision.Record?.ReferencePriceAt is { } candleClose
                    && TimeframeExtensions.TryParseInterval(options.Strategy.Timeframes.Execution, out var executionTimeframe)
                        ? MarketDataAge.Milliseconds(DateTimeOffset.UtcNow, priceAt, candleClose, executionTimeframe.ToDuration())
                        : int.MaxValue,
                Sizing = new RiskSizingHints
                {
                    StepSize = filter?.StepSize ?? 0m,
                    MinQuantity = filter?.MinQuantity ?? 0m,
                    MinNotional = filter?.MinNotional ?? 5m,
                    QuantityPrecision = filter?.QuantityPrecision ?? 0,
                    TakerFeePercent = connector is null
                        ? RiskEngine.DefaultTakerFeePercent
                        : await connector.GetTakerFeePercentAsync(decision.Symbol, cancellationToken) ?? RiskEngine.DefaultTakerFeePercent,
                    SlippagePercent = RiskEngine.DefaultSlippagePercent
                }
            };
            var liveOn = trading.EntriesEnabled && session.Running && string.Equals(session.Mode, "Live", StringComparison.OrdinalIgnoreCase);
            var handoff = direction == "NO_TRADE"
                ? NewsTradeAdapter.Handoff(direction, 1m, 0.01m, profile, snapshot, risk, now, false, false)
                : price <= 0m
                    ? NewsTradeAdapter.Rejected(direction, "No reference price.")
                    : session.Running && equityBlock is not null
                        ? NewsTradeAdapter.Rejected(direction, equityBlock)
                        : session.Running && filter is null
                            ? NewsTradeAdapter.Rejected(direction, $"{decision.Symbol} has no Binance USD-M filters. No order.")
                            : NewsTradeAdapter.Handoff(
                                direction,
                                price,
                                filter?.TickSize ?? 0.01m,
                                profile,
                                snapshot,
                                risk,
                                now,
                                liveOn,
                                session.Running,
                                NewsTradeAdapter.ClientOrderId(source.EventId, decision.Symbol));

            if (session.Running && handoff.RiskDecision == "Approved")
            {
                var liveBlock = RiskLiveGuard.Reject(
                    TradingMode.Live,
                    profile,
                    new LiveRiskFacts(
                        equity,
                        0m,
                        Math.Max(approved, live.Account.OpenPositions.Count),
                        occupied ? 1 : 0,
                        live.DailyRealizedPnl,
                        profile.RiskPerTradePercent,
                        handoff.Leverage,
                        profile.StopLossPercent,
                        handoff.Quantity,
                        handoff.Notional,
                        filter?.MinQuantity ?? 0m,
                        filter?.MinNotional ?? 0m,
                        equityBlock is null ? available : null,
                        handoff.Margin,
                        trading.KillSwitchEnabled,
                        live.Streak.ConsecutiveLosses,
                        live.Streak.LastLossAt,
                        now,
                        profile.MaxDrawdownPercent <= 0m || live.DrawdownPercent is not null,
                        live.WeeklyRealizedPnl,
                        live.DrawdownPercent));
                if (liveBlock is not null)
                {
                    handoff = NewsTradeAdapter.Rejected(direction, liveBlock);
                }
            }

            if (handoff.RiskDecision == "Approved")
            {
                approved++;
            }

            var rejection = decision.RejectionCode;
            if (options.Ai.Enabled && handoff.RiskDecision == "Rejected")
            {
                rejection = NewsRejection.FromRisk(handoff.RiskReason);
                decision = decision with { RejectionCode = rejection, Signal = NewsMarketSignals.NoTrade };
                LogNews(source, decision.Symbol, "NO_TRADE", rejection, "NewsTradeRejected");
                direction = "NO_TRADE";
            }
            else if (options.Ai.Enabled && handoff.RiskDecision == "Approved" && direction is "LONG" or "SHORT")
            {
                LogNews(source, decision.Symbol, direction, null, "NewsTradeApproved");
            }

            string? exchangeId = null;
            DateTimeOffset? orderRequested = null;
            DateTimeOffset? orderAccepted = null;
            DateTimeOffset? orderFilled = null;
            decimal fees = 0m;
            decimal filledQuantity = handoff.Quantity;
            if (handoff.Request is not null && connector is not null && handoff.OrderDecision == "READY")
            {
                var busy = live.Account.OpenPositions.Any(p => string.Equals(p.Symbol, decision.Symbol, StringComparison.OrdinalIgnoreCase) && p.Quantity > 0m)
                    || live.Account.OpenOrders.Any(p => string.Equals(p.Symbol, decision.Symbol, StringComparison.OrdinalIgnoreCase));
                if (busy)
                {
                    handoff = NewsTradeAdapter.Rejected(direction, "This coin already has an open position.");
                    rejection = NewsRejection.FromRisk(handoff.RiskReason);
                    direction = "NO_TRADE";
                }
            }

            // Held until the order is settled, so another desk cannot enter the same coin between this read and the fill.
            using var coin = handoff.Request is not null && connector is not null && handoff.OrderDecision == "READY"
                ? await DeskEntryGate.HoldAsync(decision.Symbol, cancellationToken)
                : null;
            if (coin is not null)
            {
                var late = await SessionStillRunningAsync(cancellationToken)
                    ? await DeskEntryGate.BusyAsync(connector!, decision.Symbol, cancellationToken)
                    : "News trading was stopped before the order.";
                if (late is not null)
                {
                    handoff = NewsTradeAdapter.Rejected(direction, late);
                    rejection = NewsRejection.FromRisk(handoff.RiskReason);
                    direction = "NO_TRADE";
                }
            }

            NewsTradeExecution? execution = null;
            if (handoff.Request is not null && connector is not null && handoff.OrderDecision == "READY")
            {
                var leverage = (int)Math.Max(1m, Math.Floor(handoff.Leverage));
                await connector.PrepareSymbolRiskAsync(decision.Symbol, MarginMode.Isolated, leverage, cancellationToken);
                orderRequested = DateTimeOffset.UtcNow;

                // In the database before the order goes out, so a timeout or a crash cannot leave a position nobody knows about.
                execution = await OpenExecutionAsync(
                    trades,
                    new NewsTradeExecution
                    {
                        EventDedupKey = source.EventId,
                        Symbol = decision.Symbol,
                        Side = proposed,
                        ClientOrderId = handoff.Request.ClientOrderId,
                        EntryPrice = price,
                        Quantity = handoff.Quantity,
                        StopLossPrice = handoff.StopLossPrice,
                        TakeProfitPrice = handoff.TakeProfitPrice,
                        RiskDecision = handoff.RiskDecision,
                        RiskReason = handoff.RiskReason,
                        ExpectedHorizonMinutes = source.ExpectedHorizonMinutes,
                        OrderRequestedAtUtc = orderRequested,
                        Status = Sending
                    },
                    cancellationToken);
                if (execution is null)
                {
                    // The same event already sent this order. Recovery finishes that one.
                    _ordersUnsettled = true;
                    continue;
                }

                LogNews(source, decision.Symbol, proposed, null, "OrderSubmitted");
                ExchangeOrder? fill = null;
                string? refused = null;
                try
                {
                    fill = await NewsTradeAdapter.SubmitAsync(
                        connector,
                        handoff.Request,
                        new LiveEntryFacts(
                            TradingMode.Live,
                            trading.EntriesEnabled,
                            trading.KillSwitchEnabled,
                            reconciliation.IsFresh(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(Math.Max(1, trading.ReconciliationMaxAgeSeconds))),
                            reconciliation.BlockReason is not null,
                            true,
                            true,
                            true,
                            false),
                        cancellationToken);
                    if (fill is null || EndedWithoutFill(fill))
                    {
                        execution.Status = fill is null ? "NOT_SENT" : fill.Status.ToString();
                    }
                }
                catch (DomainException ex) when (ex.Code != ErrorCodes.ExchangeUnavailable)
                {
                    // Binance refused it, or it never left this process.
                    refused = ex.Message;
                    execution.Status = "NOT_SENT";
                    _logger.LogWarning(ex, "News order {ClientId} on {Symbol} was not accepted.", execution.ClientOrderId, decision.Symbol);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "News order {ClientId} on {Symbol} has no known result. It is looked up by client id.", execution.ClientOrderId, decision.Symbol);
                }

                orderAccepted = fill is null ? null : DateTimeOffset.UtcNow;
                exchangeId = fill?.ExchangeOrderId;
                LogNews(source, decision.Symbol, proposed, exchangeId, fill is null ? "NewsTradeRejected" : "OrderAccepted");
                if (fill is not null && fill.FilledQuantity > 0m)
                {
                    filledQuantity = fill.FilledQuantity;
                    fees = fill.FeeKnown ? fill.Fee : 0m;
                    price = fill.AverageFillPrice is > 0m ? fill.AverageFillPrice.Value : price;
                    orderFilled = fill.ExchangeTimestamp ?? orderAccepted;
                    if (NewsLatency.HasLookAhead(source.PublishedAtUtc, source.DetectedAtUtc, source.ClassifiedAtUtc ?? now, now, orderFilled))
                    {
                        orderFilled = orderAccepted;
                    }

                    TakeFill(execution, fill, orderFilled!.Value);
                    await trades.SaveChangesAsync(cancellationToken);
                    LogNews(source, decision.Symbol, proposed, null, "OrderFilled");
                    LogNews(source, decision.Symbol, proposed, null, "PositionOpened");
                    var planned = execution.RiskReason;
                    if (await ProtectAsync(connector, execution, fill.FilledQuantity, cancellationToken) is null)
                    {
                        execution.Status = fill.Status.ToString();
                    }

                    var stopFailed = execution.RiskReason != planned;
                    handoff = handoff with { RiskReason = execution.RiskReason ?? handoff.RiskReason };
                    LogNews(source, decision.Symbol, proposed, stopFailed ? execution.RiskReason : null, stopFailed ? "PositionClosed" : "PositionProtected");
                }

                if (execution.Status == Sending)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                        await RecoverOrderAsync(connector, execution, () => trades.SaveChangesAsync(cancellationToken), cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        _logger.LogWarning(ex, "News order {ClientId} on {Symbol} could not be read. The next pass checks it again.", execution.ClientOrderId, decision.Symbol);
                    }

                    if (execution.OrderFilledAtUtc is { } lateFill)
                    {
                        exchangeId = execution.ExchangeOrderId;
                        price = execution.EntryPrice;
                        filledQuantity = execution.Quantity;
                        fees = execution.Fees;
                        orderFilled = lateFill;
                        handoff = handoff with { RiskReason = execution.RiskReason ?? handoff.RiskReason };
                    }
                }

                var waiting = execution.Status == Sending;
                _ordersUnsettled |= waiting || execution.Status == Unprotected;
                handoff = handoff with
                {
                    OrderDecision = refused is not null ? "REJECTED"
                        : waiting ? "UNKNOWN"
                        : execution.OrderFilledAtUtc is not null ? nameof(OrderStatus.Filled)
                        : fill is null ? "NOT_SENT" : fill.Status.ToString(),
                    RiskReason = waiting ? "Binance has not confirmed the order yet. It is checked again." : refused ?? handoff.RiskReason
                };
                await trades.SaveChangesAsync(cancellationToken);
            }

            var why = NewsStop.Explain(direction, decision.Reason, handoff.RiskReason, handoff.RiskDecision, handoff.OrderDecision, exchangeId is not null);
            if (options.Ai.Enabled)
            {
                await SaveAiDecisionAsync(database, execution, analyses, stored, source, decision, facts, proposed, direction, rejection, handoff, price, filledQuantity, fees, orderRequested, orderAccepted, orderFilled, exchangeId, now, cancellationToken);
            }

            if (options.Ai.Enabled && NewsRejection.IsRetryable(rejection))
            {
                continue;
            }

            await database.AddSignalAsync(new NewsTradingSignal
            {
                StoredNewsEventId = stored.Id,
                Symbol = decision.Symbol,
                SignalTimeUtc = now,
                Direction = direction,
                NewsScore = decision.NewsScore,
                MarketScore = decision.MarketScore,
                FinalScore = decision.FinalScore,
                NewsImpact = source.ImpactScore,
                NewsConfidence = source.ConfidenceScore,
                Relevance = source.AffectedAssets.FirstOrDefault(asset => string.Equals(asset.Symbol, decision.Symbol, StringComparison.OrdinalIgnoreCase))?.Relevance
                    ?? source.AffectedAssets.FirstOrDefault(asset => string.Equals(asset.BaseAsset, decision.Symbol.Replace("USDT", "", StringComparison.OrdinalIgnoreCase), StringComparison.OrdinalIgnoreCase))?.Relevance
                    ?? 0,
                StrategyName = NewsTradeAdapter.StrategyName,
                Reason = why,
                MarketDetail = decision.Reason,
                RiskDecision = handoff.RiskDecision,
                RiskReason = why,
                EntryPrice = price,
                Quantity = handoff.Quantity,
                Notional = handoff.Notional,
                Leverage = handoff.Leverage,
                Margin = handoff.Margin,
                StopLossPrice = handoff.StopLossPrice,
                TakeProfitPrice = handoff.TakeProfitPrice,
                OrderClientId = handoff.Request?.ClientOrderId,
                OrderDecision = handoff.OrderDecision,
                ExchangeOrderId = exchangeId,
                BecameTrade = exchangeId is not null
            }, cancellationToken);
        }

        if (options.Ai.Enabled)
        {
            report.Decisions = finals;
        }
    }

}
