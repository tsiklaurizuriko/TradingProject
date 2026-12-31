using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TradingPlatform.Domain.Errors;
using TradingPlatform.Domain.Trading;

namespace TradingPlatform.Binance;

public sealed class BinanceSignedRestClient
{
    /// <summary>Signed USD-M calls. Its base URL is Binance:FuturesSignedRestBaseUrl, so Testnet orders never share the mainnet market-data client.</summary>
    public const string SignedFuturesClientName = "binance-futures-signed";

    private readonly BinanceHttpTransport _transport;

    public BinanceSignedRestClient(HttpClient http, IHttpClientFactory httpFactory, ILogger<BinanceSignedRestClient> logger, IConfiguration configuration)
        : this(new BinanceHttpTransport(http, httpFactory, logger, configuration))
    {
    }

    internal BinanceSignedRestClient(BinanceHttpTransport transport)
    {
        _transport = transport;
    }

    public Task<JsonElement> GetAccountAsync(string apiKey, string apiSecret, CancellationToken cancellationToken) =>
        _transport.SignedSpotAsync(HttpMethod.Get, "api/v3/account", new Dictionary<string, string>(), apiKey, apiSecret, cancellationToken);

    public Task<JsonElement> GetFundingAssetsAsync(string apiKey, string apiSecret, CancellationToken cancellationToken) =>
        _transport.SignedSpotAsync(HttpMethod.Post, "sapi/v1/asset/get-funding-asset", new Dictionary<string, string>(), apiKey, apiSecret, cancellationToken);

    public Task<JsonElement> GetFuturesAccountAsync(string apiKey, string apiSecret, CancellationToken cancellationToken) =>
        _transport.SignedFuturesAsync(HttpMethod.Get, "fapi/v3/account", new Dictionary<string, string>(), apiKey, apiSecret, cancellationToken);

    public Task<JsonElement> GetSpotOpenOrdersAsync(string apiKey, string apiSecret, CancellationToken cancellationToken) =>
        _transport.SignedSpotAsync(HttpMethod.Get, "api/v3/openOrders", new Dictionary<string, string>(), apiKey, apiSecret, cancellationToken);

    public Task<JsonElement> GetFuturesOpenOrdersAsync(string apiKey, string apiSecret, CancellationToken cancellationToken, string? symbol = null) =>
        _transport.SignedFuturesAsync(
            HttpMethod.Get,
            "fapi/v1/openOrders",
            string.IsNullOrWhiteSpace(symbol)
                ? new Dictionary<string, string>()
                : new Dictionary<string, string> { ["symbol"] = symbol.ToUpperInvariant() },
            apiKey,
            apiSecret,
            cancellationToken);

    public Task<JsonElement> GetFuturesOpenAlgoOrdersAsync(string apiKey, string apiSecret, CancellationToken cancellationToken) =>
        _transport.SignedFuturesAsync(
            HttpMethod.Get,
            BinanceConditionalAlgoOrder.OpenPath,
            new Dictionary<string, string>(),
            apiKey,
            apiSecret,
            cancellationToken);

    public Task<JsonElement> GetFuturesAllAlgoOrdersAsync(
        string apiKey,
        string apiSecret,
        string symbol,
        CancellationToken cancellationToken,
        int limit = 1000)
    {
        var fields = new Dictionary<string, string>
        {
            ["algoType"] = "CONDITIONAL",
            ["symbol"] = symbol.ToUpperInvariant(),
            ["limit"] = Math.Clamp(limit, 1, 1000).ToString(CultureInfo.InvariantCulture)
        };
        return _transport.SignedFuturesAsync(HttpMethod.Get, BinanceConditionalAlgoOrder.HistoryPath, fields, apiKey, apiSecret, cancellationToken);
    }

    public Task<JsonElement> GetFuturesAllOrdersAsync(
        string apiKey,
        string apiSecret,
        string symbol,
        CancellationToken cancellationToken,
        int limit = 1000)
    {
        var fields = new Dictionary<string, string>
        {
            ["symbol"] = symbol.ToUpperInvariant(),
            ["limit"] = Math.Clamp(limit, 1, 1000).ToString(CultureInfo.InvariantCulture)
        };
        return _transport.SignedFuturesAsync(HttpMethod.Get, "fapi/v1/allOrders", fields, apiKey, apiSecret, cancellationToken);
    }

    public Task<JsonElement> GetFuturesOrderAsync(
        string apiKey,
        string apiSecret,
        string symbol,
        string? clientOrderId,
        string? exchangeOrderId,
        CancellationToken cancellationToken)
    {
        var fields = new Dictionary<string, string> { ["symbol"] = symbol.ToUpperInvariant() };
        if (!string.IsNullOrWhiteSpace(exchangeOrderId))
        {
            fields["orderId"] = exchangeOrderId;
        }
        else if (!string.IsNullOrWhiteSpace(clientOrderId))
        {
            fields["origClientOrderId"] = clientOrderId;
        }

        return _transport.SignedFuturesAsync(HttpMethod.Get, "fapi/v1/order", fields, apiKey, apiSecret, cancellationToken);
    }

    public Task<JsonElement> GetFuturesAlgoOrderAsync(
        string apiKey,
        string apiSecret,
        string symbol,
        string? clientAlgoId,
        string? algoId,
        CancellationToken cancellationToken)
    {
        var fields = new Dictionary<string, string> { ["symbol"] = symbol.ToUpperInvariant() };
        if (!string.IsNullOrWhiteSpace(algoId))
        {
            fields["algoId"] = algoId;
        }
        else if (!string.IsNullOrWhiteSpace(clientAlgoId))
        {
            fields["clientAlgoId"] = clientAlgoId;
        }

        return _transport.SignedFuturesAsync(HttpMethod.Get, "fapi/v1/algoOrder", fields, apiKey, apiSecret, cancellationToken);
    }

    public Task<JsonElement> GetFuturesPositionsAsync(
        string apiKey,
        string apiSecret,
        CancellationToken cancellationToken,
        string? symbol = null) =>
        SendPositionRiskAsync(apiKey, apiSecret, "fapi/v3/positionRisk", symbol, cancellationToken);

    public Task<JsonElement> GetFuturesPositionsV2Async(
        string apiKey,
        string apiSecret,
        CancellationToken cancellationToken,
        string? symbol = null) =>
        SendPositionRiskAsync(apiKey, apiSecret, "fapi/v2/positionRisk", symbol, cancellationToken);

    private Task<JsonElement> SendPositionRiskAsync(
        string apiKey,
        string apiSecret,
        string path,
        string? symbol,
        CancellationToken cancellationToken)
    {
        var fields = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(symbol))
        {
            fields["symbol"] = symbol.ToUpperInvariant();
        }

        return _transport.SignedFuturesAsync(HttpMethod.Get, path, fields, apiKey, apiSecret, cancellationToken);
    }

    public Task<JsonElement> PlaceMarketOrderAsync(
        string apiKey,
        string apiSecret,
        string symbol,
        OrderSide side,
        decimal quantity,
        string clientOrderId,
        CancellationToken cancellationToken) =>
        PlaceFuturesMarketOrderAsync(apiKey, apiSecret, symbol, side, quantity, clientOrderId, false, cancellationToken);

    public async Task<JsonElement> PlaceFuturesMarketOrderAsync(
        string apiKey,
        string apiSecret,
        string symbol,
        OrderSide side,
        decimal quantity,
        string clientOrderId,
        bool reduceOnly,
        CancellationToken cancellationToken)
    {
        var fields = new Dictionary<string, string>
        {
            ["symbol"] = symbol.ToUpperInvariant(),
            ["side"] = side == OrderSide.Buy ? "BUY" : "SELL",
            ["type"] = "MARKET",
            ["quantity"] = BinanceHmac.FormatDecimal(quantity),
            ["newClientOrderId"] = clientOrderId,
            ["newOrderRespType"] = "RESULT"
        };
        if (reduceOnly)
        {
            fields["reduceOnly"] = "true";
        }

        return await _transport.SignedFuturesAsync(HttpMethod.Post, "fapi/v1/order", fields, apiKey, apiSecret, cancellationToken);
    }

    /// <summary>GET fapi/v1/positionSide/dual. <c>dualSidePosition=true</c> means hedge mode.</summary>
    public Task<JsonElement> GetFuturesPositionModeAsync(string apiKey, string apiSecret, CancellationToken cancellationToken) =>
        _transport.SignedFuturesAsync(HttpMethod.Get, "fapi/v1/positionSide/dual", new Dictionary<string, string>(), apiKey, apiSecret, cancellationToken);

    /// <summary>DELETE fapi/v1/allOpenOrders. Cancels regular open orders only; algo orders are cancelled separately.</summary>
    public Task<JsonElement> CancelAllFuturesOpenOrdersAsync(string apiKey, string apiSecret, string symbol, CancellationToken cancellationToken) =>
        _transport.SignedFuturesAsync(
            HttpMethod.Delete,
            "fapi/v1/allOpenOrders",
            new Dictionary<string, string> { ["symbol"] = symbol.ToUpperInvariant() },
            apiKey,
            apiSecret,
            cancellationToken);

    public Task<JsonElement> GetFuturesLeverageBracketsAsync(
        string apiKey,
        string apiSecret,
        string symbol,
        CancellationToken cancellationToken)
    {
        var fields = new Dictionary<string, string>
        {
            ["symbol"] = symbol.ToUpperInvariant()
        };
        return _transport.SignedFuturesAsync(HttpMethod.Get, "fapi/v1/leverageBracket", fields, apiKey, apiSecret, cancellationToken);
    }

    public Task<JsonElement> GetFuturesCommissionRateAsync(string apiKey, string apiSecret, string symbol, CancellationToken cancellationToken) =>
        _transport.SignedFuturesAsync(
            HttpMethod.Get,
            "fapi/v1/commissionRate",
            new Dictionary<string, string> { ["symbol"] = symbol.ToUpperInvariant() },
            apiKey,
            apiSecret,
            cancellationToken);

    public async Task SetFuturesMarginTypeAsync(
        string apiKey,
        string apiSecret,
        string symbol,
        string marginType,
        CancellationToken cancellationToken)
    {
        var fields = new Dictionary<string, string>
        {
            ["symbol"] = symbol.ToUpperInvariant(),
            ["marginType"] = marginType
        };
        try
        {
            await _transport.SignedFuturesAsync(HttpMethod.Post, "fapi/v1/marginType", fields, apiKey, apiSecret, cancellationToken);
        }
        catch (DomainException ex) when (
            ex.Message.Contains("No need to change", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("-4046", StringComparison.Ordinal))
        {
        }
    }

    public Task<JsonElement> SetFuturesLeverageAsync(
        string apiKey,
        string apiSecret,
        string symbol,
        int leverage,
        CancellationToken cancellationToken)
    {
        var fields = new Dictionary<string, string>
        {
            ["symbol"] = symbol.ToUpperInvariant(),
            ["leverage"] = Math.Max(1, leverage).ToString(CultureInfo.InvariantCulture)
        };
        return _transport.SignedFuturesAsync(HttpMethod.Post, "fapi/v1/leverage", fields, apiKey, apiSecret, cancellationToken);
    }

    /// <summary>type 1 adds USDT to the Isolated position. One-way mode, so positionSide is BOTH.</summary>
    public Task<JsonElement> AddFuturesIsolatedMarginAsync(
        string apiKey,
        string apiSecret,
        string symbol,
        decimal amount,
        CancellationToken cancellationToken)
    {
        var fields = new Dictionary<string, string>
        {
            ["symbol"] = symbol.ToUpperInvariant(),
            ["amount"] = decimal.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture),
            ["type"] = "1"
        };
        return _transport.SignedFuturesAsync(HttpMethod.Post, "fapi/v1/positionMargin", fields, apiKey, apiSecret, cancellationToken);
    }

    public Task<JsonElement> PlaceFuturesConditionalCloseAlgoAsync(
        string apiKey,
        string apiSecret,
        string symbol,
        OrderSide closeSide,
        string type,
        decimal triggerPrice,
        string clientAlgoId,
        CancellationToken cancellationToken,
        bool priceProtect = true,
        bool lastPriceTrigger = false)
    {
        var fields = BinanceConditionalAlgoOrder.PlaceFields(
            symbol,
            closeSide,
            type,
            triggerPrice,
            clientAlgoId,
            priceProtect,
            lastPriceTrigger);
        return _transport.SignedFuturesAsync(
            HttpMethod.Post,
            BinanceConditionalAlgoOrder.PlacePath,
            fields,
            apiKey,
            apiSecret,
            cancellationToken);
    }

    public Task<JsonElement> CancelFuturesAlgoOrderAsync(
        string apiKey,
        string apiSecret,
        string symbol,
        string clientAlgoId,
        CancellationToken cancellationToken)
    {
        var fields = BinanceConditionalAlgoOrder.CancelFields(symbol, clientAlgoId);
        return _transport.SignedFuturesAsync(
            HttpMethod.Delete,
            BinanceConditionalAlgoOrder.CancelPath,
            fields,
            apiKey,
            apiSecret,
            cancellationToken);
    }

    public Task<JsonElement> GetFuturesUserTradesAsync(
        string apiKey,
        string apiSecret,
        string symbol,
        string? orderId,
        CancellationToken cancellationToken,
        int limit = 1000)
    {
        var fields = new Dictionary<string, string>
        {
            ["symbol"] = symbol.ToUpperInvariant(),
            ["limit"] = Math.Clamp(limit, 1, 1000).ToString(CultureInfo.InvariantCulture)
        };
        if (!string.IsNullOrWhiteSpace(orderId))
        {
            fields["orderId"] = orderId;
        }

        return _transport.SignedFuturesAsync(HttpMethod.Get, "fapi/v1/userTrades", fields, apiKey, apiSecret, cancellationToken);
    }

    public Task<JsonElement> GetFuturesIncomeAsync(
        string apiKey,
        string apiSecret,
        string incomeType,
        CancellationToken cancellationToken,
        int limit = 1000)
    {
        var fields = new Dictionary<string, string>
        {
            ["incomeType"] = incomeType,
            ["limit"] = Math.Clamp(limit, 1, 1000).ToString(CultureInfo.InvariantCulture)
        };
        return _transport.SignedFuturesAsync(HttpMethod.Get, "fapi/v1/income", fields, apiKey, apiSecret, cancellationToken);
    }

    public Task<JsonElement> CancelFuturesOrderAsync(
        string apiKey,
        string apiSecret,
        string symbol,
        string? clientOrderId,
        string? exchangeOrderId,
        CancellationToken cancellationToken)
    {
        var fields = new Dictionary<string, string>
        {
            ["symbol"] = symbol.ToUpperInvariant()
        };
        if (!string.IsNullOrWhiteSpace(exchangeOrderId))
        {
            fields["orderId"] = exchangeOrderId;
        }
        else if (!string.IsNullOrWhiteSpace(clientOrderId))
        {
            fields["origClientOrderId"] = clientOrderId;
        }

        return _transport.SignedFuturesAsync(HttpMethod.Delete, "fapi/v1/order", fields, apiKey, apiSecret, cancellationToken);
    }

    public const string ListenKeyPath = BinanceHttpTransport.ListenKeyPath;

    public async Task<string> CreateFuturesListenKeyAsync(string apiKey, CancellationToken cancellationToken)
    {
        var json = await _transport.KeyOnlyFuturesAsync(HttpMethod.Post, apiKey, cancellationToken);
        return json.ValueKind == JsonValueKind.Object
            && json.TryGetProperty("listenKey", out var key)
            && key.GetString() is { Length: > 0 } value
            ? value
            : throw new DomainException(ErrorCodes.ExchangeUnavailable, "Binance did not return a user-data listen key.");
    }

    public Task KeepAliveFuturesListenKeyAsync(string apiKey, CancellationToken cancellationToken) =>
        _transport.KeyOnlyFuturesAsync(HttpMethod.Put, apiKey, cancellationToken);

    public Task CloseFuturesListenKeyAsync(string apiKey, CancellationToken cancellationToken) =>
        _transport.KeyOnlyFuturesAsync(HttpMethod.Delete, apiKey, cancellationToken);

    internal static string ClassifyFailure(int status, string body) =>
        BinanceHttpTransport.ClassifyFailure(status, body);

    internal static TimeSpan WeightWait(HttpMethod method, string path) =>
        BinanceHttpTransport.WeightWait(method, path);

    internal static string TrimBinanceError(string body) =>
        BinanceHttpTransport.TrimBinanceError(body);
}
