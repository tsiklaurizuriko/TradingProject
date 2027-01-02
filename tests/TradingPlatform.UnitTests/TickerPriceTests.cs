using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using TradingPlatform.Application.Abstractions.MarketData;
using TradingPlatform.Binance;
using Xunit;

namespace TradingPlatform.UnitTests;

[Collection(BinanceWeightGateCollection.Name)]
public sealed class TickerPriceTests
{
    [Fact]
    public void Empty_ticker_is_unpriced_and_a_normal_ticker_keeps_its_price()
    {
        using var empty = JsonDocument.Parse("{}");
        BinancePublicMarketDataClient.ReadTickerPrice(empty.RootElement, out _).Should().Be(TickerPriceRead.Unpriced);

        using var priced = JsonDocument.Parse("""{"symbol":"BTCUSDT","price":"76035.50","time":1}""");
        BinancePublicMarketDataClient.ReadTickerPrice(priced.RootElement, out var price).Should().Be(TickerPriceRead.Priced);
        price.Should().Be(76035.50m);

        using var rejected = JsonDocument.Parse("""{"code":-1001,"msg":"Internal error"}""");
        BinancePublicMarketDataClient.ReadTickerPrice(rejected.RootElement, out _).Should().Be(TickerPriceRead.Unavailable);
    }

    [Fact]
    public async Task Empty_ticker_does_not_throw_a_missing_key_and_is_not_requested_again()
    {
        BinancePublicWeightGate.Reset();
        FuturesPriceBook.Clear();
        BinancePublicMarketDataClient.ClearUnpriced();
        var handler = new EmptyTicker();
        var client = new BinancePublicMarketDataClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://fapi.example/") },
            NullLogger<BinancePublicMarketDataClient>.Instance,
            new FuturesKlineStore());
        try
        {
            var act = () => client.GetLastPriceAsync("MITOUSDT");
            var missed = await act.Should().ThrowAsync<SymbolPriceUnavailableException>();
            missed.Which.Symbol.Should().Be("MITOUSDT");
            await act.Should().ThrowAsync<SymbolPriceUnavailableException>();
            handler.Calls.Should().Be(1);
        }
        finally
        {
            BinancePublicWeightGate.Reset();
            FuturesPriceBook.Clear();
            BinancePublicMarketDataClient.ClearUnpriced();
        }
    }

    [Fact]
    public async Task A_scan_reads_the_ticker_again_and_reuses_the_contracts_and_a_failed_read_keeps_the_last_one()
    {
        BinancePublicWeightGate.Reset();
        BinancePublicMarketDataClient.ClearUniverse();
        var handler = new Universe();
        var client = new BinancePublicMarketDataClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://fapi.example/") },
            NullLogger<BinancePublicMarketDataClient>.Instance,
            new FuturesKlineStore());
        try
        {
            (await client.GetUsdtUniverseAsync()).Single().LastPrice.Should().Be(1m);
            (await client.GetUsdtUniverseAsync()).Single().LastPrice.Should().Be(1m, "rounding rules may be five minutes old");
            (await client.GetUsdtUniverseAsync(TimeSpan.Zero)).Single().LastPrice.Should().Be(2m);
            (handler.Tickers, handler.Contracts).Should().Be((2, 1));

            handler.Down = true;
            (await client.GetUsdtUniverseAsync(TimeSpan.Zero)).Single().LastPrice.Should().Be(2m);
        }
        finally
        {
            BinancePublicWeightGate.Reset();
            BinancePublicMarketDataClient.ClearUniverse();
        }
    }

    /// <summary>Each ticker read is one USDT higher than the last.</summary>
    private sealed class Universe : HttpMessageHandler
    {
        public int Tickers { get; private set; }
        public int Contracts { get; private set; }
        public bool Down { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Down)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}") });
            }

            string body;
            if (request.RequestUri!.AbsolutePath.EndsWith("exchangeInfo", StringComparison.Ordinal))
            {
                Contracts++;
                body = """
                    {"symbols":[{"symbol":"ABCUSDT","pair":"ABCUSDT","contractType":"PERPETUAL","status":"TRADING","baseAsset":"ABC","quoteAsset":"USDT","marginAsset":"USDT","pricePrecision":2,"quantityPrecision":0,"onboardDate":1600000000000,"deliveryDate":4133404800000,"underlyingType":"COIN","filters":[{"filterType":"PRICE_FILTER","tickSize":"0.01"},{"filterType":"LOT_SIZE","stepSize":"1","minQty":"1"},{"filterType":"MARKET_LOT_SIZE","stepSize":"1","minQty":"1"},{"filterType":"MIN_NOTIONAL","notional":"5"}]}]}
                    """;
            }
            else
            {
                Tickers++;
                body = "[{\"symbol\":\"ABCUSDT\",\"lastPrice\":\"" + Tickers + "\",\"priceChangePercent\":\"1\",\"quoteVolume\":\"1\",\"highPrice\":\"9\",\"lowPrice\":\"1\",\"count\":1}]";
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class EmptyTicker : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            });
        }
    }
}
