using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using TradingPlatform.Api.Health;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Trading;
using TradingPlatform.Trading;

namespace TradingPlatform.Api.Controllers;

[ApiController]
[Route("api/system")]
public sealed class SystemController : ControllerBase
{
    private readonly HealthCheckService _healthCheckService;
    private readonly IOptions<TradingOptions> _trading;
    private readonly ReconciliationState _reconciliation;
    private readonly ILiveAccountCache _live;
    private readonly IExchangeEventSignal _events;

    public SystemController(
        HealthCheckService healthCheckService,
        IOptions<TradingOptions> trading,
        ReconciliationState reconciliation,
        ILiveAccountCache live,
        IExchangeEventSignal events)
    {
        _healthCheckService = healthCheckService;
        _trading = trading;
        _reconciliation = reconciliation;
        _live = live;
        _events = events;
    }

    [HttpGet("health")]
    [AllowAnonymous]
    public async Task<IActionResult> Health(CancellationToken cancellationToken)
    {
        var report = await _healthCheckService.CheckHealthAsync(cancellationToken);
        var options = _trading.Value;
        var live = _live.Current;
        var maxAge = TimeSpan.FromSeconds(Math.Max(1, options.ReconciliationMaxAgeSeconds));
        var databaseReady = report.Entries.TryGetValue(DatabaseHealthCheck.Name, out var database)
            && database.Status == HealthStatus.Healthy;
        var exchangeReady = live.HasKeys && live.FuturesBookFresh;
        var reconciliationReady = _reconciliation.IsFresh(DateTimeOffset.UtcNow, maxAge);
        var riskValid = true;
        var gateOpen = options.EntriesEnabled
            && !options.KillSwitchEnabled
            && reconciliationReady
            && _reconciliation.BlockReason is null
            && exchangeReady;
        var blockedReason = gateOpen
            ? null
            : !options.EntriesEnabled
                ? LiveEntryGate.EntriesOffMessage(options.VenueKind)
                : options.KillSwitchEnabled
                    ? "Kill switch is active."
                    : _reconciliation.BlockReason
                        ?? (reconciliationReady ? null : "Exchange reconciliation is missing or stale.");
        var stream = _events.Status;
        var streamMessage = stream.Message;

        // Both texts can hold coin names or a raw exception message.
        if (User.Identity?.IsAuthenticated != true)
        {
            blockedReason = blockedReason is null ? null : "New entries are blocked. Sign in to see why.";
            streamMessage = stream.Connected ? "Connected." : "Not connected.";
        }

        return Ok(new
        {
            status = report.Status.ToString(),
            applicationStarted = true,
            databaseReady,
            exchangeReady,
            reconciliationReady,
            userStreamConnected = stream.Connected,
            userStreamMessage = streamMessage,
            riskConfigurationValid = riskValid,
            liveEntryGateOpen = gateOpen,
            unresolvedOrderCount = _reconciliation.UnresolvedOrderCount,
            blockedReason,
            liveTradingEnabled = options.VenueKind == TradingVenueKind.Live && options.LiveTradingEnabled,
            venue = options.VenueKind.ToString(),
            entriesEnabled = options.EntriesEnabled,
            supportedMode = "Live",
            defaultMode = "Live",
            entries = report.Entries.ToDictionary(
                e => e.Key,
                e => new { status = e.Value.Status.ToString(), e.Value.Description })
        });
    }
}
