using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TradingPlatform.Application.Trading;
using TradingPlatform.Bots;
using TradingPlatform.Domain.Errors;
using TradingPlatform.Infrastructure.Persistence;

namespace TradingPlatform.Api.Controllers;

[ApiController]
[Route("api/trading")]
[Authorize]
public sealed class TradingBotsController : ControllerBase
{
    private readonly ITradingQueryService _query;
    private readonly IBotLifecycleService _lifecycle;
    private readonly IBotEngine _engine;
    private readonly ITradingStore _store;
    private readonly NewsDatabase _news;

    public TradingBotsController(
        ITradingQueryService query,
        IBotLifecycleService lifecycle,
        IBotEngine engine,
        ITradingStore store,
        NewsDatabase news)
    {
        _query = query;
        _lifecycle = lifecycle;
        _engine = engine;
        _store = store;
        _news = news;
    }

    [HttpGet("bots")]
    public Task<IReadOnlyList<BotDto>> Bots(CancellationToken cancellationToken) =>
        _query.GetBotsAsync(cancellationToken);

    [HttpPost("bots/start-symbol")]
    public Task<BotDto> StartSymbol([FromBody] StartSymbolRequest request, CancellationToken cancellationToken)
    {
        var mode = TradingControllerSupport.RequireLive(request.Mode);
        return _lifecycle.StartSymbolAsync(TradingControllerSupport.UserId(User), request.Symbol, mode, request.StrategyId, request.RiskProfileId, cancellationToken);
    }

    [HttpPost("bots/create")]
    public Task<CreateBotsResult> CreateBots([FromBody] CreateBotsRequest request, CancellationToken cancellationToken)
    {
        var mode = TradingControllerSupport.RequireLive(request.Mode);
        return _lifecycle.CreateSymbolBotsAsync(TradingControllerSupport.UserId(User), mode, request.StrategyId, request.RiskProfileId, request.Symbols ?? [], cancellationToken);
    }

    [HttpPost("bots/start-all")]
    public Task<StartBotsResult> StartAll([FromBody] StartBotsRequest request, CancellationToken cancellationToken)
    {
        var parsed = TradingControllerSupport.RequireLive(request.Mode);

        return _lifecycle.StartAllIdleAsync(TradingControllerSupport.UserId(User), parsed, request.PreferredStrategyId, cancellationToken);
    }

    [HttpPost("bots/start-strategy")]
    public Task<StartBotsResult> StartStrategy([FromBody] StrategyBotsRequest request, CancellationToken cancellationToken)
    {
        var parsed = TradingControllerSupport.RequireLive(request.Mode);

        if (request.StrategyId == Guid.Empty)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "Pick a strategy group.");
        }

        return _lifecycle.StartAllIdleAsync(TradingControllerSupport.UserId(User), parsed, request.StrategyId, cancellationToken);
    }

    [HttpPost("bots/stop-all")]
    public Task<StopBotsResult> StopAll([FromBody] StartBotsRequest request, CancellationToken cancellationToken)
    {
        var parsed = TradingControllerSupport.RequireLive(request.Mode);

        return _lifecycle.StopAllRunningAsync(TradingControllerSupport.UserId(User), parsed, request.PreferredStrategyId, cancellationToken);
    }

    [HttpPost("bots/stop-strategy")]
    public Task<StopBotsResult> StopStrategy([FromBody] StrategyBotsRequest request, CancellationToken cancellationToken)
    {
        var parsed = TradingControllerSupport.RequireLive(request.Mode);

        if (request.StrategyId == Guid.Empty)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "Pick a strategy group.");
        }

        return _lifecycle.StopAllRunningAsync(TradingControllerSupport.UserId(User), parsed, request.StrategyId, cancellationToken);
    }

    [HttpPost("bots/not-active-strategy")]
    public Task<SetBotsActiveResult> SetStrategyNotActive([FromBody] SetStrategyBotsActiveRequest request, CancellationToken cancellationToken)
    {
        var parsed = TradingControllerSupport.RequireLive(request.Mode);

        return _lifecycle.SetStrategyBotsNotActiveAsync(TradingControllerSupport.UserId(User), parsed, request.StrategyId, request.IsNotActive, cancellationToken);
    }

    [HttpPost("bots/{botId:guid}/start")]
    public Task<BotDto> Start(Guid botId, CancellationToken cancellationToken) =>
        _lifecycle.StartAsync(botId, cancellationToken);

    [HttpPost("bots/{botId:guid}/stop")]
    public Task<BotDto> Stop(Guid botId, CancellationToken cancellationToken) =>
        _lifecycle.StopAsync(botId, cancellationToken);

    [HttpDelete("bots/{botId:guid}")]
    public Task<DeleteBotsResult> Delete(Guid botId, CancellationToken cancellationToken) =>
        _lifecycle.DeleteBotsAsync([botId], null, cancellationToken);

    [HttpPost("bots/delete")]
    public Task<DeleteBotsResult> DeleteMany([FromBody] DeleteBotsRequest request, CancellationToken cancellationToken)
    {
        var parsed = TradingControllerSupport.RequireLive(request.Mode);

        return _lifecycle.DeleteBotsAsync(request.Ids ?? [], parsed, cancellationToken);
    }

    /// <summary>Runs to the end even when the browser disconnects, so a stop is never half applied.</summary>
    [HttpPost("emergency-stop")]
    public async Task<IActionResult> EmergencyStop(CancellationToken cancellationToken)
    {
        // Bots and desks are stopped separately: one that cannot be stopped must not leave the others running.
        var failures = new List<Exception>();
        await TryStopAsync(() => _lifecycle.EmergencyStopAsync(CancellationToken.None), failures);
        failures.AddRange(await StopDesksAsync(CancellationToken.None));
        return failures.Count == 0
            ? NoContent()
            : throw new AggregateException("Emergency stop did not stop everything. Check each bot and desk.", failures);
    }

    /// <summary>
    /// Stops all bots and closes every live position with reduce-only market orders.
    /// Runs to the end even when the browser disconnects, so no position is left out.
    /// </summary>
    [HttpPost("flatten-all")]
    public async Task<FlattenAllReport> FlattenAll(CancellationToken cancellationToken)
    {
        // A desk that cannot be stopped is reported, but it never keeps the positions from being closed.
        var failures = await StopDesksAsync(CancellationToken.None);
        var report = await _engine.FlattenAllAsync($"Flatten all by operator {User.Identity?.Name ?? "unknown"}.", CancellationToken.None);
        return failures.Count == 0
            ? report
            : report with { Failures = [.. report.Failures, .. failures.Select(ex => $"A desk could not be stopped and may trade again: {ex.Message}")] };
    }

    private async Task<List<Exception>> StopDesksAsync(CancellationToken cancellationToken)
    {
        var failures = new List<Exception>();
        await TryStopAsync(
            async () =>
            {
                var session = await _news.GetOrCreateSessionAsync(cancellationToken);
                session.Running = false;
                session.StoppedAt = DateTimeOffset.UtcNow;
                await _news.SaveAsync(cancellationToken);
            },
            failures);
        await TryStopAsync(
            () => DeskRunSwitch.SetAsync(_store, DeskRunSwitch.PumpKey, false, "Operator Pump Shorts. Default on.", cancellationToken),
            failures);
        await TryStopAsync(
            () => DeskRunSwitch.SetAsync(_store, DeskRunSwitch.FundingKey, false, "Operator Funding Take. Default on.", cancellationToken),
            failures);
        return failures;
    }

    private static async Task TryStopAsync(Func<Task> stop, List<Exception> failures)
    {
        try
        {
            await stop();
        }
        catch (Exception ex)
        {
            failures.Add(ex);
        }
    }

    [HttpGet("price-action/arm")]
    public Task<PriceActionArmDto> PriceActionArm(CancellationToken cancellationToken) =>
        _lifecycle.GetPriceActionArmAsync(cancellationToken);

    [HttpPut("price-action/arm")]
    public Task<PriceActionArmDto> SetPriceActionArm([FromBody] SetPriceActionArmRequest request, CancellationToken cancellationToken) =>
        _lifecycle.SetPriceActionArmAsync(request, cancellationToken);
}
