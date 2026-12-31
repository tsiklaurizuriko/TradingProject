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
    private async Task EvaluateBotAsync(
        Bot bot,
        IReadOnlyList<Bot> running,
        List<Position> book,
        Dictionary<string, IReadOnlyList<MarketCandle>> cycleKlines,
        Dictionary<string, decimal> cyclePrices,
        IReadOnlyDictionary<string, RankedUsdtSpotSymbol> cycleFilters,
        HashSet<string> claimed,
        CancellationToken cancellationToken)
    {
        if (bot.Status is not BotStatus.Running)
        {
            return;
        }

        if (bot.Mode != TradingMode.Live)
        {
            bot.Status = BotStatus.Stopped;
            bot.StoppedAt = _clock.UtcNow;
            bot.LastError = $"This bot is stored as {bot.Mode}. Only live bots can run. The historical record was not executed.";
            return;
        }

        var klineLimit = SpecialKlineLimit(bot);
        var candles = await GetCycleKlinesAsync(bot.Symbol, bot.Timeframe, cycleKlines, cancellationToken, klineLimit);
        decimal lastPrice;
        bool priceTradable;
        try
        {
            (lastPrice, priceTradable) = await GetCycleLastPriceAsync(bot.Symbol, candles, cyclePrices, cancellationToken);
        }
        catch (SymbolPriceUnavailableException ex)
        {
            bot.LastError = ex.Message;
            return;
        }
        var now = _clock.UtcNow;
        _cache.SetKlines(bot.Symbol, bot.Timeframe, candles);
        _cache.SetTicker(bot.Symbol, lastPrice, now);
        if (_publishedSymbols.Add(bot.Symbol))
        {
            await _publisher.PublishTickerAsync(bot.Symbol, lastPrice, now, cancellationToken);
        }

        var symbol = await ResolveSymbolFiltersAsync(bot.Symbol, cycleFilters, cancellationToken);
        if (symbol is not null && candles.Count > 0 && _storedCandles.Add(CycleKlineKey(bot.Symbol, bot.Timeframe)))
        {
            try
            {
                await _store.UpsertClosedCandleAsync(symbol.Id, bot.Timeframe, candles[^1], cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Closed candle persist skipped for {Symbol} {Timeframe}", bot.Symbol, bot.Timeframe);
            }
        }

        var position = FindOpenPosition(book, bot);
        if (position is not null)
        {
            position.CurrentPrice = lastPrice;
            var direction = position.Side == PositionSide.Short ? -1m : 1m;
            var openPnl = direction * (lastPrice - position.AverageEntryPrice) * position.Quantity;
            position.UnrealizedPnL = openPnl;
            if (openPnl > position.MaxFavorableExcursion)
            {
                position.MaxFavorableExcursion = openPnl;
            }

            if (-openPnl > position.MaxAdverseExcursion)
            {
                position.MaxAdverseExcursion = -openPnl;
            }
        }

        var claimKey = bot.Mode + ":" + IsolatedOccupancy.CoinKey(bot.Symbol);
        var liveBook = bot.Mode == TradingMode.Live ? _live.Current.OpenPositions : null;
        var liveAuth = bot.Mode == TradingMode.Live && IsolatedOccupancy.HasFreshFuturesBook(_live.Current);
        var liveOrders = liveAuth ? _live.Current.OpenOrders : null;
        var coinOpen = IsolatedOccupancy.IsCoinBusy(bot.Symbol, book, liveBook, liveOrders, liveAuth, now);
        if (_outsideBook.Contains(IsolatedOccupancy.CoinKey(bot.Symbol)))
        {
            ReleaseOutsidePosition(position, now);
            bot.LastError = ExternalBook.StandDown;
            return;
        }

        if (position is not null || coinOpen)
        {
            claimed.Add(claimKey);
        }

        if (position is null && coinOpen)
        {
            var claims = await _store.GetStrategyEntryClaimsAsync([bot.Symbol], cancellationToken);
            var mine = claims.Any(claim =>
                claim.BotId == bot.Id
                && string.Equals(IsolatedOccupancy.CoinKey(claim.Symbol), IsolatedOccupancy.CoinKey(bot.Symbol), StringComparison.OrdinalIgnoreCase));
            if (!mine)
            {
                var owner = IsolatedOccupancy.PickLiveOwner(bot.Symbol, running, book, bot.Mode);
                bot.LastError = owner is null
                    ? $"Isolated {bot.Symbol} is already occupied. This bot will not enter."
                    : $"Isolated {bot.Symbol} is occupied by {owner.Name}. This bot will not enter.";
                return;
            }
        }

        var overlayProtect = await EnsureLiveOverlayProtectionAsync(
            bot,
            running,
            book,
            position,
            lastPrice,
            symbol,
            cancellationToken);
        if (overlayProtect.Handled)
        {
            return;
        }

        if (overlayProtect.Position is not null)
        {
            position = overlayProtect.Position;
            if (book.All(row => row.Id != position.Id))
            {
                book.Add(position);
            }
        }

        if (position is not null)
        {
            await RatchetOpenProtectionAsync(bot, running, book, position, lastPrice, symbol, cancellationToken);
        }

        if (position is null && StrategySlotsFull(bot))
        {
            var cap = bot.RiskProfile?.MaxSimultaneousPositions ?? 0;
            bot.LastError = cap > 0
                ? $"This strategy already has {cap} open. Waiting for one to close."
                : "This strategy already has its open positions. Waiting for one to close.";
            return;
        }

        var stopBefore = position?.StopLossPrice ?? 0m;
        var stopPercentBefore = position?.StopLossPercent ?? 0m;
        var stopClamped = ClampStopToProfile(position, bot, lastPrice, symbol);
        if (position is not null &&
            HitsProtectiveExit(position, lastPrice, out var protectiveReason) &&
            (bot.Mode == TradingMode.Live || !StrategyTemplateKeys.IsImported(TemplateKey(bot))))
        {
            bot.LastError = $"Local {protectiveReason} was reached. That is not an exchange fill. The position stays open until Binance reports the protective order.";
            _reconciliation.Fail(bot.LastError, now);
            return;
        }

        if (stopClamped && bot.Mode == TradingMode.Live && position is not null && IsolatedOccupancy.IsOwner(bot, running, book))
        {
            try
            {
                var stopConnector = _connectors.Create(bot.Mode, bot.ExchangeAccountId);
                var placed = await AttachLiveProtectiveStopsAsync(
                    bot,
                    stopConnector,
                    position.StopLossPrice,
                    position.TakeProfitPrice,
                    position.Side,
                    cancellationToken,
                    replaceStop: true,
                    replaceTake: false);
                if (!placed.StopPlaced)
                {
                    position.StopLossPrice = stopBefore;
                    position.StopLossPercent = stopPercentBefore;
                }

                if (!placed.HasWorkingStop
                    && await FlattenUnprotectedAsync(bot, position, $"stop clamp to {placed.StopError}", cancellationToken))
                {
                    return;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                position.StopLossPrice = stopBefore;
                position.StopLossPercent = stopPercentBefore;
                _logger.LogWarning(ex, "Could not tighten the live stop for {Symbol}", bot.Symbol);
            }
        }

        if (candles.Count == 0)
        {
            bot.LastError = "Waiting for closed candles from Binance public market data.";
            return;
        }

        var definition = ParsedDefinition(bot);
        var nearMiss = StrategyTemplateKeys.IsNearMiss(definition.Template);
        SignalType signalType;
        string reason;
        decimal? describedStop = null;
        decimal? describedTake = null;
        if (nearMiss)
        {
            var block = NearMissGate.BlockReason(_options, definition.Template, bot.Mode);
            if (block is not null)
            {
                bot.LastError = block;
                return;
            }

            var books = await LoadNearMissBooksAsync(bot, cycleKlines, cancellationToken);
            signalType = ContextualPriceActionSignals.AtLastClosed(
                StrategyTemplateKeys.NearMissHypothesisId(definition.Template),
                books,
                out reason);
        }
        else if (StrategyTemplateKeys.IsCrossSectionalReversal(definition.Template))
        {
            var block = CrossSectionalReversalGate.BlockOrders(_options, definition.Template, bot.Mode);
            if (block is not null)
            {
                bot.LastError = block;
                return;
            }

            if (bot.Timeframe != Timeframe.FifteenMinutes)
            {
                bot.LastError = "Cross-sectional reversal ranks the BTC 15-minute clock.";
                return;
            }

            var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in book)
            {
                if (row.Quantity > 0m && !string.IsNullOrWhiteSpace(row.Symbol))
                {
                    occupied.Add(row.Symbol);
                }
            }

            if (liveBook is not null)
            {
                foreach (var row in liveBook)
                {
                    if (row.Quantity > 0m && !string.IsNullOrWhiteSpace(row.Symbol))
                    {
                        occupied.Add(row.Symbol);
                    }
                }
            }

            var universe = new List<(string Symbol, IReadOnlyList<MarketCandle> Candles)>();
            foreach (var name in _cache.GetKlineSymbols(Timeframe.FifteenMinutes))
            {
                var series = _cache.GetKlines(name, Timeframe.FifteenMinutes);
                if (series.Count > 0)
                {
                    universe.Add((name, series));
                }
            }

            var decision = CrossSectionalLiveBook.Decide(
                definition.Template,
                bot.Symbol,
                _options,
                universe,
                occupied,
                position is not null);
            if (decision.Signal is SignalType.NoAction)
            {
                RememberFlatCandle(bot, candles);
                bot.LastError = decision.Reason;
                return;
            }

            signalType = decision.Signal;
            reason = decision.Reason;
        }
        else if (StrategyTemplateKeys.IsTopTraderContrarian(definition.Template))
        {
            if (bot.Timeframe != Timeframe.OneHour)
            {
                bot.LastError = "Top-trader contrarian ranks the 1h clock.";
                return;
            }

            _topTraderRanks.Want(_clock.UtcNow);
            var ranking = _topTraderRanks.Latest;
            var quote = ObservationStrategies.TopTraderDecision(bot.Symbol, candles, position is not null, position?.OpenedAt, ranking);
            if (quote.Signal is SignalType.NoAction)
            {
                var waiting = position is null
                    && ObservationStrategies.IsDecisionHour(candles[^1], ObservationStrategies.TopTraderStepHours)
                    && ranking?.At != candles[^1].CloseTime.AddMilliseconds(1);
                if (!waiting)
                {
                    RememberFlatCandle(bot, candles);
                }

                bot.LastError = quote.Reason;
                return;
            }

            signalType = quote.Signal;
            reason = quote.Reason;
            describedStop = quote.SuggestedStop;
            describedTake = quote.SuggestedTakeProfit;
        }
        else if (StrategyTemplateKeys.IsCompressionBreakout(definition.Template))
        {
            if (bot.Timeframe != Timeframe.OneHour)
            {
                bot.LastError = "Compression breakout runs on the 1h clock.";
                return;
            }

            _compressionCrowds.Want(_clock.UtcNow);
            var quote = ObservationStrategies.CompressionDecision(candles, position is not null, position?.OpenedAt, _compressionCrowds.Latest);
            if (quote.Signal is SignalType.NoAction)
            {
                if (quote.Reason != ObservationStrategies.CompressionCrowdNotReady)
                {
                    RememberFlatCandle(bot, candles);
                }

                bot.LastError = quote.Reason;
                return;
            }

            signalType = quote.Signal;
            reason = quote.Reason;
            describedStop = quote.SuggestedStop;
            describedTake = quote.SuggestedTakeProfit;
        }
        else
        {
            var templateKey = TemplateKey(bot);
            var inputs = await CycleMarketInputsAsync(templateKey, bot.Symbol, bot.Timeframe, candles, cancellationToken);
            var futures = StrategyMarketContext.Futures(candles, inputs);
            IReadOnlyDictionary<string, IReadOnlyList<MarketCandle>>? peers = null;
            if (StrategyTemplateKeys.CanonicalId(templateKey) == StrategyTemplateKeys.MomentumRelativeStrengthNew)
            {
                var peerBook = new Dictionary<string, IReadOnlyList<MarketCandle>>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in _cache.GetKlineSymbols(bot.Timeframe))
                {
                    var series = _cache.GetKlines(name, bot.Timeframe);
                    if (series.Count > 0)
                    {
                        peerBook[name] = series;
                    }
                }

                if (!peerBook.ContainsKey(bot.Symbol))
                {
                    peerBook[bot.Symbol] = candles;
                }

                peers = peerBook;
            }

            var context = new StrategyContext
            {
                ClosedCandles = candles,
                CurrentPrice = lastPrice,
                HasOpenPosition = position is not null,
                AverageEntryPrice = position?.AverageEntryPrice,
                PositionSide = position?.Side ?? PositionSide.Long,
                PositionOpenedAt = position?.OpenedAt,
                ProtectiveStopPrice = position?.StopLossPrice is > 0m ? position.StopLossPrice : null,
                Symbol = bot.Symbol,
                HigherTimeframeCache = StrategyMarketContext.HigherTimeframeCache(inputs),
                OpenInterest = futures.OpenInterest,
                FundingRate = futures.FundingRate,
                MarkPrice = futures.MarkPrice,
                IndexPrice = futures.IndexPrice,
                NormalizedBasis = futures.NormalizedBasis,
                PeerCandles = peers
            };
            var quote = _strategy.EvaluateDetailAt(definition, context, new CausalIndicatorCache(candles), candles.Count - 1);
            signalType = quote.Signal;
            reason = quote.Reason;
            describedStop = quote.SuggestedStop;
            describedTake = quote.SuggestedTakeProfit;
        }

        var lastCandle = candles[^1];
        var clientOrderId = CandleIdempotency.Key(bot.Id, lastCandle.OpenTime, bot.Mode == TradingMode.Live);
        var correlationId = _correlation.GetOrCreate();

        if (signalType is SignalType.NoAction or SignalType.Hold)
        {
            if (position is null)
            {
                RememberFlatCandle(bot, candles);
            }
            else if (signalType == SignalType.Hold
                && describedStop is > 0m
                && StrategyTemplateKeys.LocksStrategyStop(definition.Template))
            {
                await RatchetOpenProtectionAsync(bot, running, book, position, lastPrice, symbol, cancellationToken, describedStop);
            }

            if (bot.LastError is null || !bot.LastError.Contains("protection is incomplete", StringComparison.Ordinal))
            {
                bot.LastError = reason;
            }

            return;
        }

        if (_state.TryMarkSignaled(bot.Id, lastCandle.OpenTime))
        {
            await _store.AddSignalAsync(new Signal
            {
                BotId = bot.Id,
                StrategyId = bot.StrategyVersion.StrategyId,
                StrategyVersionId = bot.StrategyVersionId,
                Symbol = bot.Symbol,
                Timeframe = bot.Timeframe,
                SignalType = signalType,
                Price = lastPrice,
                Timestamp = lastCandle.CloseTime,
                Reason = reason,
                MetadataJson = nearMiss ? NearMissMetadata(definition.Template ?? "", lastCandle.CloseTime) : null,
                CorrelationId = correlationId
            }, cancellationToken);
        }

        if (await _store.HasClientOrderAsync(clientOrderId, cancellationToken))
        {
            RememberFlatCandle(bot, candles);
            bot.LastError = "Signal already executed for this candle.";
            return;
        }

        var usdt = await _store.GetOrCreateBalanceAsync(
            bot.ExchangeAccountId,
            null,
            "USDT",
            TradingMode.Live,
            0m,
            cancellationToken);
        var btc = await _store.GetOrCreateBalanceAsync(
            bot.ExchangeAccountId,
            null,
            symbol?.BaseAsset ?? "BTC",
            TradingMode.Live,
            0m,
            cancellationToken);

        var connector = _connectors.Create(bot.Mode, bot.ExchangeAccountId);
        book = (await _store.GetOpenPositionsForModeAsync(bot.Mode, cancellationToken)).ToList();
        var unrealized = book.Sum(p => p.UnrealizedPnL);
        decimal equityUsdt;
        decimal availableUsdt;
        if (bot.Mode == TradingMode.Live)
        {
            var live = _live.Current;
            availableUsdt = live.UsdtFree ?? live.FuturesUsdt;
            if (availableUsdt <= 0m)
            {
                var liveBalances = await connector.GetBalancesAsync(cancellationToken);
                availableUsdt = liveBalances.FirstOrDefault(b => b.Asset == "USDT")?.Free ?? 0m;
            }

            var liveUnrealized = live.OpenPositions.Sum(p => p.UnrealizedPnL);
            equityUsdt = live.FuturesEquity > 0m
                ? live.FuturesEquity
                : availableUsdt + liveUnrealized;
        }
        else
        {
            availableUsdt = usdt.Free;
            equityUsdt = usdt.Free + usdt.Locked + unrealized;
        }

        var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var profile = bot.RiskProfile
            ?? await _store.GetConservativeRiskAsync(cancellationToken);
        if (StrategyTemplateKeys.IsCrossSectionalReversal(definition.Template))
        {
            profile = CrossSectionalRiskBook.Overlay(profile, _options.CrossSectionalReversal);
        }
        var openLoss = Math.Min(0m, bot.Mode == TradingMode.Live ? _live.Current.OpenPositions.Sum(p => p.UnrealizedPnL) : unrealized);
        var accountDaily = await _store.SumClosedPnLSinceForModeAsync(bot.Mode, dayStart, cancellationToken) + openLoss;
        var accountWeekly = await _store.SumClosedPnLSinceForModeAsync(bot.Mode, WeekStart(now), cancellationToken) + openLoss;
        decimal? drawdown = null;
        if (bot.Mode == TradingMode.Live)
        {
            var (peak, lastPointAt) = await _store.GetEquityPeakAsync(
                bot.ExchangeAccountId,
                TradingMode.Live,
                now.AddDays(-Math.Max(1, _options.EquityPeakLookbackDays)),
                cancellationToken);
            drawdown = DrawdownPercent(peak, lastPointAt, equityUsdt, now);
        }
        var strategyId = bot.StrategyVersion.StrategyId;
        var strategyBotIds = running
            .Where(peer => peer.StrategyVersion.StrategyId == strategyId)
            .Select(peer => peer.Id)
            .ToHashSet();
        var strategyVersionIds = running
            .Where(peer => peer.StrategyVersion.StrategyId == strategyId)
            .Select(peer => peer.StrategyVersionId)
            .ToHashSet();
        foreach (var row in book)
        {
            if (row.Bot?.StrategyVersion?.StrategyId != strategyId)
            {
                continue;
            }

            strategyBotIds.Add(row.BotId);
            strategyVersionIds.Add(row.Bot.StrategyVersionId);
        }

        var strategyBook = IsolatedOccupancy.OccupiedByStrategy(book, strategyId, strategyBotIds, strategyVersionIds);
        var openRisk = IsolatedOccupancy.PlannedRiskPercent(strategyBook, availableUsdt);
        var streak = await _store.GetLossStreakForModeAsync(bot.Mode, cancellationToken);
        var exchangeCap = 0m;
        try
        {
            exchangeCap = await connector.GetMaxIsolatedLeverageAsync(bot.Symbol, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read Isolated leverage cap for {Symbol}", bot.Symbol);
        }

        var snapshot = new RiskSnapshot
        {
            Equity = equityUsdt,
            AvailableBalance = availableUsdt,
            DailyRealizedPnL = await _store.SumClosedPnLSinceAsync(bot.Id, dayStart, cancellationToken),
            Symbol = bot.Symbol,
            Price = lastPrice,
            AccountDailyPnL = accountDaily,
            AccountWeeklyPnL = accountWeekly,
            DrawdownPercent = drawdown,
            SymbolAlreadyOpen = IsolatedOccupancy.IsCoinBusy(
                bot.Symbol,
                book,
                bot.Mode == TradingMode.Live ? _live.Current.OpenPositions : null,
                bot.Mode == TradingMode.Live && IsolatedOccupancy.HasFreshFuturesBook(_live.Current)
                    ? _live.Current.OpenOrders
                    : null,
                bot.Mode == TradingMode.Live && IsolatedOccupancy.HasFreshFuturesBook(_live.Current),
                now),
            OpenPositionCount = bot.Mode == TradingMode.Live
                ? IsolatedOccupancy.UsedSlots(_strategySlots, strategyId)
                : IsolatedOccupancy.UniqueCoinsForStrategy(
                    book,
                    strategyId,
                    null,
                    false,
                    now,
                    strategyBotIds,
                    strategyVersionIds),
            OpenRiskPercent = openRisk,
            ConsecutiveLosses = streak.ConsecutiveLosses,
            LastLossAt = streak.LastLossAt,
            MarketDataAgeMs = MarketDataAge.Milliseconds(
                _clock.UtcNow,
                _cyclePriceAt.TryGetValue(bot.Symbol, out var priceAt) ? priceAt : null,
                lastCandle.CloseTime,
                bot.Timeframe.ToDuration()),
            Sizing = new RiskSizingHints
            {
                StepSize = symbol?.StepSize ?? 0m,
                MinQuantity = symbol?.MinQuantity ?? 0m,
                MinNotional = symbol?.MinNotional ?? 0m,
                QuantityPrecision = PortfolioRisk.EffectiveQuantityPrecision(
                    symbol?.QuantityPrecision ?? 0,
                    symbol?.StepSize ?? 0m),
                ExchangeMaxLeverage = exchangeCap,
                TakerFeePercent = bot.Mode == TradingMode.Live ? 0m : RiskEngine.DefaultTakerFeePercent,
                SlippagePercent = bot.Mode == TradingMode.Live ? 0m : RiskEngine.DefaultSlippagePercent
            }
        };

        if (position is not null)
        {
            var opposite = (position.Side == PositionSide.Long && signalType == SignalType.Sell)
                || (position.Side == PositionSide.Short && signalType == SignalType.Buy);
            var flatten = signalType is SignalType.Exit || opposite;
            if (flatten
                && bot.Mode == TradingMode.Live
                && await LiveEntryBotAsync(position, cancellationToken) is { } opener
                && opener != bot.Id)
            {
                bot.LastError =
                    $"Exit signal ignored. Another bot opened {position.Symbol}. That bot manages its exit; SL/TP stay on Binance.";
                _logger.LogWarning(
                    "Bot {BotId} did not close {Symbol}: the entry was placed by bot {OpenerId}. Signal: {Reason}",
                    bot.Id,
                    position.Symbol,
                    opener,
                    reason);
                return;
            }

            if (flatten && await CloseInFlightAsync(bot, position, cancellationToken))
            {
                bot.LastError = $"A close for {position.Symbol} is already in flight. Waiting for Binance to confirm it before sending another.";
                return;
            }

            if (flatten)
            {
                await ClosePositionAsync(position.Id, cancellationToken);
                if (signalType is SignalType.Exit)
                {
                    bot.LastError = reason;
                    return;
                }

                position = null;
            }
            else
            {
                bot.LastError = reason;
                return;
            }
        }

        if (signalType is not (SignalType.Buy or SignalType.Sell))
        {
            bot.LastError = reason;
            return;
        }

        if (!priceTradable)
        {
            bot.LastError = $"{bot.Symbol} has no last price. The coin is not trading, so no new order was sent.";
            return;
        }

        if (StrategyTemplateKeys.IsProductionNew(definition.Template))
        {
            var blocked = ProductionNewGate.EntryBlock(_options.ProductionNew, definition.Template, bot.Mode == TradingMode.Live);
            if (blocked is not null)
            {
                bot.LastError = blocked;
                return;
            }
        }

        if (bot.Mode == TradingMode.Live)
        {
            var maxAge = TimeSpan.FromSeconds(Math.Max(1, _options.ReconciliationMaxAgeSeconds));
            var filtersReady = symbol is { StepSize: > 0m, MinQuantity: > 0m, MinNotional: > 0m, TickSize: > 0m };
            var blocked = _reconciliation.BlockReason is not null
                || await _store.HasUnresolvedEntryAsync(bot.Id, bot.Symbol, cancellationToken);
            var gate = LiveEntryGate.Block(new LiveEntryFacts(
                bot.Mode,
                _options.EntriesEnabled,
                _options.KillSwitchEnabled,
                _reconciliation.IsFresh(_clock.UtcNow, maxAge) && IsolatedOccupancy.HasFreshFuturesBook(_live.Current),
                blocked,
                bot.StrategyVersion.Strategy?.IsEnabled == true,
                true,
                filtersReady,
                false,
                _options.VenueKind));
            if (gate is not null)
            {
                bot.LastError = gate;
                return;
            }
        }

        if (!claimed.Add(claimKey))
        {
            bot.LastError = nearMiss
                ? $"RejectedSameSymbol Isolated {bot.Symbol} is already occupied. This bot will not enter."
                : $"Isolated {bot.Symbol} is already occupied. This bot will not enter.";
            return;
        }

        snapshot = snapshot with { Side = signalType == SignalType.Sell ? PositionSide.Short : PositionSide.Long };
        var observation = StrategyTemplateKeys.IsObservation(definition.Template);
        if ((StrategyTemplateKeys.IsFlatRange(definition.Template) || observation) && describedStop is decimal stop && lastPrice > 0m)
        {
            var stopPct = Math.Abs(lastPrice - stop) / lastPrice * 100m;
            var takePct = describedTake is decimal take
                ? Math.Abs(take - lastPrice) / lastPrice * 100m
                : profile.TakeProfitPercent;
            var longSide = signalType == SignalType.Buy;
            var stopSide = longSide ? stop < lastPrice : stop > lastPrice;
            var takeSide = describedTake is not decimal lockedTake
                || (longSide ? lockedTake > lastPrice : lockedTake < lastPrice);
            if (!stopSide || !takeSide || stopPct <= 0m || takePct <= 0m)
            {
                bot.LastError = "The strategy stop and take profit do not sit on the right sides of price.";
                return;
            }

            if (StrategyTemplateKeys.IsFlatRange(definition.Template)
                && (stopPct < FlatRangeStrategy.MinStopPercent || takePct <= stopPct))
            {
                bot.LastError = "Flat range stop and take profit no longer sit on the right sides of price.";
                return;
            }

            if (observation && (stopPct < ObservationStrategies.MinStopPercent * 0.5m || takePct <= stopPct))
            {
                bot.LastError = "Observation stop and take profit no longer sit on the right sides of price.";
                return;
            }

            var bookStop = profile.StopLossPercent;
            profile = FlatRangeRisk(profile, stopPct, takePct);
            var hints = snapshot.Sizing ?? new RiskSizingHints();
            if (bookStop > stopPct)
            {
                hints = hints with { SizingStopLossPercent = bookStop };
            }

            snapshot = snapshot with
            {
                Sizing = hints with
                {
                    MaxMarginUsdt = StrategyTemplateKeys.Normalize(definition.Template) == StrategyTemplateKeys.ObsShockFade
                        ? ObservationStrategies.ShockFadeMaxEntryMarginUsdt
                        : observation
                            ? ObservationStrategies.MaxEntryMarginUsdt
                            : FlatRangeStrategy.MaxEntryMarginUsdt
                }
            };
        }
        else if (StrategyTemplateKeys.IsFlatRange(definition.Template))
        {
            bot.LastError = "Flat range did not lock a stop and a take profit.";
            return;
        }
        else if (observation)
        {
            bot.LastError = "Observation strategy did not lock a stop and a take profit.";
            return;
        }
        else if (StrategyTemplateKeys.LocksStrategyStop(definition.Template))
        {
            if (describedStop is not decimal strategyStop || lastPrice <= 0m)
            {
                bot.LastError = "The strategy did not provide its ATR stop.";
                return;
            }

            var stopPct = Math.Abs(lastPrice - strategyStop) / lastPrice * 100m;
            var longSide = signalType == SignalType.Buy;
            if (stopPct <= 0m || (longSide ? strategyStop >= lastPrice : strategyStop <= lastPrice))
            {
                bot.LastError = "The strategy stop is on the wrong side of price.";
                return;
            }

            if (stopPct > profile.StopLossPercent)
            {
                bot.LastError = $"The strategy stop is {stopPct:0.##}% away, wider than the {profile.StopLossPercent:0.##}% ceiling.";
                return;
            }

            profile = FlatRangeRisk(profile, stopPct, profile.TakeProfitPercent);
        }
        else if (StrategyTemplateKeys.IsProductionNew(definition.Template))
        {
            if (describedStop is not decimal productionStop || lastPrice <= 0m)
            {
                bot.LastError = "NO_TRADE: the -new strategy did not provide a protective stop.";
                return;
            }

            var stopPct = Math.Abs(lastPrice - productionStop) / lastPrice * 100m;
            var longSide = signalType == SignalType.Buy;
            if (stopPct <= 0m || (longSide ? productionStop >= lastPrice : productionStop <= lastPrice))
            {
                bot.LastError = "NO_TRADE: the protective stop is on the wrong side of price.";
                return;
            }

            var takePct = describedTake is decimal productionTake
                ? Math.Abs(productionTake - lastPrice) / lastPrice * 100m
                : profile.TakeProfitPercent;
            if (takePct <= 0m)
            {
                bot.LastError = "NO_TRADE: take-profit distance is not positive.";
                return;
            }

            profile = FlatRangeRisk(profile, stopPct, takePct);
            var productionHints = snapshot.Sizing ?? new RiskSizingHints();
            snapshot = snapshot with { Sizing = productionHints with { CostAware = true } };
        }

        var ticker = await BookTickerAsync(bot.Symbol, cancellationToken);
        var spreadBps = EntryMarketGuard.SpreadBps(ticker?.Bid, ticker?.Ask);
        // Impulse Catch and Shock Fade enter on the expansion bar. A 5x range is that signal, so the shared shock cap does not apply.
        var rangeShockLimit = StrategyTemplateKeys.SkipsEntryRangeShock(definition.Template)
            ? 0m
            : _options.MaxEntryRangeShock;
        var marketBlock = EntryMarketGuard.Reject(
            spreadBps,
            EntryMarketGuard.RangeShock(candles.Select(bar => new EntryBar(bar.High, bar.Low, bar.Close)).ToList()),
            _options.MaxEntrySpreadBps,
            rangeShockLimit,
            requireBook: bot.Mode == TradingMode.Live);
        if (marketBlock is not null)
        {
            bot.LastError = nearMiss ? $"{NearMissGate.RejectLabel(marketBlock)} {marketBlock}" : marketBlock;
            return;
        }

        var sizingHints = snapshot.Sizing ?? new RiskSizingHints();
        sizingHints = sizingHints with { SlippagePercent = EntryMarketGuard.SlippagePercent(spreadBps, RiskEngine.DefaultSlippagePercent) };
        if (bot.Mode == TradingMode.Live)
        {
            var takerFee = await connector.GetTakerFeePercentAsync(bot.Symbol, cancellationToken);
            var leverageCeiling = Math.Max(1m, exchangeCap > 0m ? Math.Min(exchangeCap, profile.MaxLeverage) : profile.MaxLeverage);
            var bracket = await connector.GetMaintenanceBracketAsync(bot.Symbol, availableUsdt * leverageCeiling, cancellationToken);
            sizingHints = sizingHints with
            {
                TakerFeePercent = takerFee ?? RiskEngine.DefaultTakerFeePercent,
                MaintenanceMarginRate = bracket?.Rate ?? 0m,
                MaintenanceAmount = bracket?.Amount ?? 0m
            };
        }

        snapshot = snapshot with { Sizing = sizingHints };
        var takerFeePercent = sizingHints.TakerFeePercent > 0m
            ? sizingHints.TakerFeePercent
            : RiskEngine.DefaultTakerFeePercent;
        var costBlock = EntryMarketGuard.RejectRoundTrip(
            profile.TakeProfitPercent,
            takerFeePercent,
            spreadBps,
            RiskEngine.DefaultSlippagePercent * 2m);
        if (costBlock is not null)
        {
            bot.LastError = nearMiss ? $"{NearMissGate.RejectLabel(costBlock)} {costBlock}" : costBlock;
            return;
        }

        var risk = _risk.Evaluate(signalType, profile, snapshot, now);
        if (risk.Decision != RiskDecision.Approved)
        {
            var detail = risk.HaltAccount ? $"Risk Lock. {risk.Reason}" : risk.Reason;
            bot.LastError = nearMiss ? $"{NearMissGate.RejectLabel(risk.Reason)} {detail}" : detail;
            return;
        }

        var quantity = risk.ApprovedQuantity;
        if (quantity <= 0m)
        {
            bot.LastError = "Calculated position size is below exchange minimum and cannot be traded within the configured risk.";
            return;
        }

        // Held until the order below is settled, so a desk cannot enter this coin after the check says it is free.
        using var coin = bot.Mode == TradingMode.Live
            ? await CoinEntryGate.HoldAsync(bot.Symbol, cancellationToken)
            : null;
        if (bot.Mode == TradingMode.Live)
        {
            var riskBlock = RiskLiveGuard.Reject(
                bot.Mode,
                profile,
                new LiveRiskFacts(
                    equityUsdt,
                    openRisk,
                    snapshot.OpenPositionCount,
                    snapshot.SymbolAlreadyOpen ? 1 : 0,
                    snapshot.AccountDailyPnL,
                    profile.RiskPerTradePercent,
                    risk.Plan?.Leverage ?? profile.MaxLeverage,
                    profile.StopLossPercent,
                    quantity,
                    quantity * lastPrice,
                    symbol?.MinQuantity ?? 0m,
                    symbol?.MinNotional ?? 0m,
                    availableUsdt,
                    risk.Plan?.IsolatedMargin ?? 0m,
                    _options.KillSwitchEnabled,
                    streak.ConsecutiveLosses,
                    streak.LastLossAt,
                    now,
                    profile.MaxDrawdownPercent <= 0m || drawdown is not null,
                    accountWeekly,
                    drawdown));
            if (riskBlock is not null)
            {
                bot.LastError = riskBlock;
                return;
            }

            // The snapshot can be older than a desk or hand entry on this coin. An order now would add to that position or close it.
            var held = await HeldOnExchangeNowAsync(connector, bot.Symbol, cancellationToken);
            if (held is not null)
            {
                bot.LastError = held;
                return;
            }

            var leverage = (int)Math.Max(1m, Math.Floor(risk.Plan?.Leverage ?? profile.MaxLeverage));
            await connector.PrepareSymbolRiskAsync(bot.Symbol, MarginMode.Isolated, leverage, cancellationToken);
        }

        if (bot.Mode == TradingMode.Live
            && !IsolatedOccupancy.TryReserveSlot(
                _strategySlots,
                strategyId,
                bot.Symbol,
                profile.MaxSimultaneousPositions))
        {
            bot.LastError = profile.MaxSimultaneousPositions > 0
                ? $"This strategy already has {profile.MaxSimultaneousPositions} open. Waiting for one to close."
                : "This strategy already has its open positions. Waiting for one to close.";
            return;
        }

        await PlaceAndFillAsync(
            bot,
            signalType == SignalType.Sell ? OrderSide.Sell : OrderSide.Buy,
            quantity,
            clientOrderId,
            correlationId,
            usdt,
            btc,
            position,
            lastPrice,
            profile.StopLossPercent,
            cancellationToken,
            plan: risk.Plan);
    }

    /// <summary>Why the coin cannot be entered right now, or null when Binance confirms it has no position and no order. An unreadable book blocks the entry.</summary>
    private async Task<string?> HeldOnExchangeNowAsync(IExchangeConnector connector, string symbol, CancellationToken cancellationToken)
    {
        try
        {
            var open = await connector.GetOpenPositionsAsync(cancellationToken);
            if (open.Any(row => row.Quantity > 0m
                && string.Equals(IsolatedOccupancy.CoinKey(row.Symbol), IsolatedOccupancy.CoinKey(symbol), StringComparison.OrdinalIgnoreCase)))
            {
                return $"Isolated {symbol} was just opened by something else. This bot will not enter.";
            }

            var orders = await connector.GetOpenOrdersAsync(symbol, cancellationToken);
            return orders.Any(row => string.Equals(IsolatedOccupancy.CoinKey(row.Symbol), IsolatedOccupancy.CoinKey(symbol), StringComparison.OrdinalIgnoreCase))
                ? $"Isolated {symbol} already has an open order on Binance. This bot will not enter."
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not confirm {Symbol} is flat before the entry. No order was sent.", symbol);
            return $"Binance did not confirm that {symbol} is flat. No order was sent.";
        }
    }

    private async Task<Dictionary<string, CausalIndicatorCache>> LoadNearMissBooksAsync(
        Bot bot,
        Dictionary<string, IReadOnlyList<MarketCandle>> cycleKlines,
        CancellationToken cancellationToken)
    {
        var books = new Dictionary<string, CausalIndicatorCache>(StringComparer.OrdinalIgnoreCase);
        foreach (var timeframe in new[]
        {
            Timeframe.OneMinute,
            Timeframe.ThreeMinutes,
            Timeframe.FiveMinutes,
            Timeframe.FifteenMinutes,
            Timeframe.OneHour
        })
        {
            var rows = await GetCycleKlinesAsync(bot.Symbol, timeframe, cycleKlines, cancellationToken, limit: 500);
            books[timeframe.ToBinanceInterval()] = new CausalIndicatorCache(rows);
        }

        return books;
    }

    private static string? NearMissHypothesis(Bot bot) => BlankToNull(StrategyTemplateKeys.NearMissHypothesisId(TemplateKey(bot)));

    private static string? NearMissFamily(Bot bot) => BlankToNull(StrategyTemplateKeys.NearMissFamily(TemplateKey(bot)));

    private static string TemplateKey(Bot bot)
    {
        var key = bot.StrategyVersion?.Strategy?.TemplateKey;
        if (!string.IsNullOrWhiteSpace(key))
        {
            return key;
        }

        return bot.StrategyVersion?.DefinitionJson is { Length: > 0 } json
            ? StrategyTemplates.Read(json).TemplateKey
            : "";
    }

    private static string? BlankToNull(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string NearMissMetadata(string template, DateTimeOffset signalTime)
    {
        var hypothesis = StrategyTemplateKeys.NearMissHypothesisId(template);
        var family = StrategyTemplateKeys.NearMissFamily(template);
        return $"{{\"status\":\"NEAR_MISS\",\"hypothesisId\":\"{hypothesis}\",\"strategyFamily\":\"{family}\",\"signalTime\":\"{signalTime:O}\"}}";
    }

}
