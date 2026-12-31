using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TradingPlatform.Application.Trading;
using TradingPlatform.Bots;
using TradingPlatform.News;

namespace TradingPlatform.Api.Controllers;

[ApiController]
[Route("api/trading/research/funding-take")]
[Authorize]
public sealed class FundingTakeController : ControllerBase
{
    private readonly IHostEnvironment _environment;
    private readonly FundingTakeOptions _options;
    private readonly ITradingStore _store;

    public FundingTakeController(IHostEnvironment environment, IOptions<FundingTakeOptions> options, ITradingStore store)
    {
        _environment = environment;
        _options = options.Value;
        _store = store;
    }

    [HttpGet]
    public async Task<FundingTakeDeskFile> Get(CancellationToken cancellationToken)
    {
        var desk = FundingTakeDeskStore.Read(RepoRoot.Find(_environment.ContentRootPath));
        desk.Enabled = _options.Enabled
            && await DeskRunSwitch.IsOnAsync(_store, DeskRunSwitch.FundingKey, cancellationToken);
        return desk;
    }

    [HttpPost("start")]
    public async Task<IActionResult> Start(CancellationToken cancellationToken)
    {
        await DeskRunSwitch.SetAsync(_store, DeskRunSwitch.FundingKey, true, "Operator Funding Take. Default on.", cancellationToken);
        return Ok(new { running = true });
    }

    [HttpPost("stop")]
    public async Task<IActionResult> Stop(CancellationToken cancellationToken)
    {
        await DeskRunSwitch.SetAsync(_store, DeskRunSwitch.FundingKey, false, "Operator Funding Take. Default on.", cancellationToken);
        return Ok(new { running = false });
    }
}
