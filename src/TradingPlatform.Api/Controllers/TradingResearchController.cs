using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Trading;
using TradingPlatform.Trading;

namespace TradingPlatform.Api.Controllers;

[ApiController]
[Route("api/trading")]
[Authorize]
public sealed class TradingResearchController : ControllerBase
{
    private readonly ITradingQueryService _query;
    private readonly IBacktestService _backtests;
    private readonly IScalpingResearchQuery _scalping;
    private readonly IPriceActionResearchQuery _priceAction;

    public TradingResearchController(
        ITradingQueryService query,
        IBacktestService backtests,
        IScalpingResearchQuery scalping,
        IPriceActionResearchQuery priceAction)
    {
        _query = query;
        _backtests = backtests;
        _scalping = scalping;
        _priceAction = priceAction;
    }

    [HttpGet("risk-profile")]
    public Task<RiskProfileDto> RiskProfile([FromQuery] string? mode, CancellationToken cancellationToken) =>
        _query.GetRiskProfileAsync(mode, cancellationToken);

    [HttpGet("strategies")]
    public Task<IReadOnlyList<StrategyDto>> Strategies([FromQuery] string? mode, CancellationToken cancellationToken) =>
        _query.GetStrategiesAsync(mode, cancellationToken);

    [HttpPut("strategies/{strategyId:guid}/scope")]
    public Task<StrategyDto> UpdateStrategyScope(Guid strategyId, [FromBody] SaveSymbolScopeRequest request, CancellationToken cancellationToken) =>
        _query.UpdateStrategyScopeAsync(strategyId, request.AppliesToAllSymbols, request.Symbols, cancellationToken);

    [HttpPost("strategies")]
    public Task<StrategyDto> CreateStrategy([FromBody] SaveStrategyRequest request, [FromQuery] string? mode, CancellationToken cancellationToken) =>
        _query.CreateStrategyAsync(TradingControllerSupport.UserId(User), request, mode, cancellationToken);

    [HttpPut("strategies/{strategyId:guid}")]
    public Task<StrategyDto> UpdateStrategy(Guid strategyId, [FromBody] SaveStrategyRequest request, CancellationToken cancellationToken) =>
        _query.UpdateStrategyAsync(strategyId, request, cancellationToken);

    [HttpPut("strategies/{strategyId:guid}/enabled")]
    public Task<StrategyDto> SetStrategyEnabled(Guid strategyId, [FromBody] SetStrategyEnabledRequest request, CancellationToken cancellationToken) =>
        _query.SetStrategyEnabledAsync(strategyId, request.Enabled, cancellationToken);

    [HttpGet("strategies/{strategyId:guid}/preview")]
    public Task<StrategyPreviewDto> PreviewStrategy(
        Guid strategyId,
        [FromQuery] string? symbol,
        [FromQuery] int? limit,
        CancellationToken cancellationToken) =>
        _query.PreviewStrategyAsync(strategyId, symbol, limit, cancellationToken);

    [HttpGet("risk-profiles")]
    public Task<IReadOnlyList<RiskProfileDto>> RiskProfiles([FromQuery] string? mode, CancellationToken cancellationToken) =>
        _query.GetRiskProfilesAsync(mode, cancellationToken);

    [HttpPut("risk-profiles/{riskProfileId:guid}/scope")]
    public Task<RiskProfileDto> UpdateRiskScope(Guid riskProfileId, [FromBody] SaveSymbolScopeRequest request, CancellationToken cancellationToken) =>
        _query.UpdateRiskScopeAsync(riskProfileId, request.AppliesToAllSymbols, request.Symbols, cancellationToken);

    [HttpPost("risk-profiles")]
    public Task<RiskProfileDto> CreateRiskProfile([FromBody] SaveRiskProfileRequest request, CancellationToken cancellationToken) =>
        _query.CreateRiskProfileAsync(request, cancellationToken);

    [HttpPut("risk-profiles/{riskProfileId:guid}")]
    public Task<RiskProfileDto> UpdateRiskProfile(Guid riskProfileId, [FromBody] SaveRiskProfileRequest request, CancellationToken cancellationToken) =>
        _query.UpdateRiskProfileAsync(riskProfileId, request, cancellationToken);

    [HttpPost("risk-profiles/{riskProfileId:guid}/activate")]
    public Task<RiskProfileDto> ActivateRiskProfile(Guid riskProfileId, CancellationToken cancellationToken) =>
        _query.ActivateRiskProfileAsync(riskProfileId, cancellationToken);

    [HttpGet("risk-profiles/preview")]
    public Task<RiskPreviewDto> PreviewRisk(
        [FromQuery] string mode,
        [FromQuery] decimal price,
        CancellationToken cancellationToken) =>
        _query.PreviewRiskAsync(mode, price, cancellationToken);

    [HttpPost("backtests")]
    public Task<BacktestResultDto> RunBacktest([FromBody] RunBacktestRequest request, CancellationToken cancellationToken) =>
        _backtests.RunAsync(TradingControllerSupport.UserId(User), request, cancellationToken);

    [HttpGet("research/scalping")]
    public Task<ScalpingResearchSummaryDto> ScalpingResearch(CancellationToken cancellationToken) =>
        _scalping.GetSummaryAsync(cancellationToken);

    [HttpGet("research/scalping/coverage")]
    public Task<IReadOnlyList<ScalpingCoverageDto>> ScalpingCoverage(CancellationToken cancellationToken) =>
        _scalping.GetCoverageAsync(cancellationToken);

    [HttpGet("research/scalping/runs/{id}")]
    public async Task<ActionResult<ScalpingResearchRunDto>> ScalpingRun(string id, CancellationToken cancellationToken)
    {
        var run = await _scalping.GetRunAsync(id, cancellationToken);
        return run is null ? NotFound() : Ok(run);
    }

    [HttpGet("research/scalping/price-action")]
    public Task<PriceActionResearchSummaryDto> PriceActionResearch(CancellationToken cancellationToken) =>
        _priceAction.GetSummaryAsync(cancellationToken);

    [HttpGet("research/scalping/price-action/occurrences")]
    public Task<IReadOnlyList<PriceActionOccurrenceDto>> PriceActionOccurrences(CancellationToken cancellationToken) =>
        _priceAction.GetOccurrencesAsync(cancellationToken);

    [HttpGet("/api/strategies/cross-sectional-reversal")]
    public CrossSectionalReversalStatusDto CrossSectionalReversal([FromServices] IOptions<TradingOptions> options) =>
        CrossSectionalReversalGate.Describe(options.Value);

    [HttpGet("/api/strategies/cross-sectional-reversal/{strategyId}/status")]
    public ActionResult<CrossSectionalReversalStatusDto> CrossSectionalStatus(string strategyId, [FromServices] IOptions<TradingOptions> options) =>
        KnownCrossSection(strategyId) ? CrossSectionalReversalGate.Describe(options.Value) : NotFound();

    [HttpGet("/api/strategies/cross-sectional-reversal/{strategyId}/ranking")]
    public ActionResult<object> CrossSectionalRanking(string strategyId) =>
        KnownCrossSection(strategyId)
            ? new { strategyId, candidates = Array.Empty<object>(), reason = "INSUFFICIENT_DATA", notice = "No live ranking snapshot. Forward returns are not used." }
            : NotFound();

    [HttpGet("/api/strategies/cross-sectional-reversal/{strategyId}/risk")]
    public ActionResult<object> CrossSectionalRisk(string strategyId, [FromServices] IOptions<TradingOptions> options)
    {
        if (!KnownCrossSection(strategyId))
        {
            return NotFound();
        }

        var flags = options.Value.CrossSectionalReversal ?? new CrossSectionalReversalOptions();
        return new
        {
            maxLongPositions = flags.MaxLongPositions,
            maxShortPositions = flags.MaxShortPositions,
            maxTotalPositions = flags.MaxTotalPositions,
            maxCrossSectionalRiskPercent = flags.MaxCrossSectionalRiskPercent,
            maxPerPositionRiskPercent = flags.MaxPerPositionRiskPercent,
            maxLeverage = flags.MaxLeverage,
            marginMode = "Isolated",
            sizing = "EQUAL_RISK",
            dailyLossOnIsolatedEntries = "NOT_APPLIED_BY_EXISTING_RISK_ENGINE"
        };
    }

    [HttpGet("/api/strategies/cross-sectional-reversal/{strategyId}/rebalance")]
    public ActionResult<object> CrossSectionalRebalance(string strategyId) =>
        KnownCrossSection(strategyId)
            ? new { strategyId, rebalance = (object?)null, reason = "INSUFFICIENT_DATA" }
            : NotFound();

    [HttpPost("/api/strategies/cross-sectional-reversal/{strategyId}/paper/enable")]
    public ActionResult CrossSectionalPaperEnable(string strategyId) =>
        KnownCrossSection(strategyId)
            ? Conflict(new { paper = "OFF", reason = "PAPER = OFF. Production approval is INSUFFICIENT_EVIDENCE." })
            : NotFound();

    [HttpPost("/api/strategies/cross-sectional-reversal/{strategyId}/paper/disable")]
    public ActionResult CrossSectionalPaperDisable(string strategyId, [FromServices] IOptions<TradingOptions> options) =>
        KnownCrossSection(strategyId) ? Ok(CrossSectionalReversalGate.Describe(options.Value)) : NotFound();

    [HttpPost("/api/strategies/cross-sectional-reversal/{strategyId}/live/enable")]
    public ActionResult CrossSectionalLiveEnable(string strategyId, [FromServices] IOptions<TradingOptions> options)
    {
        if (!KnownCrossSection(strategyId))
        {
            return NotFound();
        }

        var flags = options.Value.CrossSectionalReversal;
        flags.Enabled = true;
        flags.LiveEnabled = true;
        if (strategyId.Contains("1h", StringComparison.OrdinalIgnoreCase))
        {
            flags.Return1hEnabled = true;
        }
        else
        {
            flags.Return15mEnabled = true;
        }

        return Ok(CrossSectionalReversalGate.Describe(options.Value));
    }

    [HttpPost("/api/strategies/cross-sectional-reversal/{strategyId}/live/disable")]
    public ActionResult CrossSectionalLiveDisable(string strategyId, [FromServices] IOptions<TradingOptions> options)
    {
        if (!KnownCrossSection(strategyId))
        {
            return NotFound();
        }

        var flags = options.Value.CrossSectionalReversal;
        if (strategyId.Contains("1h", StringComparison.OrdinalIgnoreCase))
        {
            flags.Return1hEnabled = false;
        }
        else if (strategyId.Contains("15m", StringComparison.OrdinalIgnoreCase))
        {
            flags.Return15mEnabled = false;
        }
        else
        {
            flags.LiveEnabled = false;
        }

        if (!flags.Return1hEnabled && !flags.Return15mEnabled)
        {
            flags.LiveEnabled = false;
        }

        return Ok(CrossSectionalReversalGate.Describe(options.Value));
    }

    [HttpGet("research/contextual-price-action")]
    public Task<ContextualPriceActionSummaryDto> ContextualPriceAction(CancellationToken cancellationToken) =>
        _priceAction.GetContextualSummaryAsync(cancellationToken);

    private static bool KnownCrossSection(string strategyId) =>
        strategyId is "cross_sectional_reversal_return_15m" or "cross_sectional_reversal_return_1h" or "cross_sectional_reversal";
}
