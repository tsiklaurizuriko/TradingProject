using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TradingPlatform.News;

namespace TradingPlatform.Api.Controllers;

[ApiController]
[Route("api/trading/research/funding-take")]
[Authorize]
public sealed class FundingTakeController : ControllerBase
{
    private readonly IHostEnvironment _environment;
    private readonly FundingTakeOptions _options;

    public FundingTakeController(IHostEnvironment environment, IOptions<FundingTakeOptions> options)
    {
        _environment = environment;
        _options = options.Value;
    }

    [HttpGet]
    public FundingTakeDeskFile Get()
    {
        var desk = FundingTakeDeskStore.Read(NewsDeskController.RepoRoot(_environment.ContentRootPath));
        desk.Enabled = _options.Enabled;
        return desk;
    }
}
