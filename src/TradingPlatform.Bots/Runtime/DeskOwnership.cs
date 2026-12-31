using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Errors;

namespace TradingPlatform.Bots;

/// <summary>
/// Decides whether the live position on a coin is the one a desk ticket opened. An order the operator adds by hand
/// next to it does not change who opened it, and a position opened by hand after the desk's own one closed is not the desk's.
/// </summary>
public static class DeskOwnership
{
    /// <summary>Binance reports the same entry price for the whole life of a position. The gap only allows for a fill price that was read late.</summary>
    private const decimal EntryTolerance = 0.005m;

    /// <summary>Wider while an order of this ticket still rests, because letting go of a real position is worse.</summary>
    private const decimal EntryToleranceWithOwnOrder = 0.02m;

    public static bool Owns(
        string clientOrderId,
        string side,
        decimal quantity,
        decimal entry,
        string liveSide,
        decimal liveQuantity,
        decimal liveEntry,
        IEnumerable<string?> openClientIds)
    {
        if (!ExternalBook.DeskOwnsPosition(side, quantity, liveSide, liveQuantity))
        {
            return false;
        }

        var ids = openClientIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToList();
        var own = ids.Any(id => IsOwnOrder(id, clientOrderId));
        if (entry > 0m && liveEntry > 0m)
        {
            return Math.Abs(liveEntry - entry) / entry <= (own ? EntryToleranceWithOwnOrder : EntryTolerance);
        }

        // No entry price to compare. Only an order from somewhere else says the coin changed hands.
        return own || ids.Count == 0;
    }

    /// <summary>The entry order of the ticket or any of its stops and closes (<c>{id}-sl</c>, <c>{id}-s2</c>, <c>{id}-tp</c>).</summary>
    public static bool IsOwnOrder(string? openClientId, string? clientOrderId) =>
        !string.IsNullOrWhiteSpace(openClientId)
        && !string.IsNullOrWhiteSpace(clientOrderId)
        && (openClientId.Equals(clientOrderId, StringComparison.OrdinalIgnoreCase)
            || openClientId.StartsWith(clientOrderId + "-", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Cancels the ticket's own orders and leaves orders placed by hand. Throws when one of them may still be resting,
    /// so callers do not assume the old stop is gone.
    /// </summary>
    public static async Task CancelOwnOrdersAsync(IExchangeConnector connector, string symbol, string clientOrderId, CancellationToken cancellationToken)
    {
        var open = await connector.GetOpenOrdersAsync(symbol, cancellationToken);
        var own = open.Where(order => IsOwnOrder(order.ClientOrderId, clientOrderId)).ToList();
        if (own.Count == 0)
        {
            return;
        }

        foreach (var order in own)
        {
            await connector.CancelOrderAsync(symbol, order.ClientOrderId, null, cancellationToken);
        }

        var left = await connector.GetOpenOrdersAsync(symbol, cancellationToken);
        if (left.Any(order => IsOwnOrder(order.ClientOrderId, clientOrderId)))
        {
            throw new DomainException(ErrorCodes.ExchangeUnavailable, $"Not every {symbol} order of this desk was cancelled.");
        }
    }
}
