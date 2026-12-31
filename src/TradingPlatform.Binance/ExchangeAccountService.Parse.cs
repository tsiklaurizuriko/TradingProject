using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Bots;
using TradingPlatform.Domain.Errors;
using TradingPlatform.Domain.Identity;
using TradingPlatform.Domain.Orders;
using TradingPlatform.Domain.Positions;
using TradingPlatform.Domain.Trades;
using TradingPlatform.Domain.Trading;

namespace TradingPlatform.Binance;

public sealed partial class ExchangeAccountService
{
    private sealed record IncomeRow(string Symbol, decimal Pnl, DateTimeOffset Time, long TranId, string TradeId);

    private sealed record UserTradeFill(
        string OrderId,
        OrderSide Side,
        decimal Price,
        decimal Quantity,
        decimal? Fee,
        DateTimeOffset Time,
        string TradeId,
        decimal RealizedPnl,
        string? FeeAsset);

    private static IReadOnlyList<IncomeRow> ParseIncome(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var rows = new List<IncomeRow>();
        foreach (var row in json.EnumerateArray())
        {
            var symbol = row.TryGetProperty("symbol", out var symbolEl) ? symbolEl.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(symbol))
            {
                continue;
            }

            var created = DateTimeOffset.UtcNow;
            if (row.TryGetProperty("time", out var timeEl) && timeEl.TryGetInt64(out var ms))
            {
                created = DateTimeOffset.FromUnixTimeMilliseconds(ms);
            }

            var tranId = 0L;
            if (row.TryGetProperty("tranId", out var tranEl))
            {
                if (tranEl.ValueKind == JsonValueKind.Number)
                {
                    tranEl.TryGetInt64(out tranId);
                }
                else
                {
                    long.TryParse(tranEl.GetString(), out tranId);
                }
            }

            var tradeId = row.TryGetProperty("tradeId", out var tradeEl) ? tradeEl.ToString() : "";
            rows.Add(new IncomeRow(symbol.ToUpperInvariant(), ParseDecimal(row, "income"), created, tranId, tradeId));
        }

        return rows;
    }

    private static IEnumerable<UserTradeFill> ParseUserTrades(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var row in json.EnumerateArray())
        {
            var orderId = row.TryGetProperty("orderId", out var orderEl) ? orderEl.ToString() : "";
            var tradeId = row.TryGetProperty("id", out var idEl) ? idEl.ToString() : orderId;
            var created = DateTimeOffset.UtcNow;
            if (row.TryGetProperty("time", out var timeEl) && timeEl.TryGetInt64(out var ms))
            {
                created = DateTimeOffset.FromUnixTimeMilliseconds(ms);
            }

            var feeAsset = row.TryGetProperty("commissionAsset", out var assetEl) ? assetEl.GetString() : null;
            decimal? fee = null;
            if (row.TryGetProperty("commission", out var commissionEl)
                && commissionEl.ValueKind is JsonValueKind.Number or JsonValueKind.String)
            {
                fee = Math.Abs(ParseDecimal(row, "commission"));
            }
            yield return new UserTradeFill(
                orderId,
                OrderLedger.ParseSide(row.TryGetProperty("side", out var sideEl) ? sideEl.GetString() : null),
                ParseDecimal(row, "price"),
                ParseDecimal(row, "qty"),
                fee,
                created,
                tradeId,
                ParseDecimal(row, "realizedPnl"),
                string.IsNullOrWhiteSpace(feeAsset) ? null : feeAsset);
        }
    }

    private static IReadOnlyList<LiveOpenOrder> ParseAlgoOrders(JsonElement json)
    {
        json = AsOrderArray(json);
        if (json.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<LiveOpenOrder>();
        foreach (var row in json.EnumerateArray())
        {
            var symbol = row.TryGetProperty("symbol", out var symbolEl) ? symbolEl.GetString() ?? "" : "";
            var side = row.TryGetProperty("side", out var sideEl) ? sideEl.GetString() ?? "" : "";
            var type = row.TryGetProperty("orderType", out var typeEl)
                ? typeEl.GetString() ?? ""
                : row.TryGetProperty("type", out var fallbackType)
                    ? fallbackType.GetString() ?? ""
                    : "";
            var status = row.TryGetProperty("algoStatus", out var statusEl) ? statusEl.GetString() ?? "WORKING" : "WORKING";
            var orderId = row.TryGetProperty("algoId", out var idEl) ? idEl.ToString() : null;
            var clientId = row.TryGetProperty("clientAlgoId", out var cidEl) ? cidEl.GetString() : null;
            var created = DateTimeOffset.UtcNow;
            if (row.TryGetProperty("createTime", out var timeEl) && timeEl.TryGetInt64(out var ms))
            {
                created = DateTimeOffset.FromUnixTimeMilliseconds(ms);
            }

            var trigger = ParseDecimal(row, "triggerPrice");
            list.Add(new LiveOpenOrder(
                symbol,
                string.Equals(side, "SELL", StringComparison.OrdinalIgnoreCase) ? "Sell" : "Buy",
                string.IsNullOrWhiteSpace(type) ? "STOP_MARKET" : type,
                status,
                ParseDecimal(row, "quantity"),
                0m,
                trigger,
                orderId,
                clientId,
                created,
                "Futures"));
        }

        return list;
    }

    private static IReadOnlyList<LiveOpenOrder> ParseOrders(JsonElement json, string venue)
    {
        json = AsOrderArray(json);
        if (json.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<LiveOpenOrder>();
        foreach (var row in json.EnumerateArray())
        {
            var symbol = row.TryGetProperty("symbol", out var symbolEl) ? symbolEl.GetString() ?? "" : "";
            var side = row.TryGetProperty("side", out var sideEl) ? sideEl.GetString() ?? "" : "";
            var type = row.TryGetProperty("type", out var typeEl) ? typeEl.GetString() ?? "" : "";
            var status = row.TryGetProperty("status", out var statusEl) ? statusEl.GetString() ?? "" : "";
            var orderId = row.TryGetProperty("orderId", out var idEl) ? idEl.ToString() : null;
            var clientId = row.TryGetProperty("clientOrderId", out var cidEl) ? cidEl.GetString() : null;
            var created = DateTimeOffset.UtcNow;
            if (row.TryGetProperty("time", out var timeEl) && timeEl.TryGetInt64(out var ms))
            {
                created = DateTimeOffset.FromUnixTimeMilliseconds(ms);
            }

            list.Add(new LiveOpenOrder(
                symbol,
                string.Equals(side, "SELL", StringComparison.OrdinalIgnoreCase) ? "Sell" : "Buy",
                type,
                status,
                ParseDecimal(row, "origQty"),
                ParseDecimal(row, "executedQty"),
                OrderDisplayPrice(row),
                orderId,
                clientId,
                created,
                venue));
        }

        return list;
    }

    private static string BuildMessage(bool canTrade, decimal spotUsdt, decimal fundingUsdt, decimal futuresWallet, decimal futuresAvailable)
    {
        if (!canTrade)
        {
            return "Key works but Binance canTrade is false.";
        }

        if (futuresWallet > 0m || futuresAvailable > 0m)
        {
            return $"USD-M Futures wallet {futuresWallet:0.##} · free {futuresAvailable:0.##} USDT. Bots trade perpetual USDT contracts.";
        }

        if (spotUsdt <= 0m && fundingUsdt > 0m)
        {
            return $"Spot USDT is 0. Funding {fundingUsdt:0.##}. Transfer to USD-M Futures in Binance to trade.";
        }

        if (spotUsdt <= 0m && fundingUsdt <= 0m)
        {
            return "Binance returned 0 USDT in USD-M Futures. Move funds into the Futures wallet to trade.";
        }

        return "Live Binance wallets loaded. Start one USD-M coin from Bots — nothing starts by itself.";
    }

    private static IReadOnlyList<LiveHolding> HoldingsFromAccount(JsonElement account)
    {
        if (account.ValueKind != JsonValueKind.Object || !account.TryGetProperty("balances", out var rows))
        {
            return [];
        }

        return HoldingsFromArray(rows, "free", "locked");
    }

    private static IReadOnlyList<LiveHolding> HoldingsFromArray(JsonElement rows, string freeName, string lockedName)
    {
        if (rows.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<LiveHolding>();
        foreach (var row in rows.EnumerateArray())
        {
            var asset = row.TryGetProperty("asset", out var assetEl) ? assetEl.GetString() ?? string.Empty : string.Empty;
            if (asset.Length == 0)
            {
                continue;
            }

            var qty = ParseDecimal(row, freeName) + ParseDecimal(row, lockedName);
            if (qty > 0m)
            {
                list.Add(new LiveHolding(asset, qty));
            }
        }

        return list;
    }

    private static IReadOnlyList<LiveHolding> Merge(params IReadOnlyList<LiveHolding>[] groups)
    {
        var map = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            foreach (var holding in group)
            {
                map[holding.Asset] = map.GetValueOrDefault(holding.Asset) + holding.Quantity;
            }
        }

        return map.Select(kv => new LiveHolding(kv.Key, kv.Value)).ToList();
    }

    private static decimal StableFree(IReadOnlyList<LiveHolding> holdings) => UsdtQty(holdings);

    private static decimal UsdtQty(IReadOnlyList<LiveHolding> holdings) =>
        holdings.Where(h => IsUsdt(h.Asset)).Sum(h => h.Quantity);

    private static bool IsUsdt(string? asset) =>
        string.Equals(asset, "USDT", StringComparison.OrdinalIgnoreCase);

    private static JsonElement AsOrderArray(JsonElement json)
    {
        if (json.ValueKind == JsonValueKind.Array)
        {
            return json;
        }

        if (json.ValueKind == JsonValueKind.Object
            && json.TryGetProperty("orders", out var orders)
            && orders.ValueKind == JsonValueKind.Array)
        {
            return orders;
        }

        return default;
    }

    private static decimal OrderDisplayPrice(JsonElement row)
    {
        var avg = ParseDecimal(row, "avgPrice");
        if (avg > 0m)
        {
            return avg;
        }

        var price = ParseDecimal(row, "price");
        if (price > 0m)
        {
            return price;
        }

        var stop = ParseDecimal(row, "stopPrice");
        return stop > 0m ? stop : ParseDecimal(row, "triggerPrice");
    }

    private static decimal ParseDecimal(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) ? ParseDecimal(value) : 0m;

    private static decimal ParseDecimal(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
        {
            return number;
        }

        return decimal.TryParse(value.GetString(), CultureInfo.InvariantCulture, out var parsed) ? parsed : 0m;
    }

    private static string Hint(string apiKey)
    {
        var trimmed = apiKey.Trim();
        if (trimmed.Length <= 8)
        {
            return "••••";
        }

        return $"{trimmed[..4]}…{trimmed[^4..]}";
    }
}
