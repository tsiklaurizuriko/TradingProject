using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Domain.Trading;

namespace TradingPlatform.Bots;

/// <summary>Reduce-only market close used by the desk workers. Client order ids stay with the caller.</summary>
public static class DeskOrders
{
    public static PlaceOrderRequest ReduceOnlyMarket(string clientOrderId, string symbol, OrderSide side, decimal quantity) =>
        new(clientOrderId, symbol, side, OrderType.Market, quantity, null, TimeSpan.FromSeconds(5), ReduceOnly: true);
}
