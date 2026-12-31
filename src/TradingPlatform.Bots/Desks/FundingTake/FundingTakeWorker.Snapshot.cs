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
    private async Task RememberPnlAsync(IExchangeConnector connector, CancellationToken cancellationToken)
    {
        var serverNow = ServerNow();
        List<FundingTicket> pending;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            pending = _book.Tickets
                .Where(ticket => ticket.Closed
                                 && ticket.RealizedPnl is null
                                 && ticket.EnteredAt is not null
                                 && ticket.ClosedAt is { } closed
                                 && serverNow - closed > TimeSpan.FromSeconds(10)
                                 && serverNow - closed < TimeSpan.FromMinutes(30)
                                 && (!_pnlTriedAt.TryGetValue(Key(ticket), out var tried) || serverNow - tried >= TimeSpan.FromMinutes(1)))
                .ToList();
            foreach (var ticket in pending)
            {
                _pnlTriedAt[Key(ticket)] = serverNow;
            }
        }
        finally
        {
            _gate.Release();
        }

        foreach (var symbol in pending.Select(ticket => ticket.Symbol).Distinct(StringComparer.OrdinalIgnoreCase).Take(4))
        {
            IReadOnlyList<ExchangeFillPnl>? fills;
            try
            {
                fills = await connector.RecentFillPnlAsync(symbol, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "FundingTake {Symbol} fills were not read.", symbol);
                continue;
            }

            if (fills is null)
            {
                continue;
            }

            foreach (var ticket in pending.Where(item => item.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase)))
            {
                var from = ticket.EnteredAt!.Value.AddSeconds(-2);
                var to = ticket.ClosedAt!.Value.AddSeconds(30);
                var window = fills.Where(fill => fill.Time >= from && fill.Time <= to).ToList();
                if (!window.Any(fill => fill.RealizedPnl != 0m))
                {
                    continue;
                }

                var realized = window.Sum(fill => fill.RealizedPnl);
                var paid = !ticket.FundingMissed && ticket.EnteredAt < ticket.FundingAt && ticket.ClosedAt > ticket.FundingAt;
                var funding = paid ? FundingTake.FundingCash(Signal(ticket.Side), ticket.FundingRate, ticket.Quantity, ticket.Entry) : 0m;
                await MutateAsync(() => ticket.RealizedPnl = realized + funding);
            }
        }
    }

    private async Task PublishAsync(
        LiveAccountSnapshot account,
        List<FundingTakeCheckRow> fresh,
        bool enabled,
        CancellationToken cancellationToken)
    {
        var serverNow = ServerNow();
        var options = _options.CurrentValue ?? new FundingTakeOptions();
        List<FundingTakePositionRow> rows;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            // A prepared coin that never got its entry is not a trade. Its reason goes to the checks, not to the history.
            rows = _book.Tickets
                .Where(ticket => !(ticket.Closed && ticket.EnteredAt is null))
                .Select(ticket => Row(ticket, account, options, serverNow))
                .ToList();
            fresh.AddRange(_book.Tickets
                .Where(ticket => ticket.Closed && ticket.EnteredAt is null && ticket.ClosedAt is { } at && serverNow - at < TimeSpan.FromMinutes(10))
                .Select(ticket => new FundingTakeCheckRow
                {
                    At = ticket.ClosedAt!.Value,
                    Coin = ticket.Symbol,
                    Signal = Signal(ticket.Side),
                    OrderState = "Rejected",
                    Reason = ticket.CloseReason ?? "Not entered.",
                    FundingRate = ticket.FundingRate,
                    FundingAt = ticket.FundingAt
                }));
        }
        finally
        {
            _gate.Release();
        }

        var previous = FundingTakeDeskStore.Read(_root);
        var desk = new FundingTakeDeskFile
        {
            Enabled = enabled,
            LastScanUtc = DateTimeOffset.UtcNow,
            Positions = rows
                .OrderByDescending(row => row.Open)
                .ThenByDescending(row => row.OpenedAt)
                .ToList(),
            Decisions = FundingTakeDeskStore.Merge(fresh, previous.Decisions)
        };
        await FundingTakeDeskStore.WriteAsync(_root, desk, cancellationToken);
    }

    private static FundingTakePositionRow Row(FundingTicket ticket, LiveAccountSnapshot account, FundingTakeOptions options, DateTimeOffset serverNow)
    {
        var onOpposite = ticket.Phase == FundingTakePhases.Opposite;
        var signal = onOpposite ? FundingTake.Opposite(Signal(ticket.Side)) : Signal(ticket.Side);
        var side = FundingTake.IsLong(signal) ? "Long" : "Short";
        var live = ticket.Closed || ticket.Phase == FundingTakePhases.Armed
            ? null
            : account.OpenPositions.FirstOrDefault(position =>
                position.Symbol.Equals(ticket.Symbol, StringComparison.OrdinalIgnoreCase) && position.Side == side && position.Quantity > 0m);
        var paid = !ticket.FundingMissed && ticket.EnteredAt is { } entered && entered < ticket.FundingAt && serverNow >= ticket.FundingAt;
        var fundingCash = paid ? FundingTake.FundingCash(Signal(ticket.Side), ticket.FundingRate, ticket.Quantity, ticket.Entry) : 0m;
        decimal? openPnl = live is null ? null : live.UnrealizedPnL + fundingCash;
        var stage = ticket.Phase switch
        {
            FundingTakePhases.Armed => "Prepared. Enters at " + FundingTake.EntryAt(ticket.FundingAt, options).ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            FundingTakePhases.Opposite => "Opposite side. Closes at "
                + FundingTake.OppositeExitAt(ticket.OppositeOpenedAt ?? serverNow, options).ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                + (ticket.StopPrice > 0m ? ", stop " + ticket.StopPrice.ToString("0.########", CultureInfo.InvariantCulture) : string.Empty),
            FundingTakePhases.Closed => "Closed",
            _ => ticket.Closed ? "Closed" : "Collecting funding. Flips at " + FundingTake.FlipAt(ticket.FundingAt, options).ToString("HH:mm:ss", CultureInfo.InvariantCulture)
        };

        return new FundingTakePositionRow
        {
            Coin = ticket.Symbol,
            Side = side,
            Entry = onOpposite ? ticket.OppositeEntry : ticket.Phase == FundingTakePhases.Armed ? 0m : ticket.Entry,
            Mark = live?.MarkPrice,
            FundingRate = ticket.FundingRate,
            FundingAt = ticket.FundingAt,
            OpenedAt = ticket.EnteredAt ?? ticket.ArmedAt ?? ticket.FundingAt,
            Open = !ticket.Closed,
            CloseReason = ticket.CloseReason,
            Quantity = onOpposite ? ticket.OppositeQuantity : ticket.Quantity,
            Pnl = ticket.Closed ? ticket.RealizedPnl : openPnl,
            PnlKnown = ticket.Closed ? ticket.RealizedPnl is not null : live is not null,
            Stage = stage
        };
    }

}
