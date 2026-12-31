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
    private async Task CloseExpiredHorizonsAsync(
        NewsDatabase database,
        IExchangeConnector connector,
        LiveAccountSnapshot account,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var accountFresh = account.HasKeys && account.FuturesBookFresh && account.UpdatedAt is { } updated && now - updated <= TimeSpan.FromMinutes(2);
        if (accountFresh)
        {
            foreach (var row in await database.ListOpenExecutionsAsync(cancellationToken))
            {
                var held = account.OpenPositions.Any(item => string.Equals(item.Symbol, row.Symbol, StringComparison.OrdinalIgnoreCase) && item.Quantity > 0m);
                var seenSinceFill = account.UpdatedAt > row.OrderFilledAtUtc!.Value.AddMinutes(1);
                if (!held && seenSinceFill)
                {
                    await CancelLeftoversAsync(connector, row, cancellationToken);
                    row.ClosedAtUtc = now;
                    row.ExitReason = "flat";
                    row.HoldingSeconds = row.OrderFilledAtUtc is { } filled ? (long)(now - filled).TotalSeconds : null;
                }
            }

            await database.SaveAsync(cancellationToken);
        }

        foreach (var row in await database.ListHorizonExitsAsync(now, cancellationToken))
        {
            var position = account.OpenPositions.FirstOrDefault(item => string.Equals(item.Symbol, row.Symbol, StringComparison.OrdinalIgnoreCase));
            if (position is null || position.Quantity <= 0m)
            {
                if (accountFresh)
                {
                    row.ClosedAtUtc = now;
                    row.ExitReason = "flat";
                    row.HoldingSeconds = row.OrderFilledAtUtc is { } filled ? (long)(now - filled).TotalSeconds : null;
                }

                continue;
            }

            var newsOrders = account.OpenOrders
                .Where(order => string.Equals(order.Symbol, row.Symbol, StringComparison.OrdinalIgnoreCase))
                .Select(order => order.ClientOrderId);
            if (!DeskOwnership.Owns(row.ClientOrderId ?? string.Empty, row.Side, row.Quantity, row.EntryPrice, position.Side, position.Quantity, position.EntryPrice, newsOrders))
            {
                if (accountFresh)
                {
                    row.ClosedAtUtc = now;
                    row.ExitReason = "flat";
                    row.HoldingSeconds = row.OrderFilledAtUtc is { } filled ? (long)(now - filled).TotalSeconds : null;
                }

                continue;
            }

            var closeSide = row.Side == "SHORT" ? OrderSide.Buy : OrderSide.Sell;
            var clientId = string.IsNullOrWhiteSpace(row.ClientOrderId) ? "news-hz" : row.ClientOrderId + "-hz";
            try
            {
                var closed = await connector.PlaceOrderAsync(
                    DeskOrders.ReduceOnlyMarket(clientId, row.Symbol, closeSide, position.Quantity),
                    cancellationToken);
                if (closed.FilledQuantity < position.Quantity)
                {
                    _logger.LogWarning("News horizon close filled {Filled} of {Quantity} on {Symbol}. It is closed again on the next cycle.", closed.FilledQuantity, position.Quantity, row.Symbol);
                    continue;
                }

                await CancelLeftoversAsync(connector, row, cancellationToken);
                row.ClosedAtUtc = now;
                row.ExitReason = "horizon";
                row.HoldingSeconds = row.OrderFilledAtUtc is { } filled ? (long)(now - filled).TotalSeconds : null;
                _logger.LogInformation(
                    "{Stage} {EventId} {Symbol} {Decision} {Confidence} {Impact} {Latency} {Model} {Reason}",
                    "PositionClosed",
                    row.EventDedupKey,
                    row.Symbol,
                    row.Side,
                    0,
                    0,
                    row.HoldingSeconds ?? 0,
                    string.Empty,
                    "horizon");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "News horizon close failed for {Symbol}", row.Symbol);
            }
        }

        await database.SaveAsync(cancellationToken);
        await SettleClosedAsync(database, connector, now, cancellationToken);
    }

    /// <summary>A stop or take left on a flat coin would close a position somebody opens there later.</summary>
    private async Task CancelLeftoversAsync(IExchangeConnector connector, NewsTradeExecution row, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(row.ClientOrderId))
        {
            return;
        }

        try
        {
            await connector.CancelOrderAsync(row.Symbol, row.ClientOrderId + "-sl", null, cancellationToken);
            await connector.CancelOrderAsync(row.Symbol, row.ClientOrderId + "-tp", null, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "News stop and take on {Symbol} were not cancelled after the close.", row.Symbol);
        }
    }

    private async Task SettleClosedAsync(NewsDatabase database, IExchangeConnector connector, DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (var row in await database.ListUnsettledExecutionsAsync(now.AddDays(-7), cancellationToken))
        {
            try
            {
                var fills = await connector.RecentFillPnlAsync(row.Symbol, cancellationToken);
                if (fills is null || !NewsRealizedPnl.TryClose(fills, row.OrderFilledAtUtc!.Value, row.Quantity, row.Side, out var close))
                {
                    continue;
                }

                row.RealizedPnL = close.Realized - row.Fees;
                row.ClosedAtUtc = close.ClosedAt;
                row.HoldingSeconds = (long)(close.ClosedAt - row.OrderFilledAtUtc!.Value).TotalSeconds;
                if (row.ExitReason == "flat")
                {
                    row.ExitReason = NewsRealizedPnl.ExitReason(close.AveragePrice, row.StopLossPrice, row.TakeProfitPrice);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "News close result was unavailable for {Symbol}", row.Symbol);
            }
        }

        await database.SaveAsync(cancellationToken);
    }

}
