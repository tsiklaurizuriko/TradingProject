using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Trading;

namespace TradingPlatform.Bots;

/// <summary>
/// The desk side of <see cref="CoinEntryGate"/>. A desk holds the coin from its last "is it free" read until its order
/// is settled, so neither another desk nor a strategy bot can enter in between.
/// </summary>
public static class DeskEntryGate
{
    public static Task<IDisposable> HoldAsync(string symbol, CancellationToken cancellationToken) =>
        CoinEntryGate.HoldAsync(symbol, cancellationToken);

    /// <summary>Asks Binance, not the cached snapshot. Null means the coin has no position and no open order.</summary>
    public static async Task<string?> BusyAsync(IExchangeConnector connector, string symbol, CancellationToken cancellationToken)
    {
        try
        {
            var positions = await connector.GetOpenPositionsAsync(cancellationToken);
            if (positions.Any(position => position.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase) && position.Quantity > 0m))
            {
                return "This coin already has an open position.";
            }

            var orders = await connector.GetOpenOrdersAsync(symbol, cancellationToken);
            return orders.Any(order => order.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
                ? "This coin already has an open order."
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return "Binance could not confirm that this coin is free. No order.";
        }
    }
}
