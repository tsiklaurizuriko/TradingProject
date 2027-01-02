using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Abstractions.MarketData;
using TradingPlatform.Application.Trading;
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
    private async Task<bool> GuardOpenShortsAsync(UnexplainedPumpOptions pump, CancellationToken cancellationToken)
    {
        using var scope = _scopes.CreateScope();
        var root = RepoRoot.Find(_environment.ContentRootPath);
        var book = await LoadAsync(StatePath(root), cancellationToken);
        if (!book.Tickets.Any(ticket => !ticket.Closed))
        {
            return false;
        }

        var trading = scope.ServiceProvider.GetRequiredService<IOptions<TradingOptions>>().Value;
        if (trading.VenueKind != TradingVenueKind.Live)
        {
            return false;
        }

        var connector = await ConnectorAsync(scope.ServiceProvider, cancellationToken);
        if (connector is null)
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        var account = await FreshAccountAsync(scope.ServiceProvider, now, cancellationToken);
        await ManageExitsAsync(scope.ServiceProvider, connector, account, book, pump, now, cancellationToken);
        await RememberPnlAsync(connector, book, now, cancellationToken);
        await SaveAsync(StatePath(root), book, cancellationToken);
        await PublishAsync(root, book, account, [], await ScanningAsync(pump, cancellationToken, scope.ServiceProvider), now, cancellationToken);
        return book.Tickets.Any(ticket => !ticket.Closed);
    }

    private async Task ManageExitsAsync(
        IServiceProvider services,
        IExchangeConnector connector,
        LiveAccountSnapshot account,
        PumpBook book,
        UnexplainedPumpOptions pump,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await SettlePendingAsync(connector, book, now, cancellationToken);
        await SettleAddsAsync(connector, book, now, cancellationToken);
        foreach (var ticket in book.Tickets.Where(item => !item.Closed && !item.Pending))
        {
            try
            {
                await ManageExitAsync(services, connector, account, book, ticket, pump, now, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "UnexplainedPump {Symbol} exit check failed. The other open shorts are still checked.", ticket.Symbol);
            }
        }
    }

    /// <summary>
    /// Asks Binance by client id what an entry with no known result did. A fill becomes an open short with no stop,
    /// which the same check then protects. The ticket is dropped only when Binance says the order never filled.
    /// </summary>
    private async Task SettlePendingAsync(IExchangeConnector connector, PumpBook book, DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (var ticket in book.Tickets.Where(item => !item.Closed && item.Pending).ToList())
        {
            OrderLookup lookup;
            try
            {
                lookup = await connector.GetOrderAsync(ticket.ClientOrderId, null, ticket.Symbol, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "UnexplainedPump {Symbol} entry order could not be read. It is checked again.", ticket.Symbol);
                continue;
            }

            var settled = now - ticket.EnteredAt > EntrySettle;
            if (lookup.Order is { FilledQuantity: > 0m } fill)
            {
                if (fill.Status == OrderStatus.PartiallyFilled && !settled)
                {
                    continue;
                }

                TakeFill(ticket, fill);
                _logger.LogWarning(
                    "UnexplainedPump {Symbol} entry was confirmed late: {Quantity} at {Entry}. The stop is placed now.",
                    ticket.Symbol,
                    ticket.Quantity,
                    ticket.Entry);
                continue;
            }

            if (settled && (lookup.Kind == OrderLookupKind.ConfirmedAbsent || EndedWithoutFill(lookup.Order)))
            {
                book.Tickets.Remove(ticket);
                _logger.LogInformation("UnexplainedPump {Symbol} entry order did not fill.", ticket.Symbol);
            }
        }
    }

    private static bool EndedWithoutFill(ExchangeOrder? order) =>
        order is { FilledQuantity: <= 0m, Status: OrderStatus.Cancelled or OrderStatus.Rejected or OrderStatus.Expired or OrderStatus.Failed };

    private static void TakeFill(PumpTicket ticket, ExchangeOrder fill)
    {
        ticket.Entry = fill.AverageFillPrice is > 0m ? fill.AverageFillPrice.Value : ticket.Entry;
        ticket.Quantity = fill.FilledQuantity;
        ticket.DisasterStop = UnexplainedPumpShort.DisasterStopPrice(ticket.Entry);
        ticket.RestingStop = 0m;
        ticket.StopExposed = true;
        ticket.Pending = false;
    }

    private async Task ManageExitAsync(
        IServiceProvider services,
        IExchangeConnector connector,
        LiveAccountSnapshot account,
        PumpBook book,
        PumpTicket ticket,
        UnexplainedPumpOptions pump,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var position = account.OpenPositions.FirstOrDefault(item =>
            item.Symbol.Equals(ticket.Symbol, StringComparison.OrdinalIgnoreCase) && item.Side == "Short" && item.Quantity > 0m);
        var orders = account.OpenOrders
            .Where(order => order.Symbol.Equals(ticket.Symbol, StringComparison.OrdinalIgnoreCase))
            .Select(order => order.ClientOrderId)
            .ToList();
        if (position is not null && !OwnsPosition(ticket, position, account, orders))
        {
            position = null;
        }

        if (position is null)
        {
            // The snapshot itself must be newer than the fill, or it shows the coin as it was before the entry.
            if (account.FuturesBookFresh && account.UpdatedAt is { } snapshotAt && snapshotAt - ticket.EnteredAt > TimeSpan.FromMinutes(2))
            {
                if (!account.OpenPositions.Any(item => item.Symbol.Equals(ticket.Symbol, StringComparison.OrdinalIgnoreCase) && item.Quantity > 0m)
                    && orders.Any(id => DeskOwnership.IsOwnOrder(id, ticket.ClientOrderId)))
                {
                    // A stop left on a flat coin would close a position somebody opens there later.
                    await DeskOwnership.CancelOwnOrdersAsync(connector, ticket.Symbol, ticket.ClientOrderId, cancellationToken);
                }

                var trailed = ticket.RestingStop > 0m && ticket.DisasterStop > ticket.RestingStop;
                if (Finish(ticket, now, trailed ? UnexplainedPumpShort.TurnedUp : "The short is no longer open.") && ticket.WickRetry)
                {
                    _logger.LogInformation(
                        "UnexplainedPump {Symbol} stopped before the drop started. That high stays open for one more short.",
                        ticket.Symbol);
                }
            }

            return;
        }

        if (position.MarkPrice > 0m && (ticket.BestMark <= 0m || position.MarkPrice < ticket.BestMark))
        {
            ticket.BestMark = position.MarkPrice;
            ticket.BestMarkAt = now;
        }

        try
        {
            await HoldLiquidationAsync(connector, account, ticket, position, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "UnexplainedPump {Symbol} liquidation check failed. It runs again on the next check.", ticket.Symbol);
        }

        if (UnexplainedPumpShort.PromoteClosedLow(
                ticket.Entry,
                ticket.BestMark,
                ticket.BestMarkAt,
                ticket.TrailMark,
                now,
                pump.FastTrailAfterPercent,
                out var closedLow))
        {
            ticket.TrailMark = closedLow;
        }

        var mark = position.MarkPrice;
        var throughHigh = mark > ticket.PumpHigh * (1m + pump.StopBuffer);
        var expired = now - ticket.EnteredAt >= TimeSpan.FromHours(Math.Max(1, pump.MaxHoldHours));
        var follow = UnexplainedPumpShort.Follow(
            ticket.Entry,
            ticket.TrailMark,
            ticket.DisasterStop,
            pump.TrailPercent,
            pump.TightTrailPercent,
            pump.TightenAfterPercent);
        string? passed = null;
        if (follow.Following && follow.Stop > mark && (ticket.RestingStop <= 0m || follow.Stop < ticket.RestingStop))
        {
            if (await RestFollowStopAsync(connector, ticket, follow.Stop, mark, cancellationToken))
            {
                passed = UnexplainedPumpShort.TurnedUp;
            }
        }
        else if (!follow.Following && ticket.AddedAt is not null && ticket.RestingStop > ticket.DisasterStop)
        {
            // The add is in but the exchange stop has not come down to the first entry yet.
            if (mark >= ticket.DisasterStop || await RestFollowStopAsync(connector, ticket, ticket.DisasterStop, mark, cancellationToken))
            {
                passed = UnexplainedPumpShort.StopPassed;
            }
        }
        else if (!follow.Following && ticket.RestingStop <= 0m && ticket.DisasterStop > mark)
        {
            try
            {
                var info = await connector.GetSymbolInformationAsync(ticket.Symbol, cancellationToken);
                ticket.DisasterStop = LiveProtectivePrices.RoundToTick(ticket.DisasterStop, info.TickSize, down: false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "UnexplainedPump {Symbol} tick size was not read. The stop uses the raw price.", ticket.Symbol);
            }

            var placed = await PlaceRestingStopAsync(connector, ticket, ticket.DisasterStop, cancellationToken);
            if (placed.HasWorkingStop)
            {
                ticket.RestingStop = ticket.DisasterStop;
                ticket.StopExposed = false;
                _logger.LogInformation("UnexplainedPump {Symbol} exchange stop is back at {Stop}.", ticket.Symbol, ticket.DisasterStop);
            }
            else
            {
                ticket.StopExposed = true;
                if (ProtectiveOrderMath.IsImmediateTrigger(placed.StopError))
                {
                    passed = UnexplainedPumpShort.StopPassed;
                }
            }
        }

        var bounce = passed ?? (UnexplainedPumpShort.TrailOverrun(follow, mark, ticket.RestingStop)
            ? UnexplainedPumpShort.TurnedUp
            : null);
        if (ticket.StopExposed && mark > 0m)
        {
            var guard = follow.Following && follow.Stop > 0m ? follow.Stop : ticket.DisasterStop;
            if (guard > 0m && mark >= guard)
            {
                bounce ??= follow.Following ? UnexplainedPumpShort.TurnedUp : "The exchange stop was missing. Closed on the mark.";
            }
        }

        if (bounce is null && !throughHigh && !expired)
        {
            await ConsiderAddAsync(services, connector, account, book, ticket, position, pump, now, cancellationToken);
            return;
        }

        if (bounce is not null)
        {
            try
            {
                await DeskOwnership.CancelOwnOrdersAsync(connector, ticket.Symbol, ticket.ClientOrderId, cancellationToken);
                ticket.RestingStop = 0m;
                ticket.StopExposed = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "UnexplainedPump {Symbol} old stop was left up while the drop is closed at the market.", ticket.Symbol);
            }
        }

        ticket.CloseAttempts++;
        var clientId = ticket.ClientOrderId + (bounce is not null ? "-bn" : throughHigh ? "-hi" : "-tm")
            + (ticket.CloseAttempts > 1 ? ticket.CloseAttempts.ToString(CultureInfo.InvariantCulture) : string.Empty);

        // An account read from before the add still shows the first size. Closing only that would leave the add open.
        var quantity = BeforeAdd(ticket, account) ? Math.Max(position.Quantity, ticket.Quantity) : position.Quantity;
        var closed = await connector.PlaceOrderAsync(
            DeskOrders.ReduceOnlyMarket(clientId, ticket.Symbol, OrderSide.Buy, quantity),
            cancellationToken);
        if (closed.FilledQuantity < quantity || ticket.AddPending)
        {
            _logger.LogWarning(
                "UnexplainedPump {Symbol} close filled {Filled} of {Quantity}. The short stays tracked and is closed again on the next check.",
                ticket.Symbol,
                closed.FilledQuantity,
                quantity);
            return;
        }

        var closeReason = bounce ?? (throughHigh ? "Price went through the band above the pump." : "Hold time elapsed.");
        if (Finish(ticket, now, closeReason) && ticket.WickRetry)
        {
            _logger.LogInformation(
                "UnexplainedPump {Symbol} stopped before the drop started. That high stays open for one more short.",
                ticket.Symbol);
        }

        _logger.LogInformation(
            "UnexplainedPump {Symbol} short closed. {Reason}",
            ticket.Symbol,
            ticket.CloseReason);
    }

    /// <summary>
    /// Keeps the exchange liquidation above the working stop. Funding and a bracket change move it while the short is open,
    /// so the gap is read from Binance on every check and margin is added when it is too small.
    /// A snapshot older than the last top-up is skipped so the same gap is not paid twice.
    /// </summary>
    private async Task HoldLiquidationAsync(
        IExchangeConnector connector,
        LiveAccountSnapshot account,
        PumpTicket ticket,
        LiveOpenPosition position,
        CancellationToken cancellationToken)
    {
        if (position.LiquidationPrice <= 0m || !account.FuturesBookFresh)
        {
            return;
        }

        if (ticket.MarginAddedAt is { } added && (account.UpdatedAt is not { } read || read <= added + MarginSettle))
        {
            return;
        }

        var stop = ticket.RestingStop > 0m ? ticket.RestingStop : ticket.DisasterStop;
        var buffer = NewsRiskBook.MinimumLiquidationSafetyBufferPercent;
        if (UnexplainedPumpShort.MarginToHoldStop(position.LiquidationPrice, stop, position.Quantity, 0m, buffer) <= 0m)
        {
            return;
        }

        var bracket = await connector.GetMaintenanceBracketAsync(ticket.Symbol, position.Quantity * position.MarkPrice, cancellationToken);
        var amount = UnexplainedPumpShort.MarginToHoldStop(
            position.LiquidationPrice,
            stop,
            position.Quantity,
            bracket?.Rate ?? RiskEngine.DefaultMaintenanceMarginRate,
            buffer);
        if (await connector.AddIsolatedMarginAsync(ticket.Symbol, amount, cancellationToken))
        {
            ticket.MarginAddedAt = DateTimeOffset.UtcNow;
            ticket.MarginAdded += amount;
            _logger.LogInformation(
                "UnexplainedPump {Symbol} liquidation {Liquidation} was too close to the stop {Stop}. Added {Amount} USDT margin.",
                ticket.Symbol,
                position.LiquidationPrice,
                stop,
                amount);
            return;
        }

        _logger.LogWarning(
            "UnexplainedPump {Symbol} liquidation {Liquidation} is too close to the stop {Stop} and {Amount} USDT margin was not accepted. It is tried again on the next check.",
            ticket.Symbol,
            position.LiquidationPrice,
            stop,
            amount);
    }

    /// <summary>
    /// Pulls the resting buy stop down to <paramref name="stop"/>. The previous stop is put back if the new one is rejected,
    /// so a failed ratchet does not leave the short naked. True when the last price is already through the new stop:
    /// the drop has turned up and the short is closed at the market.
    /// </summary>
    private async Task<bool> RestFollowStopAsync(
        IExchangeConnector connector,
        PumpTicket ticket,
        decimal stop,
        decimal mark,
        CancellationToken cancellationToken)
    {
        var price = stop;
        try
        {
            var info = await connector.GetSymbolInformationAsync(ticket.Symbol, cancellationToken);
            price = LiveProtectivePrices.RoundToTick(stop, info.TickSize, down: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "UnexplainedPump {Symbol} tick size was not read. The follow stop uses the raw price.", ticket.Symbol);
        }

        if (price <= mark)
        {
            return false;
        }

        var previous = ticket.RestingStop;
        if (previous > 0m && price >= previous)
        {
            return false;
        }
        try
        {
            await DeskOwnership.CancelOwnOrdersAsync(connector, ticket.Symbol, ticket.ClientOrderId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "UnexplainedPump {Symbol} follow stop was left where it is.", ticket.Symbol);
            return false;
        }

        ticket.RestingStop = 0m;
        var placed = await PlaceRestingStopAsync(connector, ticket, price, cancellationToken);
        if (placed.HasWorkingStop)
        {
            ticket.RestingStop = price;
            ticket.StopExposed = false;
            _logger.LogInformation("UnexplainedPump {Symbol} follow stop is {Stop}.", ticket.Symbol, price);
            return false;
        }

        var passed = ProtectiveOrderMath.IsImmediateTrigger(placed.StopError);
        if (previous > mark && (await PlaceRestingStopAsync(connector, ticket, previous, cancellationToken)).HasWorkingStop)
        {
            ticket.RestingStop = previous;
            _logger.LogWarning("UnexplainedPump {Symbol} follow stop was not accepted. The previous stop is back at {Stop}.", ticket.Symbol, previous);
        }
        else
        {
            ticket.StopExposed = true;
            _logger.LogWarning("UnexplainedPump {Symbol} has no resting stop. The next mark through the line closes it.", ticket.Symbol);
        }

        if (passed)
        {
            _logger.LogInformation("UnexplainedPump {Symbol} last price is already through the follow stop {Stop}. The short is closed at the market.", ticket.Symbol, price);
        }

        return passed;
    }

    private async Task<ProtectiveStopsResult> PlaceRestingStopAsync(
        IExchangeConnector connector,
        PumpTicket ticket,
        decimal price,
        CancellationToken cancellationToken)
    {
        ticket.StopRevision++;
        var id = ticket.ClientOrderId + "-s" + ticket.StopRevision.ToString(CultureInfo.InvariantCulture);
        return await connector.PlaceClosePositionStopsAsync(
            ticket.Symbol,
            OrderSide.Buy,
            price,
            0m,
            id,
            id + "t",
            cancellationToken,
            placeTake: false,
            lastPriceTrigger: true);
    }

}
