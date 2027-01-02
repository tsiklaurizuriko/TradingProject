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
    private async Task RememberPnlAsync(IExchangeConnector connector, PumpBook book, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var symbols = book.Tickets
            .Where(ticket => ticket.Closed && !ticket.AddPending && (ticket.RealizedPnl is null || ticket.ClosedAt is null) && !string.IsNullOrWhiteSpace(ticket.Symbol))
            .Select(ticket => ticket.Symbol)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToList();
        foreach (var symbol in symbols)
        {
            var fills = await connector.RecentFillPnlAsync(symbol, cancellationToken);
            if (fills is null)
            {
                continue;
            }

            var tickets = book.Tickets
                .Where(ticket => ticket.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
                .OrderBy(ticket => ticket.EnteredAt)
                .ToList();
            for (var index = 0; index < tickets.Count; index++)
            {
                var ticket = tickets[index];
                if (!ticket.Closed || ticket.AddPending || (ticket.RealizedPnl is not null && ticket.ClosedAt is not null))
                {
                    continue;
                }

                var from = ticket.EnteredAt;
                if (ticket.Quantity <= 0m)
                {
                    var quantity = PumpRealizedPnl.EntryQuantity(fills, from);
                    if (quantity > 0m)
                    {
                        ticket.Quantity = quantity;
                    }
                }

                if (PumpRealizedPnl.TryClose(fills, from, ticket.Quantity, out var close))
                {
                    if (ticket.RealizedPnl is not { } previous || previous != close.Realized)
                    {
                        _logger.LogInformation(
                            "UnexplainedPump {Symbol} result is {Pnl} from the fills that closed this short.",
                            ticket.Symbol,
                            close.Realized);
                    }

                    ticket.RealizedPnl = close.Realized;
                    ticket.ClosedAt = close.ClosedAt;
                }
                else if (ticket.RealizedPnl is not null)
                {
                    ticket.ClosedAt ??= now;
                }
            }
        }
    }

    private static async Task PublishAsync(
        string root,
        PumpBook book,
        LiveAccountSnapshot account,
        List<UnexplainedPumpCheckRow> fresh,
        bool enabled,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var previous = UnexplainedPumpDeskStore.Read(root);
        var desk = new UnexplainedPumpDeskFile
        {
            Enabled = enabled,
            LastScanUtc = now,
            Positions = book.Tickets
                .Where(ticket => !ticket.Pending)
                .Select(ticket =>
                {
                    var live = account.OpenPositions.FirstOrDefault(position =>
                        position.Symbol.Equals(ticket.Symbol, StringComparison.OrdinalIgnoreCase) && position.Side == "Short");
                    return new UnexplainedPumpPositionRow
                    {
                        Coin = ticket.Symbol,
                        Side = "Short",
                        Entry = ticket.AverageEntry > 0m ? ticket.AverageEntry : ticket.Entry,
                        PumpHigh = ticket.PumpHigh,
                        Mark = live?.MarkPrice,
                        OpenedAt = ticket.EnteredAt,
                        Open = !ticket.Closed,
                        CloseReason = ticket.CloseReason,
                        Quantity = ticket.Quantity > 0m ? ticket.Quantity : live?.Quantity ?? 0m,
                        Pnl = ticket.Closed ? ticket.RealizedPnl : live?.UnrealizedPnL,
                        PnlKnown = ticket.Closed ? ticket.RealizedPnl is not null : live is not null
                    };
                })
                .OrderByDescending(row => row.Open)
                .ThenByDescending(row => row.OpenedAt)
                .ToList(),
            Decisions = UnexplainedPumpDeskStore.Merge(fresh, previous.Decisions)
        };
        await UnexplainedPumpDeskStore.WriteAsync(root, desk, cancellationToken);
    }
}
