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
    private async Task MutateAsync(Action change)
    {
        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            change();
            await SaveLockedAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private Task SaveLockedAsync() => SaveAsync(StatePath(_root), _book);

    /// <summary>
    /// Realized PnL of every fill on the coin while the ticket was open (both sides), plus the funding payment
    /// when the receiving side was filled before settlement.
    /// </summary>
    private static Task<FundingBook> LoadAsync(string path, CancellationToken cancellationToken) =>
        JsonBookStore.LoadAsync(path, () => new FundingBook(), Normalize, cancellationToken);

    private static void Normalize(FundingBook book)
    {
        foreach (var ticket in book.Tickets)
        {
            if (ticket.Closed)
            {
                ticket.Phase = FundingTakePhases.Closed;
            }
            else if (string.IsNullOrWhiteSpace(ticket.Phase))
            {
                // Tickets from the hold-through-settlement version: the position is open on the funding side.
                ticket.Phase = FundingTakePhases.Receive;
                ticket.EntrySent = true;
                ticket.FlipSent = true;
            }
        }
    }

    private static Task SaveAsync(string path, FundingBook book) =>
        JsonBookStore.SaveAsync(path, book, Json);

    private static string StatePath(string root) =>
        Path.Combine(root, "artifacts", "data", "funding-take", "state.json");


    private sealed class EventRun
    {
        private volatile string? _cancelReason;

        public Task Task { get; set; } = Task.CompletedTask;

        /// <summary>Set by the scan before the entry second. Ignored once the entry order is out.</summary>
        public string? CancelReason => _cancelReason;

        public void Cancel(string reason) => _cancelReason ??= reason;
    }

    private sealed class FundingBook
    {
        public List<FundingTicket> Tickets { get; set; } = [];
    }

    private sealed class FundingTicket
    {
        public string Symbol { get; set; } = string.Empty;

        /// <summary>The side that receives funding (Long or Short). The opposite side is derived from it.</summary>
        public string Side { get; set; } = "Long";
        public string Phase { get; set; } = string.Empty;
        public decimal Entry { get; set; }
        public decimal Quantity { get; set; }
        public decimal FundingRate { get; set; }
        public DateTimeOffset FundingAt { get; set; }
        public DateTimeOffset? ArmedAt { get; set; }
        public DateTimeOffset? EnteredAt { get; set; }
        public DateTimeOffset? EntrySentAt { get; set; }
        public bool EntrySent { get; set; }
        public bool FundingMissed { get; set; }
        public bool FlipSent { get; set; }
        public DateTimeOffset? FlipSentAt { get; set; }
        public decimal OppositeEntry { get; set; }
        public decimal OppositeQuantity { get; set; }
        public DateTimeOffset? OppositeOpenedAt { get; set; }
        public string ClientOrderId { get; set; } = string.Empty;
        public decimal TickSize { get; set; }
        public decimal StopPrice { get; set; }
        public decimal Leverage { get; set; }
        public bool StopPlaced { get; set; }
        public int CloseAttempts { get; set; }
        public decimal? RealizedPnl { get; set; }
        public bool Closed { get; set; }
        public DateTimeOffset? ClosedAt { get; set; }
        public string? CloseReason { get; set; }
    }
}
