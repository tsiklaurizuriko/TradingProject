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
    private static Task<PumpBook> LoadAsync(string path, CancellationToken cancellationToken) =>
        JsonBookStore.LoadAsync(path, () => new PumpBook(), book => book.Asks ??= [], cancellationToken);

    /// <summary>Written to a temp file and swapped in, so a crash mid-write leaves the last good state and a .bak copy.</summary>
    private static Task SaveAsync(string path, PumpBook book, CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        return JsonBookStore.SaveAsync(path, book, Json);
    }

    private static string StatePath(string root) =>
        Path.Combine(root, "artifacts", "data", "pump-shorts", "state.json");


    private sealed class PumpBook
    {
        public List<PumpTicket> Tickets { get; set; } = [];

        public List<PumpAskRecord> Asks { get; set; } = [];
    }

    private sealed class PumpTicket
    {
        public string Symbol { get; set; } = string.Empty;
        public string Day { get; set; } = string.Empty;
        public decimal PumpHigh { get; set; }
        public decimal Entry { get; set; }
        public DateTimeOffset EnteredAt { get; set; }
        public string ClientOrderId { get; set; } = string.Empty;
        public decimal Quantity { get; set; }
        public decimal BestMark { get; set; }
        public DateTimeOffset BestMarkAt { get; set; }

        /// <summary>Lowest mark whose 5-minute bar has closed. The follow stop is measured from this, not from a low that is still printing.</summary>
        public decimal TrailMark { get; set; }
        public decimal DisasterStop { get; set; }
        public decimal RestingStop { get; set; }
        public int StopRevision { get; set; }
        public bool StopExposed { get; set; }
        public int CloseAttempts { get; set; }
        public decimal? RealizedPnl { get; set; }
        public bool Closed { get; set; }
        public DateTimeOffset? ClosedAt { get; set; }
        public string? CloseReason { get; set; }

        /// <summary>The 24-hour rise has printed back under the pump line since this short finished.</summary>
        public bool Cooled { get; set; }

        /// <summary>The stop hit before the drop started, so this high is still open for one more short.</summary>
        public bool WickRetry { get; set; }

        /// <summary>This short is that one retry. A second wick closes the high.</summary>
        public bool FollowsWick { get; set; }

        /// <summary>This short followed a loss in the same pump, before the rise cooled.</summary>
        public bool LossReentry { get; set; }

        /// <summary>USDT added to the Isolated position after the fill to keep liquidation above the stop.</summary>
        public decimal MarginAdded { get; set; }

        public DateTimeOffset? MarginAddedAt { get; set; }

        /// <summary>Saved before the entry order goes out and cleared once Binance says what it did.</summary>
        public bool Pending { get; set; }

        /// <summary>
        /// Entry of the whole short after the add, as Binance reports it. Zero before the add. <see cref="Entry"/> stays the first
        /// entry, which the drop, the trail and the stop are measured from. <see cref="Quantity"/> includes the add.
        /// </summary>
        public decimal AverageEntry { get; set; }
        public decimal AddQuantity { get; set; }
        public decimal AddPrice { get; set; }

        /// <summary>Saved before the add goes out and cleared once Binance says what it did. The add is never sent twice.</summary>
        public bool AddPending { get; set; }
        public DateTimeOffset? AddSentAt { get; set; }
        public DateTimeOffset? AddedAt { get; set; }

        /// <summary>Binance refused the add or it never filled. This short stays at its first size.</summary>
        public bool AddRefused { get; set; }
    }

}
