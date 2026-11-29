using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TradingPlatform.News;

namespace TradingPlatform.Api.Controllers;

[ApiController]
[Route("api/trading/research/pump-shorts")]
[Authorize]
public sealed class PumpShortsController : ControllerBase
{
    private readonly IHostEnvironment _environment;
    private readonly NewsOptions _news;

    public PumpShortsController(IHostEnvironment environment, IOptions<NewsOptions> news)
    {
        _environment = environment;
        _news = news.Value;
    }

    [HttpGet]
    public UnexplainedPumpDeskFile Get()
    {
        var pump = UnexplainedPumpDeskStore.Read(NewsDeskController.RepoRoot(_environment.ContentRootPath));
        pump.Enabled = _news.UnexplainedPump.Enabled;
        return pump;
    }
}
