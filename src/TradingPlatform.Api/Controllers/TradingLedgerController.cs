using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using TradingPlatform.Application.Trading;
using TradingPlatform.Bots;
using TradingPlatform.Infrastructure.Persistence;
using TradingPlatform.News;

namespace TradingPlatform.Api.Controllers;

[ApiController]
[Route("api/trading")]
[Authorize]
public sealed class TradingLedgerController : ControllerBase
{
    private readonly ITradingQueryService _query;
    private readonly IBotEngine _engine;
    private readonly IHostEnvironment _environment;
    private readonly NewsDatabase _news;

    public TradingLedgerController(
        ITradingQueryService query,
        IBotEngine engine,
        IHostEnvironment environment,
        NewsDatabase news)
    {
        _query = query;
        _engine = engine;
        _environment = environment;
        _news = news;
    }

    [HttpGet("orders")]
    public Task<IReadOnlyList<OrderDto>> Orders(CancellationToken cancellationToken) =>
        _query.GetOrdersAsync(cancellationToken);

    [HttpGet("positions")]
    public Task<IReadOnlyList<PositionDto>> Positions(CancellationToken cancellationToken) =>
        _query.GetPositionsAsync(cancellationToken);

    [HttpGet("trades")]
    public Task<IReadOnlyList<TradeDto>> Trades(CancellationToken cancellationToken) =>
        _query.GetTradesAsync(cancellationToken);

    [HttpGet("performance")]
    public async Task<PerformanceDto> Performance([FromQuery] string mode = "Live", CancellationToken cancellationToken = default)
    {
        var root = RepoRoot.Find(_environment.ContentRootPath);
        var news = await _news.ListFilledExecutionsAsync(cancellationToken);
        // Desk closes are part of the same result as the chart-strategy trades. Adding their cash again would count it twice.
        var performance = await _query.GetPerformanceAsync(mode, cancellationToken, ExternalBookCash.DeskCloses(root, news));
        var books = new List<StrategyResultDto>
        {
            ExternalBookOverview.Pump(UnexplainedPumpDeskStore.Read(root)),
            ExternalBookOverview.News(news),
            ExternalBookOverview.Funding(FundingTakeDeskStore.Read(root)),
        };
        if (performance.StrategyResults is not null)
        {
            books.AddRange(performance.StrategyResults);
        }

        return performance with { StrategyResults = books };
    }

    [HttpPost("positions/{positionId:guid}/close")]
    public async Task<IActionResult> ClosePosition(Guid positionId, CancellationToken cancellationToken)
    {
        await _engine.ClosePositionAsync(positionId, cancellationToken);
        return NoContent();
    }
}
