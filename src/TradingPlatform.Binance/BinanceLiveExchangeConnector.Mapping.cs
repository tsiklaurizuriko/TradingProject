using System.Globalization;
using System.Text.Json;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Abstractions.MarketData;
using TradingPlatform.Domain.Errors;
using TradingPlatform.Domain.Orders;
using TradingPlatform.Domain.Risk;
using TradingPlatform.Domain.Trading;

namespace TradingPlatform.Binance;

public sealed partial class BinanceLiveExchangeConnector
{
    private async Task<(string ApiKey, string ApiSecret)> RequireKeys(CancellationToken cancellationToken)
    {
        var keys = await _credentials.GetAsync(_accountId, cancellationToken);
        if (keys is null)
        {
            throw new DomainException(ErrorCodes.LiveTradingDisabled, "Save a Binance API key before starting a live bot.");
        }

        return keys.Value;
    }

    private static IReadOnlyList<ExchangeBalance> ReadFuturesBalances(JsonElement account)
    {
        if (account.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            var list = new List<ExchangeBalance>();
            foreach (var row in assets.EnumerateArray())
            {
                var asset = row.TryGetProperty("asset", out var assetEl) ? assetEl.GetString() ?? "" : "";
                var free = row.TryGetProperty("availableBalance", out var avail) ? Dec(avail) : 0m;
                var wallet = row.TryGetProperty("walletBalance", out var walletEl) ? Dec(walletEl) : free;
                var locked = Math.Max(0m, wallet - free);
                if (free == 0m && locked == 0m)
                {
                    continue;
                }

                list.Add(new ExchangeBalance(asset, free, locked));
            }

            if (list.Count > 0)
            {
                return list;
            }
        }

        var available = account.TryGetProperty("availableBalance", out var availEl) ? Dec(availEl) : 0m;
        return available > 0m ? [new ExchangeBalance("USDT", available, 0m)] : [];
    }

    private static IReadOnlyList<ExchangeBalance> ReadBalances(JsonElement account)
    {
        if (!account.TryGetProperty("balances", out var rows))
        {
            return [];
        }

        var list = new List<ExchangeBalance>();
        foreach (var row in rows.EnumerateArray())
        {
            var asset = row.GetProperty("asset").GetString() ?? "";
            var free = Dec(row.GetProperty("free"));
            var locked = Dec(row.GetProperty("locked"));
            if (free == 0m && locked == 0m)
            {
                continue;
            }

            list.Add(new ExchangeBalance(asset, free, locked));
        }

        return list;
    }

    private static ExchangeOrder MapOrder(JsonElement payload, PlaceOrderRequest request)
    {
        var statusText = payload.TryGetProperty("status", out var statusEl) ? statusEl.GetString() : "NEW";
        var status = statusText switch
        {
            "FILLED" => OrderStatus.Filled,
            "PARTIALLY_FILLED" => OrderStatus.PartiallyFilled,
            "CANCELED" or "CANCELLED" => OrderStatus.Cancelled,
            "REJECTED" => OrderStatus.Rejected,
            "EXPIRED" => OrderStatus.Expired,
            _ => OrderStatus.Submitted
        };
        var executed = payload.TryGetProperty("executedQty", out var qtyEl) ? Dec(qtyEl) : request.Quantity;
        var quantity = payload.TryGetProperty("origQty", out var origEl) ? Dec(origEl) : request.Quantity;
        if (quantity <= 0m)
        {
            quantity = executed > 0m ? executed : request.Quantity;
        }

        var avg = ReadFillPrice(payload, executed) ?? (request.Price is > 0m ? request.Price : null);
        long? transact = payload.TryGetProperty("transactTime", out var timeEl) ? timeEl.GetInt64() : null;
        var commission = CommissionReader.FromOrderPayload(payload);
        return new ExchangeOrder(
            payload.TryGetProperty("clientOrderId", out var cid) ? cid.GetString() ?? request.ClientOrderId : request.ClientOrderId,
            payload.TryGetProperty("orderId", out var oid) ? oid.ToString() : null,
            request.Symbol.ToUpperInvariant(),
            request.Side,
            request.Type,
            status,
            quantity,
            executed,
            avg,
            avg,
            transact is null ? null : DateTimeOffset.FromUnixTimeMilliseconds(transact.Value),
            commission.Known ? commission.Amount : 0m,
            commission.Known,
            payload.TryGetProperty("cumQuote", out var quoteEl) ? Dec(quoteEl) : null,
            commission.Known ? commission.Asset : null);
    }

    private static ExchangeOrder MapAlgoOrder(JsonElement payload)
    {
        var statusText = payload.TryGetProperty("algoStatus", out var statusEl) ? statusEl.GetString() : "WORKING";
        var executed = payload.TryGetProperty("executedQty", out var qtyEl) ? Dec(qtyEl) : 0m;
        var quantity = payload.TryGetProperty("quantity", out var requestedEl) ? Dec(requestedEl) : executed;
        var avg = ReadFillPrice(payload, executed);
        return new ExchangeOrder(
            payload.TryGetProperty("clientAlgoId", out var cid) ? cid.GetString() ?? "" : "",
            payload.TryGetProperty("algoId", out var oid) ? oid.ToString() : null,
            payload.TryGetProperty("symbol", out var symbolEl) ? symbolEl.GetString() ?? "" : "",
            string.Equals(payload.TryGetProperty("side", out var sideEl) ? sideEl.GetString() : "", "SELL", StringComparison.OrdinalIgnoreCase)
                ? OrderSide.Sell
                : OrderSide.Buy,
            OrderType.StopMarket,
            OrderLedger.ParseStatus(statusText),
            quantity > 0m ? quantity : executed,
            executed,
            avg,
            avg,
            null,
            0m,
            false,
            null,
            null);
    }

    private static decimal? ReadFillPrice(JsonElement payload, decimal executed)
    {
        if (payload.TryGetProperty("avgPrice", out var avgEl))
        {
            var avgPrice = Dec(avgEl);
            if (avgPrice > 0m)
            {
                return avgPrice;
            }
        }

        var quote = payload.TryGetProperty("cumQuote", out var quoteEl)
            ? Dec(quoteEl)
            : payload.TryGetProperty("cummulativeQuoteQty", out var spotQuote)
                ? Dec(spotQuote)
                : 0m;
        if (executed > 0m && quote > 0m)
        {
            return quote / executed;
        }

        if (payload.TryGetProperty("price", out var priceEl))
        {
            var price = Dec(priceEl);
            if (price > 0m)
            {
                return price;
            }
        }

        return null;
    }

    private static decimal Dec(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetDecimal(out var number))
        {
            return number;
        }

        return decimal.Parse(element.GetString() ?? "0", CultureInfo.InvariantCulture);
    }

    private static IEnumerable<int> ReadBrackets(JsonElement payload, string symbol)
    {
        if (payload.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in payload.EnumerateArray())
            {
                if (row.TryGetProperty("symbol", out var name)
                    && !string.Equals(name.GetString(), symbol, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (var value in ReadBracketList(row))
                {
                    yield return value;
                }
            }

            yield break;
        }

        foreach (var value in ReadBracketList(payload))
        {
            yield return value;
        }
    }

    public async Task<IReadOnlyList<ExchangeFillPnl>?> RecentFillPnlAsync(string symbol, CancellationToken cancellationToken = default)
    {
        try
        {
            var (key, secret) = await RequireKeys(cancellationToken);
            var json = await _signed.GetFuturesUserTradesAsync(key, secret, symbol, null, cancellationToken);
            if (json.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var rows = new List<ExchangeFillPnl>();
            foreach (var row in json.EnumerateArray())
            {
                var time = DateTimeOffset.UtcNow;
                if (row.TryGetProperty("time", out var timeEl) && timeEl.TryGetInt64(out var ms))
                {
                    time = DateTimeOffset.FromUnixTimeMilliseconds(ms);
                }

                var side = row.TryGetProperty("side", out var sideEl) ? sideEl.GetString() ?? "" : "";
                rows.Add(new ExchangeFillPnl(time, side, ReadDecimal(row, "price"), ReadDecimal(row, "qty"), ReadDecimal(row, "realizedPnl")));
            }

            return rows;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static decimal ReadDecimal(JsonElement row, string name)
    {
        if (!row.TryGetProperty(name, out var value))
        {
            return 0m;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDecimal(),
            JsonValueKind.String => decimal.TryParse(value.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0m,
            _ => 0m
        };
    }

    private static IEnumerable<int> ReadBracketList(JsonElement row)
    {
        if (!row.TryGetProperty("brackets", out var brackets) || brackets.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var bracket in brackets.EnumerateArray())
        {
            if (bracket.TryGetProperty("initialLeverage", out var lev) && lev.TryGetInt32(out var value))
            {
                yield return value;
            }
        }
    }
}
