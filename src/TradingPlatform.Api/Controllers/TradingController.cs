using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using TradingPlatform.Application.Abstractions.MarketData;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Trading;
using TradingPlatform.Bots;
using TradingPlatform.Infrastructure.Persistence;
using TradingPlatform.News;

namespace TradingPlatform.Api.Controllers;

[ApiController]
[Route("api/trading")]
[Authorize]
public sealed class TradingController : ControllerBase
{
    private readonly ITradingQueryService _query;
    private readonly IPublicMarketDataClient _market;
    private readonly IMarketScanner _scanner;
    private readonly ITradeEligibility _eligibility;
    private readonly IHostEnvironment _environment;
    private readonly NewsDatabase _news;

    public TradingController(
        ITradingQueryService query,
        IPublicMarketDataClient market,
        IMarketScanner scanner,
        ITradeEligibility eligibility,
        IHostEnvironment environment,
        NewsDatabase news)
    {
        _query = query;
        _market = market;
        _scanner = scanner;
        _eligibility = eligibility;
        _environment = environment;
        _news = news;
    }

    [HttpGet("overview")]
    public async Task<PortfolioDto> Overview(CancellationToken cancellationToken)
    {
        var overview = await _query.GetOverviewAsync(cancellationToken);
        return ExternalBookCash.Apply(overview, await ExternalCashAsync(cancellationToken), DateTimeOffset.UtcNow);
    }

    [HttpGet("markets")]
    public async Task<ActionResult<IReadOnlyList<MarketQuoteDto>>> Markets(CancellationToken cancellationToken)
    {
        IReadOnlyList<MarketScanRow> scan;
        try
        {
            scan = await _scanner.ScanAsync(cancellationToken);
        }
        catch
        {
            scan = [];
        }

        if (scan.Count == 0)
        {
            var universe = await _market.GetUsdtUniverseAsync(cancellationToken);
            var quotes = universe
                .Select((s, index) =>
                {
                    var decision = _eligibility.Evaluate(s);
                    return new MarketQuoteDto(
                        s.Symbol,
                        UsdtSpotUniverse.DisplayNameOf(s.Symbol),
                        index + 1,
                        s.LastPrice,
                        s.PriceChangePercent,
                        s.QuoteVolume,
                        DateTimeOffset.UtcNow,
                        s.HighPrice,
                        s.LowPrice,
                        s.Trades24h,
                        0,
                        0,
                        0,
                        0,
                        0,
                        decision.Eligible,
                        decision.Reason,
                        decision.Watchable);
                })
                .ToList();
            return Ok(quotes);
        }

        return Ok(scan.Select(row =>
        {
            var decision = _eligibility.Evaluate(row);
            return new MarketQuoteDto(
                row.Contract.Symbol,
                UsdtSpotUniverse.DisplayNameOf(row.Contract.Symbol),
                row.ScanRank,
                row.LastPrice,
                row.PriceChangePercent,
                row.QuoteVolume24h,
                DateTimeOffset.UtcNow,
                row.High24h,
                row.Low24h,
                row.Trades24h,
                row.ScanScore,
                row.SpreadBps,
                row.FundingRate,
                row.VolatilityPercent,
                row.OpenInterest,
                decision.Eligible,
                decision.Reason,
                decision.Watchable,
                row.Contract.ContractType);
        }).ToList());
    }

    [HttpGet("klines")]
    public async Task<ActionResult<IReadOnlyList<KlineBarDto>>> Klines(
        [FromQuery] string symbol = "BTCUSDT",
        [FromQuery] string interval = "15m",
        [FromQuery] int limit = 200,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(symbol) || !TimeframeExtensions.TryParseInterval(interval, out var timeframe))
        {
            return BadRequest(new { message = "Use a supported symbol and interval such as 1m, 5m, 15m, 1h, 4h, or 1d." });
        }

        var candles = await _market.GetClosedKlinesAsync(
            symbol.Trim().ToUpperInvariant(),
            timeframe,
            Math.Clamp(limit, 20, 500),
            cancellationToken);

        return Ok(candles
            .Select(c => new KlineBarDto(
                c.OpenTime.ToUnixTimeSeconds(),
                c.Open,
                c.High,
                c.Low,
                c.Close,
                c.Volume))
            .ToList());
    }

    private async Task<IReadOnlyList<ExternalBookCash.DatedCash>> ExternalCashAsync(CancellationToken cancellationToken) =>
        ExternalBookCash.Load(
            RepoRoot.Find(_environment.ContentRootPath),
            await _news.ListFilledExecutionsAsync(cancellationToken));
}
