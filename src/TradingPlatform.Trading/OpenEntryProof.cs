using TradingPlatform.Application.Trading;

namespace TradingPlatform.Trading;

/// <summary>
/// When a bot entered an open coin. The reconciler, the engine, and the position list must agree on it,
/// or a bot drops a position it opened and nobody protects it.
/// </summary>
internal static class OpenEntryProof
{
    private static readonly TimeSpan SameEntry = TimeSpan.FromMinutes(1);

    /// <summary>The latest bot order on the coin. An entry that is partly filled or still waiting for its fee counts.</summary>
    public static DateTimeOffset? ClaimedAt(IEnumerable<StrategyEntryClaim> claims, string symbol, Guid? botId = null)
    {
        var key = IsolatedOccupancy.CoinKey(symbol);
        return claims
            .Where(claim =>
                (botId is null || claim.BotId == botId)
                && string.Equals(IsolatedOccupancy.CoinKey(claim.Symbol), key, StringComparison.OrdinalIgnoreCase))
            .Select(claim => (DateTimeOffset?)claim.CreatedAt)
            .DefaultIfEmpty()
            .Max();
    }

    /// <summary>
    /// A market entry that filled in part and then expired leaves no claim. The open trade written with the local row
    /// still names the bot. It counts only for the same coin, the live side, and the same moment as the row.
    /// </summary>
    public static async Task<DateTimeOffset?> TradeOpenedAtAsync(
        ITradingStore store,
        Guid botId,
        string symbol,
        DateTimeOffset rowOpenedAt,
        string liveSide,
        CancellationToken cancellationToken)
    {
        if (botId == Guid.Empty)
        {
            return null;
        }

        var trade = await store.GetOpenTradeAsync(botId, cancellationToken);
        return trade is { EntryOrderId: not null }
            && string.Equals(IsolatedOccupancy.CoinKey(trade.Symbol), IsolatedOccupancy.CoinKey(symbol), StringComparison.OrdinalIgnoreCase)
            && ExternalBook.SameSide(trade.Side.ToString(), liveSide)
            && (trade.OpenedAt - rowOpenedAt).Duration() <= SameEntry
                ? trade.OpenedAt
                : null;
    }
}
