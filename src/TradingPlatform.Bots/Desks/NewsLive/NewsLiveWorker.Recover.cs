using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingPlatform.Application.Abstractions;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.News;
using TradingPlatform.Domain.Positions;
using TradingPlatform.Domain.Trading;
using TradingPlatform.Infrastructure.Persistence;

namespace TradingPlatform.Bots;

public sealed partial class NewsLiveWorker
{
    private const string Sending = NewsTradeExecution.SendingStatus;

    /// <summary>Filled, and no working stop is confirmed yet.</summary>
    private const string Unprotected = "UNPROTECTED";

    /// <summary>After this an entry order Binance does not know, or ended without a fill, cannot fill any more.</summary>
    private static readonly TimeSpan EntrySettle = TimeSpan.FromSeconds(30);

    private bool _ordersUnsettled;

    /// <summary>
    /// Finishes entries whose result or stop was not confirmed: a timeout, a restart in the middle of the order, a refused
    /// stop. Runs on every pass, also while news trading is stopped, because the position is already open.
    /// </summary>
    private async Task RecoverOrdersAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var database = services.GetRequiredService<TradingDbContext>();
        var since = DateTimeOffset.UtcNow.AddDays(-3);
        var rows = await database.NewsTradeExecutions
            .Where(row => row.ClosedAtUtc == null
                && row.OrderRequestedAtUtc != null
                && row.OrderRequestedAtUtc >= since
                && (row.Status == Sending || row.Status == Unprotected))
            .ToListAsync(cancellationToken);
        _ordersUnsettled = rows.Count > 0;
        if (rows.Count == 0
            || services.GetRequiredService<IOptions<TradingOptions>>().Value.VenueKind != TradingVenueKind.Live
            || !await services.GetRequiredService<IWorkerLease>().HoldAsync(WorkerLeaseNames.NewsTrading, cancellationToken)
            || await LiveDeskConnector.ResolveAsync(services, cancellationToken) is not { } connector)
        {
            return;
        }

        foreach (var row in rows)
        {
            try
            {
                await RecoverOrderAsync(connector, row, () => database.SaveChangesAsync(cancellationToken), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "News order {ClientId} on {Symbol} is still not settled. It is checked again.", row.ClientOrderId, row.Symbol);
            }

            await database.SaveChangesAsync(cancellationToken);
        }

        _ordersUnsettled = rows.Any(row => row.ClosedAtUtc is null && row.Status is Sending or Unprotected);
    }

    private async Task RecoverOrderAsync(IExchangeConnector connector, NewsTradeExecution row, Func<Task> save, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (row.Status == Sending)
        {
            var lookup = await connector.GetOrderAsync(row.ClientOrderId, null, row.Symbol, cancellationToken);
            var settled = now - row.OrderRequestedAtUtc!.Value > EntrySettle;
            if (lookup.Order is not { FilledQuantity: > 0m } fill)
            {
                if (settled && (lookup.Kind == OrderLookupKind.ConfirmedAbsent || EndedWithoutFill(lookup.Order)))
                {
                    row.Status = "NOT_FILLED";
                    _logger.LogInformation("News order {ClientId} on {Symbol} did not fill.", row.ClientOrderId, row.Symbol);
                }

                return;
            }

            if (fill.Status == OrderStatus.PartiallyFilled && !settled)
            {
                return;
            }

            TakeFill(row, fill, fill.ExchangeTimestamp ?? row.OrderRequestedAtUtc.Value);
            _logger.LogWarning("News order {ClientId} on {Symbol} was confirmed late: {Quantity} at {Price}.", row.ClientOrderId, row.Symbol, row.Quantity, row.EntryPrice);
            await save();
        }

        var position = (await connector.GetOpenPositionsAsync(cancellationToken))
            .FirstOrDefault(item => item.Symbol.Equals(row.Symbol, StringComparison.OrdinalIgnoreCase) && item.Quantity > 0m);
        if (position is null && now - row.OrderFilledAtUtc!.Value < TimeSpan.FromSeconds(15))
        {
            return;
        }

        var orders = await connector.GetOpenOrdersAsync(row.Symbol, cancellationToken);
        if (position is null
            || !DeskOwnership.Owns(
                row.ClientOrderId ?? string.Empty,
                row.Side,
                row.Quantity,
                row.EntryPrice,
                position.Side == PositionSide.Short ? "Short" : "Long",
                position.Quantity,
                position.EntryPrice,
                orders.Select(order => order.ClientOrderId)))
        {
            row.ClosedAtUtc = now;
            row.ExitReason = "flat";
            row.HoldingSeconds = (long)(now - row.OrderFilledAtUtc!.Value).TotalSeconds;
            row.Status = nameof(OrderStatus.Filled);
            return;
        }

        if (orders.Any(order => string.Equals(order.ClientOrderId, row.ClientOrderId + "-sl", StringComparison.OrdinalIgnoreCase)))
        {
            row.Status = nameof(OrderStatus.Filled);
            return;
        }

        if (await ProtectAsync(connector, row, position.Quantity, cancellationToken) is null)
        {
            row.Status = nameof(OrderStatus.Filled);
        }
    }

    /// <summary>Rests the stop and take. When the stop is refused the position is closed. Returns why it is still open and unprotected, or null.</summary>
    private async Task<string?> ProtectAsync(IExchangeConnector connector, NewsTradeExecution row, decimal quantity, CancellationToken cancellationToken)
    {
        var closeSide = row.Side == "SHORT" ? OrderSide.Buy : OrderSide.Sell;
        ProtectiveStopsResult stops;
        try
        {
            stops = row.StopLossPrice > 0m
                ? await connector.PlaceClosePositionStopsAsync(
                    row.Symbol,
                    closeSide,
                    row.StopLossPrice,
                    row.TakeProfitPrice,
                    row.ClientOrderId + "-sl",
                    row.ClientOrderId + "-tp",
                    cancellationToken)
                : new ProtectiveStopsResult(false, false, "No stop price.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            stops = new ProtectiveStopsResult(false, false, ex.Message);
        }

        if (stops.HasWorkingStop)
        {
            _logger.LogInformation("News {Symbol} {Side} is protected at {Stop}.", row.Symbol, row.Side, row.StopLossPrice);
            return null;
        }

        row.RiskReason = $"Stop failed ({stops.StopError}). The fill was closed with a reduce-only order.";
        try
        {
            var closed = await connector.PlaceOrderAsync(
                DeskOrders.ReduceOnlyMarket(row.ClientOrderId + "-x", row.Symbol, closeSide, quantity),
                cancellationToken);
            if (closed.FilledQuantity >= quantity)
            {
                _logger.LogWarning("News {Symbol} stop was refused ({Error}). The position was closed.", row.Symbol, stops.StopError);
                return null;
            }

            row.RiskReason = $"Stop failed ({stops.StopError}) and the close filled {closed.FilledQuantity} of {quantity}. It is tried again.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            row.RiskReason = $"Stop failed ({stops.StopError}) and the close failed ({ex.Message}). It is tried again.";
        }

        _logger.LogError("News {Symbol} has no stop. {Reason}", row.Symbol, row.RiskReason);
        return row.RiskReason;
    }

    private static bool EndedWithoutFill(ExchangeOrder? order) =>
        order is { FilledQuantity: <= 0m, Status: OrderStatus.Cancelled or OrderStatus.Rejected or OrderStatus.Expired or OrderStatus.Failed };

    private static void TakeFill(NewsTradeExecution row, ExchangeOrder fill, DateTimeOffset filledAt)
    {
        row.ExchangeOrderId = fill.ExchangeOrderId;
        row.EntryPrice = fill.AverageFillPrice is > 0m ? fill.AverageFillPrice.Value : row.EntryPrice;
        row.Quantity = fill.FilledQuantity;
        row.Fees = fill.FeeKnown ? fill.Fee : 0m;
        row.OrderFilledAtUtc = filledAt;
        row.Status = Unprotected;
    }

    /// <summary>
    /// The row that proves an order went out. Null when an earlier order with the same client id is still open or unsettled,
    /// so nothing may be sent.
    /// </summary>
    private static async Task<NewsTradeExecution?> OpenExecutionAsync(TradingDbContext database, NewsTradeExecution planned, CancellationToken cancellationToken)
    {
        var row = await database.NewsTradeExecutions.FirstOrDefaultAsync(item => item.ClientOrderId == planned.ClientOrderId, cancellationToken);
        if (row is null)
        {
            database.NewsTradeExecutions.Add(planned);
            await database.SaveChangesAsync(cancellationToken);
            return planned;
        }

        if (row.OrderFilledAtUtc is not null || row.Status is Sending or Unprotected)
        {
            return null;
        }

        row.EntryPrice = planned.EntryPrice;
        row.Quantity = planned.Quantity;
        row.StopLossPrice = planned.StopLossPrice;
        row.TakeProfitPrice = planned.TakeProfitPrice;
        row.OrderRequestedAtUtc = planned.OrderRequestedAtUtc;
        row.Status = planned.Status;
        await database.SaveChangesAsync(cancellationToken);
        return row;
    }

    /// <summary>Read in a new scope: the operator may have pressed Stop while this cycle was reading news.</summary>
    private async Task<bool> SessionStillRunningAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            return (await scope.ServiceProvider.GetRequiredService<NewsDatabase>().GetOrCreateSessionAsync(cancellationToken)).Running;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The news session could not be read before the order. No order.");
            return false;
        }
    }
}
