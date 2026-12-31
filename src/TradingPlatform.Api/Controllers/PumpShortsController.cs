using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TradingPlatform.Application.Trading;
using TradingPlatform.Bots;
using TradingPlatform.News;

namespace TradingPlatform.Api.Controllers;

[ApiController]
[Route("api/trading/research/pump-shorts")]
[Authorize]
public sealed class PumpShortsController : ControllerBase
{
    private readonly IHostEnvironment _environment;
    private readonly NewsOptions _news;
    private readonly ITradingStore _store;

    public PumpShortsController(IHostEnvironment environment, IOptions<NewsOptions> news, ITradingStore store)
    {
        _environment = environment;
        _news = news.Value;
        _store = store;
    }

    [HttpGet]
    public async Task<UnexplainedPumpDeskFile> Get(CancellationToken cancellationToken)
    {
        var pump = UnexplainedPumpDeskStore.Read(RepoRoot.Find(_environment.ContentRootPath));
        pump.Enabled = _news.UnexplainedPump.Enabled
            && await DeskRunSwitch.IsOnAsync(_store, DeskRunSwitch.PumpKey, cancellationToken);
        return pump;
    }

    [HttpPost("start")]
    public async Task<IActionResult> Start(CancellationToken cancellationToken)
    {
        await DeskRunSwitch.SetAsync(_store, DeskRunSwitch.PumpKey, true, "Operator Pump Shorts. Default on.", cancellationToken);
        return Ok(new { running = true });
    }

    [HttpPost("stop")]
    public async Task<IActionResult> Stop(CancellationToken cancellationToken)
    {
        await DeskRunSwitch.SetAsync(_store, DeskRunSwitch.PumpKey, false, "Operator Pump Shorts. Default on.", cancellationToken);
        return Ok(new { running = false });
    }
}
