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
    private async Task PlaceStopAsync(IExchangeConnector connector, FundingTicket ticket, FundingTakeOptions options, CancellationToken cancellationToken)
    {
        var opposite = FundingTake.Opposite(Signal(ticket.Side));
        if (ticket.OppositeEntry <= 0m)
        {
            _logger.LogWarning("FundingTake {Symbol} has no opposite entry price, so no stop was placed. The hold timer still closes it.", ticket.Symbol);
            return;
        }

        var (seen, current) = await ReadPositionAsync(connector, ticket.Symbol, 2, cancellationToken);
        if (seen && current is not null)
        {
            // The entry price is the one Binance reported for this position, so no order read is needed to recognize it.
            var expectedQty = ticket.OppositeQuantity > 0m ? ticket.OppositeQuantity : ticket.Quantity;
            if (!DeskOwnership.Owns(ticket.ClientOrderId, opposite, expectedQty, ticket.OppositeEntry, LiveSide(current), current.Quantity, current.EntryPrice, []))
            {
                await MarkClosedAsync(ticket, "The coin is held by another book. Funding Take left it open.");
                return;
            }
        }

        var stop = FundingTake.StopPrice(opposite, ticket.OppositeEntry, options.ShortStopPercent, ticket.TickSize);
        string? error;
        try
        {
            var result = await connector.PlaceClosePositionStopsAsync(
                ticket.Symbol,
                FundingTake.IsLong(opposite) ? OrderSide.Sell : OrderSide.Buy,
                stop,
                0m,
                ticket.ClientOrderId + FundingTake.StopSuffix,
                ticket.ClientOrderId + FundingTake.TakeSuffix,
                cancellationToken,
                placeTake: false,
                lastPriceTrigger: true);
            error = result.HasWorkingStop ? null : result.StopError ?? "Stop was not accepted.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = ex.Message;
        }

        await MutateAsync(() =>
        {
            ticket.StopPrice = stop;
            ticket.StopPlaced = error is null;
        });
        if (error is null)
        {
            return;
        }

        if (ProtectiveOrderMath.IsImmediateTrigger(error))
        {
            await CloseAsync(connector, ticket, "The price was already past the " + options.ShortStopPercent.ToString("0.##", CultureInfo.InvariantCulture) + "% stop. Closed at the market.", cancellationToken);
            return;
        }

        _logger.LogWarning("FundingTake {Symbol} stop was not accepted ({Error}). The worker watches the last price every second instead.", ticket.Symbol, error);
    }

    private async Task HoldAsync(
        IExchangeConnector connector,
        IPublicMarketDataClient market,
        FundingTicket ticket,
        FundingTakeOptions options,
        CancellationToken cancellationToken)
    {
        if (!ticket.StopPlaced)
        {
            await PlaceStopAsync(connector, ticket, options, cancellationToken);
            if (ticket.Closed)
            {
                return;
            }
        }

        var opposite = FundingTake.Opposite(Signal(ticket.Side));
        var exitAt = FundingTake.OppositeExitAt(ticket.OppositeOpenedAt ?? ServerNow(), options);

        // The stop on Binance protects the position, so nothing is asked until the hold ends.
        // The close step then finds out whether the stop already closed it.
        if (ticket.StopPlaced)
        {
            await WaitUntilAsync(exitAt, cancellationToken);
            return;
        }

        while (true)
        {
            var left = exitAt - ServerNow();
            if (left <= TimeSpan.Zero)
            {
                return;
            }

            var pause = TimeSpan.FromSeconds(1);
            await WaitUntilAsync(ServerNow() + (left < pause ? left : pause), cancellationToken);
            if (ServerNow() >= exitAt)
            {
                return;
            }

            decimal price;
            try
            {
                price = await market.GetLastPriceAsync(ticket.Symbol, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "FundingTake {Symbol} last price was not read.", ticket.Symbol);
                continue;
            }

            if (FundingTake.StopHit(opposite, ticket.OppositeEntry, price, options.ShortStopPercent))
            {
                await CloseAsync(connector, ticket, "The " + options.ShortStopPercent.ToString("0.##", CultureInfo.InvariantCulture) + "% stop was hit (watched by the worker). Closed at the market.", cancellationToken);
                return;
            }
        }
    }

    /// <summary>
    /// Closes the position of this ticket with reduce-only market orders. A position from another book is left open.
    /// The own stop rests until the coin is flat. Returns false when Binance could not confirm it is flat.
    /// </summary>
    private async Task<bool> CloseAsync(IExchangeConnector connector, FundingTicket ticket, string reason, CancellationToken cancellationToken)
    {
        var owned = false;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var (read, position) = await ReadPositionAsync(connector, ticket.Symbol, 3, cancellationToken);
            if (!read)
            {
                continue;
            }

            if (position is null)
            {
                await CancelOwnStopAsync(connector, ticket, cancellationToken);
                var stoppedOut = attempt == 0 && ticket.Phase == FundingTakePhases.Opposite && ticket.StopPlaced;
                await MarkClosedAsync(ticket, stoppedOut ? "The stop closed it on Binance before the hold ended." : reason);
                return true;
            }

            if (!owned)
            {
                var ours = await OwnsLiveAsync(connector, ticket, position, cancellationToken);
                if (ours is null)
                {
                    _logger.LogWarning("FundingTake {Symbol} flip order could not be read, so the open position was not closed yet. The next scan tries again.", ticket.Symbol);
                    return false;
                }

                if (ours == false)
                {
                    await MarkClosedAsync(ticket, "The coin is held by another book. Funding Take left it open.");
                    return true;
                }

                owned = true;
            }

            if (attempt == 3)
            {
                break;
            }

            var count = 0;
            await MutateAsync(() => count = ++ticket.CloseAttempts);
            var clientId = ticket.ClientOrderId + FundingTake.CloseSuffix
                + (count > 1 ? count.ToString(CultureInfo.InvariantCulture) : string.Empty);
            var order = await SendAsync(
                connector,
                DeskOrders.ReduceOnlyMarket(
                    clientId,
                    ticket.Symbol,
                    position.Side == PositionSide.Long ? OrderSide.Sell : OrderSide.Buy,
                    position.Quantity),
                cancellationToken);
            _logger.LogInformation(
                "FundingTake {Symbol} close {Side} {Quantity}: filled {Filled}.",
                ticket.Symbol,
                position.Side,
                position.Quantity,
                order?.FilledQuantity);
            await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);
        }

        _logger.LogError("FundingTake {Symbol} could not be confirmed flat. The next scan tries again.", ticket.Symbol);
        return false;
    }

    /// <summary>
    /// True when the live position is the one this ticket opened. A flip that filled before its result was saved leaves
    /// the ticket on the receiving side with the opposite side open, so the flip order itself is asked. Null means
    /// Binance could not say, and the position must stay tracked.
    /// </summary>
    private async Task<bool?> OwnsLiveAsync(IExchangeConnector connector, FundingTicket ticket, ExchangePosition live, CancellationToken cancellationToken)
    {
        IReadOnlyList<string?> working = [];
        try
        {
            working = (await connector.GetOpenOrdersAsync(ticket.Symbol, cancellationToken)).Select(order => (string?)order.ClientOrderId).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "FundingTake {Symbol} open orders were not read before the close. The side, size and entry price decide.", ticket.Symbol);
        }

        var liveSide = LiveSide(live);
        var opposite = FundingTake.Opposite(Signal(ticket.Side));
        if (ticket.Phase == FundingTakePhases.Opposite)
        {
            var expected = ticket.OppositeQuantity > 0m ? ticket.OppositeQuantity : ticket.Quantity;
            return DeskOwnership.Owns(ticket.ClientOrderId, opposite, expected, ticket.OppositeEntry, liveSide, live.Quantity, live.EntryPrice, working);
        }

        if (DeskOwnership.Owns(ticket.ClientOrderId, Signal(ticket.Side), ticket.Quantity, ticket.Entry, liveSide, live.Quantity, live.EntryPrice, working))
        {
            return true;
        }

        if (!ticket.FlipSent || !ExternalBook.DeskOwnsPosition(opposite, ticket.Quantity, liveSide, live.Quantity))
        {
            return false;
        }

        var flip = await LookupAsync(connector, ticket.ClientOrderId + FundingTake.FlipSuffix, ticket.Symbol, cancellationToken);
        if (flip is null)
        {
            return null;
        }

        return flip.Order is { FilledQuantity: > 0m } filled
            && DeskOwnership.Owns(ticket.ClientOrderId, opposite, ticket.Quantity, filled.AverageFillPrice ?? 0m, liveSide, live.Quantity, live.EntryPrice, working);
    }

    private static string LiveSide(ExchangePosition position) =>
        position.Side == PositionSide.Short ? "Short" : "Long";

}
