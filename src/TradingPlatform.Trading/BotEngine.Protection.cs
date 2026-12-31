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
    private readonly record struct OverlayProtectResult(Position? Position, bool Handled);

    private static bool HasWorkingProtection(IReadOnlyList<LiveOpenOrder> orders, string symbol, bool stop) =>
        orders.Any(row =>
            string.Equals(row.Symbol, symbol, StringComparison.OrdinalIgnoreCase)
            && (stop ? LiveProtectivePrices.IsStopOrder(row.Type) : LiveProtectivePrices.IsTakeOrder(row.Type)));

    private async Task LoadOutsideBookAsync(CancellationToken cancellationToken)
    {
        _outsideBook.Clear();
        var live = _live.Current;
        var open = live.OpenPositions.Where(row => row.Quantity > 0m).Select(row => row.Symbol).ToArray();
        if (open.Length == 0)
        {
            return;
        }

        var marks = new List<ExternalBook.OutsideMark>();
        foreach (var order in live.OpenOrders)
        {
            ExternalBook.Note(marks, order.Symbol, order.ClientOrderId, order.Type, order.Status, order.CreatedAt, order.Side);
        }

        marks.AddRange(await _store.GetOutsideBookMarksAsync(open, _clock.UtcNow - ExternalBook.OpenMarkLookback, cancellationToken));
        var claims = await _store.GetStrategyEntryClaimsAsync(open, cancellationToken);
        var book = await _store.GetOpenPositionsForModeAsync(TradingMode.Live, cancellationToken);
        foreach (var remote in live.OpenPositions.Where(row => row.Quantity > 0m))
        {
            var key = IsolatedOccupancy.CoinKey(remote.Symbol);
            var botEntryAt = OpenEntryProof.ClaimedAt(claims, key);
            foreach (var row in book.Where(row =>
                row.Quantity > 0m
                && string.Equals(IsolatedOccupancy.CoinKey(row.Symbol), key, StringComparison.OrdinalIgnoreCase)))
            {
                botEntryAt ??= await OpenEntryProof.TradeOpenedAtAsync(_store, row.BotId, key, row.OpenedAt, remote.Side, cancellationToken);
            }

            if (!ExternalBook.BotKeepsOpen(botEntryAt, key, remote.Side, marks))
            {
                _outsideBook.Add(key);
            }
        }
    }

    private static void ReleaseOutsidePosition(Position? position, DateTimeOffset now)
    {
        if (position is null || position.Quantity <= 0m)
        {
            return;
        }

        position.Quantity = 0m;
        position.UnrealizedPnL = 0m;
        position.ClosedAt = now;
    }

    private async Task ProtectOpenPositionsAsync(
        IReadOnlyList<Bot> running,
        IReadOnlyDictionary<string, RankedUsdtSpotSymbol> cycleFilters,
        CancellationToken cancellationToken)
    {
        var live = _live.Current;
        if (!IsolatedOccupancy.HasFreshFuturesBook(live))
        {
            return;
        }

        var book = (await _store.GetOpenPositionsForModeAsync(TradingMode.Live, cancellationToken)).ToList();
        foreach (var remote in live.OpenPositions.Where(row => row.Quantity > 0m))
        {
            if (_outsideBook.Contains(IsolatedOccupancy.CoinKey(remote.Symbol)))
            {
                continue;
            }

            if (HasWorkingProtection(live.OpenOrders, remote.Symbol, stop: true)
                && HasWorkingProtection(live.OpenOrders, remote.Symbol, stop: false))
            {
                continue;
            }

            var owned = book.Any(row =>
                row.Quantity > 0m
                && string.Equals(row.Symbol, remote.Symbol, StringComparison.OrdinalIgnoreCase));
            if (!owned)
            {
                continue;
            }

            var owner = IsolatedOccupancy.PickLiveOwner(remote.Symbol, running, book, TradingMode.Live);
            if (owner is null)
            {
                continue;
            }

            var position = book.FirstOrDefault(row =>
                row.BotId == owner.Id
                && row.Quantity > 0m
                && string.Equals(row.Symbol, remote.Symbol, StringComparison.OrdinalIgnoreCase));
            var market = await ResolveSymbolFiltersAsync(remote.Symbol, cycleFilters, cancellationToken);
            var price = remote.MarkPrice > 0m ? remote.MarkPrice : position?.CurrentPrice ?? 0m;
            try
            {
                var protectedRow = await EnsureLiveOverlayProtectionAsync(
                    owner,
                    running,
                    book,
                    position,
                    price,
                    market,
                    cancellationToken);
                if (protectedRow.Position is not null && book.All(row => row.Id != protectedRow.Position.Id))
                {
                    book.Add(protectedRow.Position);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                owner.LastError = ex.Message;
                _logger.LogError(ex, "Could not place protection for {Symbol}", remote.Symbol);
            }
        }
    }

    private async Task<OverlayProtectResult> EnsureLiveOverlayProtectionAsync(
        Bot bot,
        IReadOnlyList<Bot> running,
        IReadOnlyList<Position> book,
        Position? position,
        decimal lastPrice,
        Symbol? market,
        CancellationToken cancellationToken)
    {
        if (_outsideBook.Contains(IsolatedOccupancy.CoinKey(bot.Symbol)))
        {
            return new OverlayProtectResult(null, true);
        }

        if (bot.Mode != TradingMode.Live || !IsolatedOccupancy.IsOwner(bot, running, book))
        {
            return new OverlayProtectResult(position, false);
        }

        var live = _live.Current;
        if (!IsolatedOccupancy.HasFreshFuturesBook(live))
        {
            return new OverlayProtectResult(position, false);
        }

        var overlay = live.OpenPositions.FirstOrDefault(row =>
            row.Quantity > 0m
            && string.Equals(row.Symbol, bot.Symbol, StringComparison.OrdinalIgnoreCase));
        if (overlay is null)
        {
            return new OverlayProtectResult(position, false);
        }

        var hasStop = HasWorkingProtection(live.OpenOrders, bot.Symbol, stop: true);
        var hasTake = HasWorkingProtection(live.OpenOrders, bot.Symbol, stop: false);
        if (position is not null && hasStop)
        {
            _state.ClearProtectionFailure(position.Id);
        }

        if (position is not null && hasStop && hasTake)
        {
            return new OverlayProtectResult(position, false);
        }

        var overlaySide = overlay.Side is "Short" or "Sell" ? PositionSide.Short : PositionSide.Long;
        if (position is null)
        {
            var claims = await _store.GetStrategyEntryClaimsAsync([bot.Symbol], cancellationToken);
            var mine = claims.Any(claim =>
                claim.BotId == bot.Id
                && string.Equals(IsolatedOccupancy.CoinKey(claim.Symbol), IsolatedOccupancy.CoinKey(bot.Symbol), StringComparison.OrdinalIgnoreCase));
            if (!mine)
            {
                bot.LastError = ExternalBook.StandDown;
                return new OverlayProtectResult(null, true);
            }

            if (StrategyAtCap(bot, running, book))
            {
                var written = bot.RiskProfile?.MaxSimultaneousPositions ?? 0;
                bot.LastError = written > 0
                    ? $"This strategy already has {written} open. Waiting for one to close."
                    : "This strategy already has its open positions. Waiting for one to close.";
                return new OverlayProtectResult(null, true);
            }

            position = new Position
            {
                Bot = bot,
                BotId = bot.Id,
                Symbol = bot.Symbol,
                Side = overlaySide,
                Quantity = overlay.Quantity,
                AverageEntryPrice = overlay.EntryPrice,
                CurrentPrice = overlay.MarkPrice > 0m ? overlay.MarkPrice : lastPrice,
                UnrealizedPnL = overlay.UnrealizedPnL,
                RealizedPnL = 0m,
                OpenedAt = _clock.UtcNow
            };
            await _store.AddPositionAsync(position, cancellationToken);
            IsolatedOccupancy.AddSlot(_strategySlots, bot.StrategyVersion?.StrategyId ?? Guid.Empty, bot.Symbol);
            _logger.LogWarning(
                "Recorded exchange position {Symbol} for bot {BotId} before placing protection. No fill was written.",
                bot.Symbol,
                bot.Id);
        }

        var profile = bot.RiskProfile ?? await _store.GetConservativeRiskAsync(cancellationToken);
        decimal slPrice;
        decimal tpPrice;
        try
        {
            (slPrice, tpPrice) = LiveProtectivePrices.FromEntry(
                position.AverageEntryPrice > 0m ? position.AverageEntryPrice : overlay.EntryPrice,
                profile.StopLossPercent,
                profile.TakeProfitPercent,
                market?.TickSize ?? 0m,
                overlaySide);
            var tick = market?.TickSize ?? 0m;
            var entry = position.AverageEntryPrice > 0m ? position.AverageEntryPrice : overlay.EntryPrice;
            var keptStop = ProtectiveRatchet.KeepTighterStop(overlaySide, lastPrice, slPrice, position.StopLossPrice, tick);
            if (keptStop > 0m)
            {
                slPrice = keptStop;
            }

            tpPrice = ProtectiveRatchet.OpeningTake(TemplateKey(bot), overlaySide, entry, slPrice, tpPrice, lastPrice, tick);
            if (!ProtectiveRatchet.RestoresBookTake(TemplateKey(bot)))
            {
                var storedTake = overlaySide == PositionSide.Short
                    ? Math.Max(position.TakeProfitPrice, LiveProtectivePrices.RoundToTick(entry * LiveProtectivePrices.ShortTakeFloor, tick, down: true))
                    : position.TakeProfitPrice;
                var keptTake = ProtectiveRatchet.KeepFurtherTake(overlaySide, lastPrice, tpPrice, storedTake, tick);
                if (keptTake > 0m)
                {
                    tpPrice = keptTake;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not recompute Isolated SL/TP for overlay {Symbol}", bot.Symbol);
            return new OverlayProtectResult(position, false);
        }

        var entryPrice = position.AverageEntryPrice > 0m ? position.AverageEntryPrice : overlay.EntryPrice;
        position.StopLossPrice = slPrice;
        position.TakeProfitPrice = tpPrice;
        if (entryPrice > 0m)
        {
            position.StopLossPercent = Math.Abs(slPrice - entryPrice) / entryPrice * 100m;
            position.TakeProfitPercent = Math.Abs(tpPrice - entryPrice) / entryPrice * 100m;
        }
        else
        {
            position.StopLossPercent = profile.StopLossPercent;
            position.TakeProfitPercent = profile.TakeProfitPercent;
        }
        var connector = _connectors.Create(bot.Mode, bot.ExchangeAccountId);
        var correlationId = _correlation.GetOrCreate();
        var stops = await AttachLiveProtectiveStopsAsync(
            bot,
            connector,
            slPrice,
            tpPrice,
            overlaySide,
            cancellationToken,
            replaceStop: !hasStop,
            replaceTake: !hasTake);
        await PersistProtectiveOrdersAsync(
            bot,
            overlaySide == PositionSide.Short ? OrderSide.Buy : OrderSide.Sell,
            slPrice,
            tpPrice,
            position.Quantity,
            correlationId,
            stops,
            cancellationToken);
        await _store.SaveChangesAsync(cancellationToken);
        if (stops.StopPlaced)
        {
            _state.ClearProtectionFailure(position.Id);
        }

        if (stops.StopPlaced && stops.TakePlaced)
        {
            bot.LastError = hasStop || hasTake
                ? $"Live Isolated {bot.Symbol} missing protection placed. SL {slPrice} / TP {tpPrice}."
                : $"Live Isolated {bot.Symbol} had no working SL/TP. Placed SL {slPrice} / TP {tpPrice}.";
            return new OverlayProtectResult(position, false);
        }

        if (!stops.HasWorkingStop
            && await FlattenAfterRepeatedProtectionFailureAsync(bot, position, $"stop {slPrice} failed: {stops.StopError}", cancellationToken))
        {
            return new OverlayProtectResult(position, true);
        }

        bot.LastError =
            $"Live Isolated {bot.Symbol} protection is incomplete. SL {(stops.StopPlaced ? "working" : stops.StopError)} / TP {(stops.TakePlaced ? "working" : stops.TakeError)}. The missing order will be retried. The strategy can still close the position.";
        _logger.LogCritical(
            "Live Isolated {Symbol} has no working STOP for bot {BotId}: {Error}. Strategy exit still runs; the missing order will be retried while the position stays open.",
            bot.Symbol,
            bot.Id,
            stops.StopError);
        return new OverlayProtectResult(position, false);
    }

    private async Task<ProtectiveStopsResult> AttachLiveProtectiveStopsAsync(
        Bot bot,
        IExchangeConnector connector,
        decimal stop,
        decimal take,
        PositionSide side,
        CancellationToken cancellationToken,
        bool replaceStop = true,
        bool replaceTake = true,
        bool acceptExisting = true)
    {
        if (!replaceStop && !replaceTake)
        {
            return new ProtectiveStopsResult(true, true);
        }

        var stopId = LiveProtectivePrices.StopClientOrderId(bot.Id);
        var takeId = LiveProtectivePrices.TakeClientOrderId(bot.Id);
        var previousStop = replaceStop ? ListedTrigger(bot.Symbol, stopId, stop: true) : 0m;
        if (replaceStop && LiveProtectivePrices.ListedByClientId(_live.Current.OpenOrders, stopId))
        {
            await connector.CancelOrderAsync(bot.Symbol, stopId, null, cancellationToken);
            await MarkProtectiveCancelledAsync(stopId, cancellationToken);
            ForgetWorkingProtection(stopId);
        }

        if (replaceTake && LiveProtectivePrices.ListedByClientId(_live.Current.OpenOrders, takeId))
        {
            await connector.CancelOrderAsync(bot.Symbol, takeId, null, cancellationToken);
            await MarkProtectiveCancelledAsync(takeId, cancellationToken);
            ForgetWorkingProtection(takeId);
        }

        var closeSide = side == PositionSide.Short ? OrderSide.Buy : OrderSide.Sell;
        var wantStop = replaceStop && stop > 0m;
        var wantTake = replaceTake && take > 0m;
        var placed = await connector.PlaceClosePositionStopsAsync(
            bot.Symbol,
            closeSide,
            stop,
            take,
            stopId,
            takeId,
            cancellationToken,
            placeStop: wantStop,
            placeTake: wantTake,
            acceptExisting: acceptExisting);
        var stopPlaced = !replaceStop || (stop > 0m && placed.StopPlaced);
        var takePlaced = !replaceTake || (take > 0m && placed.TakePlaced);
        var stopError = placed.StopError;
        var takeError = placed.TakeError;
        for (var attempt = 1; attempt < Math.Max(1, _options.ProtectionRetryAttempts) && ((wantStop && !stopPlaced) || (wantTake && !takePlaced)); attempt++)
        {
            if (ProtectiveOrderMath.IsNoOpenPosition(stopError) || ProtectiveOrderMath.IsNoOpenPosition(takeError))
            {
                break;
            }

            if (_options.ProtectionRetryDelayMs > 0)
            {
                await Task.Delay(_options.ProtectionRetryDelayMs * attempt, cancellationToken);
            }

            var retry = await connector.PlaceClosePositionStopsAsync(
                bot.Symbol,
                closeSide,
                stop,
                take,
                stopId,
                takeId,
                cancellationToken,
                placeStop: wantStop && !stopPlaced,
                placeTake: wantTake && !takePlaced,
                acceptExisting: acceptExisting);
            if (wantStop && !stopPlaced)
            {
                stopPlaced = retry.StopPlaced;
                stopError = retry.StopError;
            }

            if (wantTake && !takePlaced)
            {
                takePlaced = retry.TakePlaced;
                takeError = retry.TakeError;
            }
        }

        if (stopPlaced && stop > 0m)
        {
            NoteWorkingProtection(bot.Symbol, stopId, "STOP_MARKET", stop);
        }

        if (takePlaced && take > 0m)
        {
            NoteWorkingProtection(bot.Symbol, takeId, "TAKE_PROFIT_MARKET", take);
        }

        var restored = false;
        if (!stopPlaced && previousStop > 0m && previousStop != stop)
        {
            var back = await connector.PlaceClosePositionStopsAsync(
                bot.Symbol,
                closeSide,
                previousStop,
                0m,
                stopId,
                takeId,
                cancellationToken,
                placeStop: true,
                placeTake: false,
                acceptExisting: true);
            restored = back.StopPlaced;
            if (restored)
            {
                NoteWorkingProtection(bot.Symbol, stopId, "STOP_MARKET", previousStop);
                _logger.LogWarning(
                    "New stop {Stop} for {Symbol} bot {BotId} failed; previous stop {Previous} is back on Binance. {Error}",
                    stop,
                    bot.Symbol,
                    bot.Id,
                    previousStop,
                    stopError);
            }
        }

        return new ProtectiveStopsResult(
            stopPlaced,
            takePlaced,
            stopPlaced ? null : stopError ?? "Stop trigger is invalid.",
            takePlaced ? null : takeError ?? "Take-profit trigger is invalid.",
            restored);
    }

    private decimal ListedTrigger(string symbol, string clientOrderId, bool stop)
    {
        foreach (var row in _live.Current.OpenOrders)
        {
            if (string.Equals(row.Symbol, symbol, StringComparison.OrdinalIgnoreCase)
                && string.Equals(row.ClientOrderId, clientOrderId, StringComparison.OrdinalIgnoreCase)
                && (stop ? LiveProtectivePrices.IsStopOrder(row.Type) : LiveProtectivePrices.IsTakeOrder(row.Type))
                && row.Price is > 0m)
            {
                return row.Price.Value;
            }
        }

        return 0m;
    }

    private void NoteWorkingProtection(string symbol, string clientOrderId, string type, decimal trigger)
    {
        if (LiveProtectivePrices.ListedByClientId(_live.Current.OpenOrders, clientOrderId))
        {
            return;
        }

        var live = _live.Current;
        var orders = live.OpenOrders.ToList();
        orders.Add(new LiveOpenOrder(
            symbol,
            "Sell",
            type,
            "NEW",
            0m,
            0m,
            trigger,
            null,
            clientOrderId,
            _clock.UtcNow,
            "Futures"));
        live.OpenOrders = orders;
    }

    private void ForgetWorkingProtection(string clientOrderId)
    {
        var live = _live.Current;
        live.OpenOrders = live.OpenOrders
            .Where(row => !string.Equals(row.ClientOrderId, clientOrderId, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private async Task CancelLiveProtectiveOrdersAsync(Bot bot, CancellationToken cancellationToken)
    {
        var connector = _connectors.Create(bot.Mode, bot.ExchangeAccountId);
        await connector.CancelOrderAsync(bot.Symbol, LiveProtectivePrices.StopClientOrderId(bot.Id), null, cancellationToken);
        await connector.CancelOrderAsync(bot.Symbol, LiveProtectivePrices.TakeClientOrderId(bot.Id), null, cancellationToken);
        await MarkProtectiveCancelledAsync(LiveProtectivePrices.StopClientOrderId(bot.Id), cancellationToken);
        await MarkProtectiveCancelledAsync(LiveProtectivePrices.TakeClientOrderId(bot.Id), cancellationToken);
    }

    private async Task PersistProtectiveOrdersAsync(
        Bot bot,
        OrderSide closeSide,
        decimal stop,
        decimal take,
        decimal quantity,
        string correlationId,
        ProtectiveStopsResult stops,
        CancellationToken cancellationToken)
    {
        await UpsertProtectiveOrderAsync(
            bot,
            closeSide,
            OrderType.StopMarket,
            stop,
            quantity,
            LiveProtectivePrices.StopClientOrderId(bot.Id),
            correlationId,
            stops.StopPlaced,
            stops.StopError,
            cancellationToken);
        await UpsertProtectiveOrderAsync(
            bot,
            closeSide,
            OrderType.TakeProfitMarket,
            take,
            quantity,
            LiveProtectivePrices.TakeClientOrderId(bot.Id),
            correlationId,
            stops.TakePlaced,
            stops.TakeError,
            cancellationToken);
    }

    private async Task UpsertProtectiveOrderAsync(
        Bot bot,
        OrderSide closeSide,
        OrderType type,
        decimal triggerPrice,
        decimal quantity,
        string clientOrderId,
        string correlationId,
        bool placed,
        string? error,
        CancellationToken cancellationToken)
    {
        var existing = await _store.GetOrderByClientOrderIdAsync(clientOrderId, cancellationToken);
        var status = placed ? OrderStatus.Submitted : OrderStatus.Rejected;
        if (existing is not null)
        {
            existing.Side = closeSide;
            existing.Type = type;
            existing.Symbol = bot.Symbol;
            existing.Price = triggerPrice > 0m ? triggerPrice : existing.Price;
            existing.Quantity = quantity;
            existing.RemainingQuantity = placed ? quantity : 0m;
            existing.Status = status;
            existing.RejectReason = placed ? null : error;
            existing.SubmittedAt = _clock.UtcNow;
            existing.CorrelationId = correlationId;
            return;
        }

        await _store.AddOrderAsync(new Order
        {
            BotId = bot.Id,
            ExchangeAccountId = bot.ExchangeAccountId,
            StrategyId = bot.StrategyVersion.StrategyId,
            StrategyVersionId = bot.StrategyVersionId,
            Symbol = bot.Symbol,
            Side = closeSide,
            Type = type,
            Status = status,
            Price = triggerPrice > 0m ? triggerPrice : null,
            Quantity = quantity,
            RemainingQuantity = placed ? quantity : 0m,
            ClientOrderId = clientOrderId,
            IdempotencyKey = clientOrderId,
            Mode = bot.Mode,
            CorrelationId = correlationId,
            SubmittedAt = _clock.UtcNow,
            RejectReason = placed ? null : error
        }, cancellationToken);
    }

    private async Task MarkProtectiveCancelledAsync(string clientOrderId, CancellationToken cancellationToken)
    {
        var existing = await _store.GetOrderByClientOrderIdAsync(clientOrderId, cancellationToken);
        if (existing is null || existing.Status is OrderStatus.Filled or OrderStatus.Cancelled or OrderStatus.Rejected or OrderStatus.Failed)
        {
            return;
        }

        existing.Status = OrderStatus.Cancelled;
        existing.RemainingQuantity = 0m;
    }

    private static bool StrategyAtCap(Bot bot, IReadOnlyList<Bot> running, IReadOnlyList<Position> book)
    {
        var strategyId = bot.StrategyVersion?.StrategyId ?? Guid.Empty;
        if (strategyId == Guid.Empty)
        {
            return false;
        }

        var peers = running
            .Where(peer => peer.StrategyVersion?.StrategyId == strategyId)
            .Select(peer => peer.Id)
            .ToHashSet();
        var versions = running
            .Where(peer => peer.StrategyVersion?.StrategyId == strategyId)
            .Select(peer => peer.StrategyVersionId)
            .ToHashSet();
        var open = IsolatedOccupancy.UniqueCoinsForStrategy(book, strategyId, null, false, null, peers, versions);
        return open >= IsolatedOccupancy.CapOf(bot.RiskProfile?.MaxSimultaneousPositions ?? 0);
    }

    private bool StrategySlotsFull(Bot bot)
    {
        var strategyId = bot.StrategyVersion?.StrategyId ?? Guid.Empty;
        if (strategyId == Guid.Empty)
        {
            return false;
        }

        var cap = IsolatedOccupancy.CapOf(bot.RiskProfile?.MaxSimultaneousPositions ?? 0);
        return IsolatedOccupancy.UsedSlots(_strategySlots, strategyId) >= cap;
    }

    private async Task RebuildStrategySlotsAsync(
        IReadOnlyList<Bot> running,
        IReadOnlyList<Position> book,
        CancellationToken cancellationToken)
    {
        _strategySlots.Clear();
        var liveBots = running.Where(bot => bot.Mode == TradingMode.Live).ToDictionary(bot => bot.Id);
        foreach (var row in book)
        {
            if (row.Quantity <= 0m)
            {
                continue;
            }

            var strategyId = row.Bot?.StrategyVersion?.StrategyId ?? Guid.Empty;
            if (strategyId == Guid.Empty && liveBots.TryGetValue(row.BotId, out var owner))
            {
                strategyId = owner.StrategyVersion?.StrategyId ?? Guid.Empty;
            }

            IsolatedOccupancy.AddSlot(_strategySlots, strategyId, row.Symbol);
        }

        var symbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in book.Where(position => position.Quantity > 0m))
        {
            symbols.Add(row.Symbol);
        }

        var liveFresh = IsolatedOccupancy.HasFreshFuturesBook(_live.Current);
        if (liveFresh)
        {
            foreach (var row in _live.Current.OpenPositions.Where(position => position.Quantity > 0m))
            {
                symbols.Add(row.Symbol);
            }
        }

        var claims = await _store.GetStrategyEntryClaimsAsync(symbols, cancellationToken);
        foreach (var claim in claims)
        {
            if (claim.Filled && !symbols.Contains(claim.Symbol))
            {
                continue;
            }

            if (!liveBots.TryGetValue(claim.BotId, out var bot))
            {
                continue;
            }

            IsolatedOccupancy.AddSlot(_strategySlots, bot.StrategyVersion?.StrategyId ?? Guid.Empty, claim.Symbol);
        }
    }

    /// <summary>
    /// Bot that placed the live entry behind this row, or null when no entry order is known.
    /// A row recorded from the exchange snapshot is stamped after the fill, so the entry is looked for before it.
    /// </summary>
    private async Task<Guid?> LiveEntryBotAsync(Position position, CancellationToken cancellationToken)
    {
        var claims = await _store.GetStrategyEntryClaimsAsync([position.Symbol], cancellationToken);
        var from = position.OpenedAt - TimeSpan.FromMinutes(15);
        var until = position.OpenedAt + TimeSpan.FromMinutes(1);
        return claims
            .Where(claim =>
                string.Equals(claim.Symbol, position.Symbol, StringComparison.OrdinalIgnoreCase)
                && claim.CreatedAt >= from
                && claim.CreatedAt <= until)
            .OrderByDescending(claim => claim.CreatedAt)
            .Select(claim => (Guid?)claim.BotId)
            .FirstOrDefault();
    }

    private static RiskProfile FlatRangeRisk(RiskProfile source, decimal stopPercent, decimal takePercent) =>
        new()
        {
            Name = source.Name,
            RiskPerTradePercent = source.RiskPerTradePercent,
            StopLossPercent = stopPercent,
            TakeProfitPercent = takePercent,
            MaxLeverage = source.MaxLeverage,
            MaxDailyLossPercent = source.MaxDailyLossPercent,
            MaxWeeklyLossPercent = source.MaxWeeklyLossPercent,
            MaxDrawdownPercent = source.MaxDrawdownPercent,
            MaxPortfolioRiskPercent = source.MaxPortfolioRiskPercent,
            MaxSimultaneousPositions = source.MaxSimultaneousPositions,
            MaxConsecutiveLosses = source.MaxConsecutiveLosses,
            CooldownMinutes = source.CooldownMinutes,
            MinimumLiquidationSafetyBufferPercent = source.MinimumLiquidationSafetyBufferPercent,
            AllowLive = source.AllowLive
        };

    private static decimal? PositivePrice(decimal? value) => value is > 0m ? value : null;

    private static decimal RelativeDrift(decimal left, decimal right)
    {
        var basis = Math.Max(Math.Abs(left), Math.Abs(right));
        return basis <= 0m ? 0m : Math.Abs(left - right) / basis;
    }

    private async Task RatchetOpenProtectionAsync(
        Bot bot,
        IReadOnlyList<Bot> running,
        IReadOnlyList<Position> book,
        Position position,
        decimal mark,
        Symbol? market,
        CancellationToken cancellationToken,
        decimal? strategyStop = null)
    {
        if (position.Quantity <= 0m || position.AverageEntryPrice <= 0m || mark <= 0m)
        {
            return;
        }

        if (bot.Mode == TradingMode.Live)
        {
            if (!IsolatedOccupancy.HasFreshFuturesBook(_live.Current)
                || !IsolatedOccupancy.IsOwner(bot, running, book))
            {
                return;
            }
        }

        var tick = market?.TickSize ?? 0m;
        var stop = position.StopLossPrice;
        var take = position.TakeProfitPrice;
        if (bot.Mode == TradingMode.Live)
        {
            if (!TryWorkingTrigger(bot.Symbol, LiveProtectivePrices.StopClientOrderId(bot.Id), stop: true, position.Side, mark, tick, out var liveStop))
            {
                return;
            }

            var keptStop = ProtectiveRatchet.KeepTighterStop(position.Side, mark, stop, liveStop, tick);
            if (keptStop <= 0m)
            {
                return;
            }

            stop = keptStop;
            if (TryWorkingTrigger(bot.Symbol, LiveProtectivePrices.TakeClientOrderId(bot.Id), stop: false, position.Side, mark, tick, out var liveTake)
                && !ProtectiveRatchet.RestoresBookTake(TemplateKey(bot)))
            {
                var keptTake = ProtectiveRatchet.KeepFurtherTake(position.Side, mark, take, liveTake, tick);
                if (keptTake > 0m)
                {
                    take = keptTake;
                }
            }
        }

        var restoreTake = false;
        if (bot.RiskProfile is { StopLossPercent: > 0m, TakeProfitPercent: > 0m } profile
            && ProtectiveRatchet.RestoresBookTake(TemplateKey(bot)))
        {
            try
            {
                var (_, bookTake) = LiveProtectivePrices.FromEntry(
                    position.AverageEntryPrice,
                    profile.StopLossPercent,
                    profile.TakeProfitPercent,
                    tick,
                    position.Side);
                if (ProtectiveRatchet.TryRestoreBookTake(
                        TemplateKey(bot),
                        position.Side,
                        mark,
                        bookTake,
                        take,
                        tick,
                        out var restored,
                        out var reached))
                {
                    if (reached)
                    {
                        position.TakeProfitPrice = restored;
                        position.TakeProfitPercent = profile.TakeProfitPercent;
                        return;
                    }

                    take = restored;
                    restoreTake = true;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Book take restore skipped for {Symbol}", position.Symbol);
            }
        }

        var decision = ProtectiveRatchet.TryAdvance(
            TemplateKey(bot),
            position.Side,
            position.AverageEntryPrice,
            stop,
            take,
            mark,
            tick);
        if (strategyStop is decimal suggested
            && ProtectiveRatchet.TryTrailStrategyStop(
                TemplateKey(bot),
                position.Side,
                position.AverageEntryPrice,
                decision is { StopMoved: true } policyMove ? policyMove.StopLoss : stop,
                suggested,
                mark,
                tick) is decimal trailed)
        {
            decision = decision is { } moved
                ? moved with { StopLoss = trailed, StopMoved = true }
                : new ProtectiveRatchetDecision(trailed, take, StopMoved: true, TakeMoved: false);
        }

        if (restoreTake)
        {
            decision = decision is { } moved
                ? moved with { TakeProfit = take, TakeMoved = true }
                : new ProtectiveRatchetDecision(stop, take, StopMoved: false, TakeMoved: true);
        }
        else if (decision is null)
        {
            return;
        }

        if (_state.TryGetRatchetBackoff(bot.Id, out var held) && _clock.UtcNow - held.At < TimeSpan.FromMinutes(10))
        {
            if (decision.Value.StopMoved && decision.Value.StopLoss == held.Stop)
            {
                decision = decision.Value with { StopMoved = false, StopLoss = stop };
            }

            if (decision.Value.TakeMoved && decision.Value.TakeProfit == held.Take)
            {
                decision = decision.Value with { TakeMoved = false, TakeProfit = take };
            }
        }

        if (decision is not { } advanced || (!advanced.StopMoved && !advanced.TakeMoved))
        {
            return;
        }
        if (bot.Mode != TradingMode.Live)
        {
            RememberProtection(
                position,
                position.AverageEntryPrice,
                advanced.StopMoved ? advanced.StopLoss : null,
                advanced.TakeMoved ? advanced.TakeProfit : null);
            return;
        }

        var connector = _connectors.Create(bot.Mode, bot.ExchangeAccountId);
        var stopOk = !advanced.StopMoved;
        var takeOk = !advanced.TakeMoved;
        if (advanced.TakeMoved)
        {
            var placed = await AttachLiveProtectiveStopsAsync(
                bot,
                connector,
                stop,
                advanced.TakeProfit,
                position.Side,
                cancellationToken,
                replaceStop: false,
                replaceTake: true,
                acceptExisting: false);
            takeOk = placed.TakePlaced;
            if (!takeOk)
            {
                await AttachLiveProtectiveStopsAsync(
                    bot,
                    connector,
                    stop,
                    take,
                    position.Side,
                    cancellationToken,
                    replaceStop: false,
                    replaceTake: true);
                _logger.LogWarning(
                    "Take-profit ratchet failed for {Symbol} bot {BotId}. Previous take {Take} was restored. {Error}",
                    bot.Symbol,
                    bot.Id,
                    take,
                    placed.TakeError);
            }
        }

        if (advanced.StopMoved)
        {
            var placed = await AttachLiveProtectiveStopsAsync(
                bot,
                connector,
                advanced.StopLoss,
                advanced.TakeMoved && takeOk ? advanced.TakeProfit : take,
                position.Side,
                cancellationToken,
                replaceStop: true,
                replaceTake: false,
                acceptExisting: false);
            stopOk = placed.StopPlaced;
            if (!stopOk)
            {
                var restoredOk = placed.StopRestored
                    || (await AttachLiveProtectiveStopsAsync(
                        bot,
                        connector,
                        stop,
                        advanced.TakeMoved && takeOk ? advanced.TakeProfit : take,
                        position.Side,
                        cancellationToken,
                        replaceStop: true,
                        replaceTake: false)).StopPlaced;
                _logger.LogCritical(
                    restoredOk
                        ? "Stop ratchet failed for {Symbol} bot {BotId}. Previous stop {Stop} was restored. {Error}"
                        : "Stop ratchet failed for {Symbol} bot {BotId} and the previous stop {Stop} could not be restored. {Error}",
                    bot.Symbol,
                    bot.Id,
                    stop,
                    placed.StopError);
                if (!restoredOk
                    && await FlattenUnprotectedAsync(bot, position, $"stop ratchet to {advanced.StopLoss} failed and {stop} could not be restored", cancellationToken))
                {
                    return;
                }
            }
        }

        if (!stopOk || !takeOk)
        {
            _state.SetRatchetBackoff(
                bot.Id,
                advanced.StopMoved && !stopOk ? advanced.StopLoss : 0m,
                advanced.TakeMoved && !takeOk ? advanced.TakeProfit : 0m,
                _clock.UtcNow);
        }

        RememberProtection(
            position,
            position.AverageEntryPrice,
            stopOk && advanced.StopMoved ? advanced.StopLoss : null,
            takeOk && advanced.TakeMoved ? advanced.TakeProfit : null);
    }

    private bool TryWorkingTrigger(
        string symbol,
        string clientOrderId,
        bool stop,
        PositionSide side,
        decimal mark,
        decimal tick,
        out decimal price)
    {
        price = 0m;
        var found = false;
        foreach (var row in _live.Current.OpenOrders)
        {
            if (!string.Equals(row.Symbol, symbol, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(row.ClientOrderId, clientOrderId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var match = stop
                ? LiveProtectivePrices.IsStopOrder(row.Type)
                : LiveProtectivePrices.IsTakeOrder(row.Type);
            if (!match)
            {
                continue;
            }

            if (row.Price is not > 0m)
            {
                price = 0m;
                return false;
            }

            found = true;
            price = price == 0m
                ? row.Price.Value
                : stop
                    ? ProtectiveRatchet.KeepTighterStop(side, mark, price, row.Price.Value, tick)
                    : ProtectiveRatchet.KeepFurtherTake(side, mark, price, row.Price.Value, tick);
            if (price <= 0m)
            {
                return false;
            }
        }

        return found;
    }

    private static void RememberProtection(Position position, decimal entry, decimal? stop, decimal? take)
    {
        if (entry <= 0m)
        {
            return;
        }

        if (stop is > 0m)
        {
            position.StopLossPrice = stop.Value;
            position.StopLossPercent = Math.Abs(stop.Value - entry) / entry * 100m;
        }

        if (take is > 0m)
        {
            position.TakeProfitPrice = take.Value;
            position.TakeProfitPercent = Math.Abs(take.Value - entry) / entry * 100m;
        }
    }

    private async Task HandOffStoppedSnapshotsAsync(CancellationToken cancellationToken)
    {
        var book = await _store.GetOpenPositionsForModeAsync(TradingMode.Live, cancellationToken);
        var known = await _store.ListBotsAsync(cancellationToken);
        var now = _clock.UtcNow;
        foreach (var group in book.Where(row => row.Quantity > 0m).GroupBy(row => IsolatedOccupancy.CoinKey(row.Symbol)))
        {
            var rows = group.ToList();
            var owner = IsolatedOccupancy.IsolatedOwner(rows);
            var droppedOrderIds = new List<string>();
            foreach (var extra in rows.Where(row => row.Id != owner.Id))
            {
                extra.Quantity = 0m;
                extra.UnrealizedPnL = 0m;
                extra.ClosedAt = now;
                if (extra.BotId == owner.BotId)
                {
                    continue;
                }

                var extraBot = extra.Bot ?? await _store.GetBotAsync(extra.BotId, cancellationToken);
                if (extraBot is null || extraBot.Mode != TradingMode.Live)
                {
                    continue;
                }

                try
                {
                    await CancelLiveProtectiveOrdersAsync(extraBot, cancellationToken);
                    droppedOrderIds.Add(LiveProtectivePrices.StopClientOrderId(extraBot.Id));
                    droppedOrderIds.Add(LiveProtectivePrices.TakeClientOrderId(extraBot.Id));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not cancel leftover protection for {Symbol} bot {BotId}", extra.Symbol, extra.BotId);
                }
            }

            if (droppedOrderIds.Count > 0)
            {
                var live = _live.Current;
                live.OpenOrders = live.OpenOrders
                    .Where(order => order.ClientOrderId is null || !droppedOrderIds.Contains(order.ClientOrderId))
                    .ToList();
            }

            var ownerBot = owner.Bot ?? known.FirstOrDefault(bot => bot.Id == owner.BotId)
                ?? await _store.GetBotAsync(owner.BotId, cancellationToken);
            if (ownerBot?.StrategyVersion is null || IsolatedOccupancy.BotExistedAtOpen(ownerBot.CreatedAt, owner.OpenedAt))
            {
                continue;
            }

            var prior = IsolatedOccupancy.PriorOwner(known, owner.Symbol, owner.OpenedAt, ownerBot.Id);
            if (prior?.StrategyVersion is null || prior.Mode != TradingMode.Live)
            {
                continue;
            }

            var openTrade = await _store.GetOpenTradeAsync(owner.BotId, cancellationToken);
            if (openTrade is not null
                && string.Equals(openTrade.Symbol, owner.Symbol, StringComparison.OrdinalIgnoreCase))
            {
                openTrade.BotId = prior.Id;
                openTrade.StrategyId = prior.StrategyVersion.StrategyId;
                openTrade.StrategyVersionId = prior.StrategyVersionId;
            }

            _logger.LogInformation(
                "Isolated {Symbol} opened {OpenedAt:o} stays with {Strategy}, not {Adopter} which was created later.",
                owner.Symbol,
                owner.OpenedAt,
                prior.StrategyVersion.Strategy?.Name ?? prior.Name,
                ownerBot.StrategyVersion.Strategy?.Name ?? ownerBot.Name);
            owner.BotId = prior.Id;
            owner.Bot = prior;
        }
    }

    private async Task WatchUnattendedLivePositionsAsync(IReadOnlyList<Bot> running, CancellationToken cancellationToken)
    {
        var book = await _store.GetOpenPositionsForModeAsync(TradingMode.Live, cancellationToken);
        var runningIds = running.Select(bot => bot.Id).ToHashSet();
        foreach (var position in book.Where(row => row.Quantity > 0m && !runningIds.Contains(row.BotId)))
        {
            if (_outsideBook.Contains(IsolatedOccupancy.CoinKey(position.Symbol)))
            {
                ReleaseOutsidePosition(position, _clock.UtcNow);
                continue;
            }

            var bot = position.Bot ?? await _store.GetBotAsync(position.BotId, cancellationToken);
            if (bot is null)
            {
                continue;
            }

            var mark = position.CurrentPrice;
            try
            {
                var price = await _market.GetLastPriceAsync(position.Symbol, cancellationToken);
                if (price > 0m)
                {
                    mark = price;
                    position.CurrentPrice = price;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Mark skipped for unattended {Symbol}", position.Symbol);
            }

            var market = await ResolveSymbolFiltersAsync(position.Symbol, null, cancellationToken);
            ClampStopToProfile(position, bot, mark, market);
            if (HitsProtectiveExit(position, mark, out var reason))
            {
                bot.LastError = $"Local {reason} was reached on unattended {position.Symbol}. That is not an exchange fill. The position stays open.";
                _reconciliation.Fail(bot.LastError, _clock.UtcNow);
                continue;
            }

            if (position.StopLossPrice <= 0m || !IsolatedOccupancy.HasFreshFuturesBook(_live.Current))
            {
                continue;
            }

            if (!_live.Current.OpenPositions.Any(row =>
                    row.Quantity > 0m && string.Equals(row.Symbol, position.Symbol, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (HasWorkingProtection(_live.Current.OpenOrders, position.Symbol, stop: true))
            {
                _state.ClearProtectionFailure(position.Id);
                continue;
            }

            string? failure;
            try
            {
                var connector = _connectors.Create(TradingMode.Live, bot.ExchangeAccountId);
                var stops = await AttachLiveProtectiveStopsAsync(
                    bot,
                    connector,
                    position.StopLossPrice,
                    position.TakeProfitPrice,
                    position.Side,
                    cancellationToken,
                    replaceStop: true,
                    replaceTake: position.TakeProfitPrice > 0m);
                failure = stops.HasWorkingStop ? null : stops.StopError;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not restore protection for unattended {Symbol}", position.Symbol);
                failure = ex.Message;
            }

            if (failure is null)
            {
                _state.ClearProtectionFailure(position.Id);
            }
            else
            {
                await FlattenAfterRepeatedProtectionFailureAsync(bot, position, $"unattended stop restore failed: {failure}", cancellationToken);
            }
        }
    }

    private bool ClampStopToProfile(Position? position, Bot bot, decimal mark, Symbol? market)
    {
        if (position is null
            || position.AverageEntryPrice <= 0m
            || bot.RiskProfile is not { StopLossPercent: > 0m } profile)
        {
            return false;
        }

        if (position.StopLossPrice > 0m
            && position.StopLossPercent > 0m
            && position.StopLossPercent <= profile.StopLossPercent + 0.05m)
        {
            return false;
        }

        var takePercent = position.TakeProfitPercent > 0m ? position.TakeProfitPercent : profile.TakeProfitPercent;
        if (takePercent <= 0m)
        {
            return false;
        }

        try
        {
            var (stop, _) = LiveProtectivePrices.FromEntry(
                position.AverageEntryPrice,
                profile.StopLossPercent,
                takePercent,
                market?.TickSize ?? 0m,
                position.Side);
            var kept = ProtectiveRatchet.KeepTighterStop(
                position.Side,
                mark > 0m ? mark : position.CurrentPrice,
                stop,
                position.StopLossPrice,
                market?.TickSize ?? 0m);
            // A profile stop that is already through the mark must not be written.
            // Writing it makes the next check market-flatten a position the old stop still covers.
            if (kept <= 0m || kept == position.StopLossPrice)
            {
                return false;
            }

            position.StopLossPrice = kept;
            position.StopLossPercent = Math.Abs(kept - position.AverageEntryPrice) / position.AverageEntryPrice * 100m;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Stop clamp skipped for {Symbol}", position.Symbol);
            return false;
        }
    }

    private static bool HitsProtectiveExit(Position position, decimal lastPrice, out string reason)
    {
        reason = string.Empty;
        if (lastPrice <= 0m)
        {
            return false;
        }

        if (position.StopLossPrice > 0m)
        {
            if (position.Side == PositionSide.Long && lastPrice <= position.StopLossPrice)
            {
                reason = "stop loss";
                return true;
            }

            if (position.Side == PositionSide.Short && lastPrice >= position.StopLossPrice)
            {
                reason = "stop loss";
                return true;
            }
        }

        if (position.TakeProfitPrice > 0m)
        {
            if (position.Side == PositionSide.Long && lastPrice >= position.TakeProfitPrice)
            {
                reason = "take profit";
                return true;
            }

            if (position.Side == PositionSide.Short && lastPrice <= position.TakeProfitPrice)
            {
                reason = "take profit";
                return true;
            }
        }

        return false;
    }

}
