using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Abstractions.MarketData;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Positions;
using TradingPlatform.Domain.Risk;
using TradingPlatform.Domain.Trading;
using TradingPlatform.News;
using TradingPlatform.Risk;
using TradingPlatform.Trading;

using TradingPlatform.Bots;

namespace TradingPlatform.Bots;

/// <summary>
/// Scans every USD-M coin. When the next funding is at least 1% in either direction, the coin is prepared a minute
/// before settlement. A separate timer on the Binance server clock then opens the receiving side 5 seconds before
/// settlement and, 1 second after it, sends one market order of twice the size: it closes the receiving side and opens
/// the opposite one. The opposite side gets a 2% last-price stop on Binance and is closed at the market after 5 minutes.
/// Live entries follow the same venue and <c>Trading:LiveTradingEnabled</c> switch as pump shorts.
/// </summary>
public sealed partial class FundingTakeWorker : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly TimeSpan ClockMaxAge = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ClockMaxRoundTrip = TimeSpan.FromMilliseconds(1500);

    /// <summary>After this an entry order Binance does not know, or ended without a fill, cannot fill any more.</summary>
    private static readonly TimeSpan EntrySettle = TimeSpan.FromSeconds(10);
    private readonly IServiceScopeFactory _scopes;
    private readonly IHostEnvironment _environment;
    private readonly IOptionsMonitor<FundingTakeOptions> _options;
    private readonly ILogger<FundingTakeWorker> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, EventRun> _runs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _pnlTriedAt = new(StringComparer.Ordinal);
    private FundingBook _book = new();
    private string _root = string.Empty;
    private long _offsetTicks;
    private long _clockSyncedTicks;
    private CancellationToken _stopping;

    public FundingTakeWorker(
        IServiceScopeFactory scopes,
        IHostEnvironment environment,
        IOptionsMonitor<FundingTakeOptions> options,
        ILogger<FundingTakeWorker> logger)
    {
        _scopes = scopes;
        _environment = environment;
        _options = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        _root = RepoRoot.Find(_environment.ContentRootPath);
        try
        {
            _book = await LoadAsync(StatePath(_root), stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Funding Take state could not be read. The worker stays off so open positions are not lost.");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var options = _options.CurrentValue ?? new FundingTakeOptions();
            try
            {
                await CycleAsync(options, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Funding Take cycle failed. Timers already running are not affected.");
            }

            await Delay(TimeSpan.FromSeconds(Math.Max(5, options.PollSeconds)), stoppingToken);
        }
    }

    private DateTimeOffset ServerNow() =>
        DateTimeOffset.UtcNow + TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));

    private bool ClockFresh()
    {
        var synced = Interlocked.Read(ref _clockSyncedTicks);
        return synced > 0 && DateTimeOffset.UtcNow.UtcTicks - synced < ClockMaxAge.Ticks;
    }

    /// <summary>Three round trips to <c>fapi/v1/time</c>. The fastest one sets the offset, because its midpoint is the tightest.</summary>
    private async Task<bool> SyncClockAsync(IPublicMarketDataClient market, CancellationToken cancellationToken)
    {
        TimeSpan? best = null;
        var bestTrip = TimeSpan.MaxValue;
        for (var i = 0; i < 3; i++)
        {
            var sent = DateTimeOffset.UtcNow;
            var server = await market.GetServerTimeAsync(cancellationToken);
            var received = DateTimeOffset.UtcNow;
            if (server is not { } stamp)
            {
                continue;
            }

            var trip = received - sent;
            if (trip < bestTrip)
            {
                bestTrip = trip;
                best = FundingTake.ClockOffset(sent, received, stamp);
            }
        }

        if (best is not { } offset || bestTrip > ClockMaxRoundTrip)
        {
            _logger.LogWarning("FundingTake could not read the Binance clock (best round trip {Trip} ms).", best is null ? -1 : (int)bestTrip.TotalMilliseconds);
            return false;
        }

        Interlocked.Exchange(ref _offsetTicks, offset.Ticks);
        Interlocked.Exchange(ref _clockSyncedTicks, DateTimeOffset.UtcNow.UtcTicks);
        _logger.LogDebug("FundingTake Binance clock offset {Offset} ms, round trip {Trip} ms.", (int)offset.TotalMilliseconds, (int)bestTrip.TotalMilliseconds);
        return true;
    }

    /// <summary>Task.Delay on Windows can be ~16 ms late, so it stops 25 ms short and the rest is spun on the server clock.</summary>
    private async Task WaitUntilAsync(DateTimeOffset target, CancellationToken cancellationToken)
    {
        while (true)
        {
            var left = target - ServerNow();
            if (left <= TimeSpan.Zero)
            {
                return;
            }

            if (left > TimeSpan.FromMilliseconds(40))
            {
                await Task.Delay(left - TimeSpan.FromMilliseconds(25), cancellationToken);
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            Thread.SpinWait(50);
        }
    }

    private async Task CycleAsync(FundingTakeOptions options, CancellationToken cancellationToken)
    {
        using var scope = _scopes.CreateScope();
        var market = scope.ServiceProvider.GetRequiredService<IPublicMarketDataClient>();
        var trading = scope.ServiceProvider.GetRequiredService<IOptions<TradingOptions>>().Value;
        var liveEntries = trading.VenueKind == TradingVenueKind.Live && trading.EntriesEnabled;
        IExchangeConnector? connector = null;
        var account = scope.ServiceProvider.GetRequiredService<ILiveAccountCache>().Current;
        var accountFresh = false;
        var now = DateTimeOffset.UtcNow;

        if (trading.VenueKind == TradingVenueKind.Live)
        {
            connector = await ConnectorAsync(scope.ServiceProvider, cancellationToken);
            if (connector is not null)
            {
                await ResumeRunsAsync();
                await RememberPnlAsync(connector, cancellationToken);
            }
        }

        var checks = new List<FundingTakeCheckRow>();
        var scanning = options.Enabled
            && await DeskRunSwitch.IsOnAsync(scope.ServiceProvider.GetRequiredService<ITradingStore>(), DeskRunSwitch.FundingKey, cancellationToken);
        if (!scanning)
        {
            await CancelArmedAsync("Funding Take was switched off before the entry.");
            await PublishAsync(account, checks, false, cancellationToken);
            return;
        }

        if (!FundingTake.InScanWindow(ServerNow(), options))
        {
            await PublishAsync(account, checks, scanning, cancellationToken);
            return;
        }

        IReadOnlyList<FuturesPremiumIndex> premium;
        try
        {
            premium = await market.GetPremiumIndexAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Funding Take could not read premium index. No new order.");
            await PublishAsync(account, checks, scanning, cancellationToken);
            return;
        }

        await RefreshPlansAsync(premium, options);

        Dictionary<string, RankedUsdtSpotSymbol> filters;
        try
        {
            filters = (await market.GetUsdtUniverseAsync(cancellationToken))
                .ToDictionary(row => row.Symbol, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Funding Take could not read coin filters.");
            filters = new Dictionary<string, RankedUsdtSpotSymbol>(StringComparer.OrdinalIgnoreCase);
        }

        var serverNow = ServerNow();
        var candidates = premium
            .Select(row => (Row: row, Decision: FundingTake.Decide(row.Symbol, row.LastFundingRate, row.NextFundingTime, row.MarkPrice, serverNow, options)))
            .Where(item => FundingTake.SideFor(item.Row.LastFundingRate, options.MinAbsFundingRate) is not null)
            .OrderByDescending(item => Math.Abs(item.Row.LastFundingRate))
            .ToList();

        foreach (var item in candidates)
        {
            var check = new FundingTakeCheckRow
            {
                At = now,
                Coin = item.Row.Symbol,
                Signal = item.Decision.Signal,
                Reason = item.Decision.Reason,
                FundingRate = item.Row.LastFundingRate,
                FundingAt = item.Row.NextFundingTime,
                Entry = item.Row.MarkPrice
            };
            checks.Add(check);

            if (item.Decision.Signal is not (FundingTakeSignals.Long or FundingTakeSignals.Short) || item.Decision.FundingAt is not { } fundingAt)
            {
                continue;
            }

            if (filters.TryGetValue(item.Row.Symbol, out var filter) && filter.QuoteVolume < options.MinQuoteVolume)
            {
                check.Reason = "24-hour volume is under the floor. No order.";
                continue;
            }

            var busy = await BookCheckAsync(item.Row.Symbol, fundingAt, options);
            if (busy is not null)
            {
                check.Reason = busy;
                continue;
            }

            if (!liveEntries || connector is null)
            {
                check.Reason = item.Decision.Reason + " Live entries are off, so no order was sent.";
                _logger.LogInformation("FundingTake {Symbol} is ready. Live entries are off, so no order was sent.", item.Row.Symbol);
                continue;
            }

            if (!accountFresh)
            {
                account = await FreshAccountAsync(scope.ServiceProvider, now, cancellationToken);
                accountFresh = true;
            }

            if (account.OpenPositions.Any(position => position.Symbol.Equals(item.Row.Symbol, StringComparison.OrdinalIgnoreCase) && position.Quantity > 0m)
                || account.OpenOrders.Any(order => order.Symbol.Equals(item.Row.Symbol, StringComparison.OrdinalIgnoreCase)))
            {
                check.Reason = "This coin already has an open position.";
                continue;
            }

            if (filter is null)
            {
                check.OrderState = "Rejected";
                check.Reason = "No Binance USD-M filters. No order.";
                continue;
            }

            try
            {
                await ArmAsync(scope.ServiceProvider, connector, market, account, trading, filter, item.Decision, check, options, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                check.OrderState = "Rejected";
                check.Reason = "Preparing the coin failed: " + ex.Message;
                _logger.LogWarning(ex, "FundingTake {Symbol} could not be prepared. No order.", item.Row.Symbol);
            }
        }

        await PublishAsync(account, checks, scanning, cancellationToken);
    }

    private async Task<string?> BookCheckAsync(string symbol, DateTimeOffset fundingAt, FundingTakeOptions options)
    {
        await _gate.WaitAsync(_stopping);
        try
        {
            if (_book.Tickets.Any(ticket => !ticket.Closed && ticket.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase)))
            {
                return "This coin already has a Funding Take trade in progress.";
            }

            if (_book.Tickets.Any(ticket => ticket.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase) && ticket.FundingAt == fundingAt))
            {
                return "This funding settlement was already handled on this coin.";
            }

            return _book.Tickets.Count(ticket => !ticket.Closed) >= Math.Max(1, options.MaxOpen)
                ? "Funding Take already holds the maximum number of coins."
                : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Everything slow happens here, a minute before settlement: risk check, margin mode, leverage, clock.
    /// The timed task afterwards only sends orders.
    /// </summary>
    private void Launch(FundingTicket ticket)
    {
        var key = Key(ticket);
        if (_runs.TryGetValue(key, out var existing) && !existing.Task.IsCompleted)
        {
            return;
        }

        var run = new EventRun();
        run.Task = Task.Run(() => RunEventAsync(ticket, run, _stopping));
        _runs[key] = run;
    }

    private async Task ResumeRunsAsync()
    {
        List<FundingTicket> open;
        await _gate.WaitAsync(_stopping);
        try
        {
            open = _book.Tickets.Where(ticket => !ticket.Closed).ToList();
        }
        finally
        {
            _gate.Release();
        }

        foreach (var ticket in open)
        {
            Launch(ticket);
        }
    }

    /// <summary>Keeps the planned rate current and calls off an entry whose funding fell under the floor or changed sign.</summary>
    private async Task RefreshPlansAsync(IReadOnlyList<FuturesPremiumIndex> premium, FundingTakeOptions options)
    {
        var rows = premium
            .GroupBy(row => row.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var serverNow = ServerNow();
        await _gate.WaitAsync(_stopping);
        try
        {
            foreach (var ticket in _book.Tickets.Where(item => !item.Closed && serverNow < item.FundingAt))
            {
                if (!rows.TryGetValue(ticket.Symbol, out var row))
                {
                    continue;
                }

                if (row.NextFundingTime != ticket.FundingAt)
                {
                    if (ticket.Phase == FundingTakePhases.Armed && _runs.TryGetValue(Key(ticket), out var moved))
                    {
                        moved.Cancel("Binance moved the funding time.");
                    }

                    continue;
                }

                ticket.FundingRate = row.LastFundingRate;
                if (ticket.Phase == FundingTakePhases.Armed
                    && FundingTake.SideFor(row.LastFundingRate, options.MinAbsFundingRate) != Signal(ticket.Side)
                    && _runs.TryGetValue(Key(ticket), out var run))
                {
                    run.Cancel("Funding moved to " + FundingTake.Percent(row.LastFundingRate) + " before the entry.");
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task CancelArmedAsync(string reason)
    {
        await _gate.WaitAsync(_stopping);
        try
        {
            foreach (var ticket in _book.Tickets.Where(item => item.Phase == FundingTakePhases.Armed && !item.Closed))
            {
                if (_runs.TryGetValue(Key(ticket), out var run))
                {
                    run.Cancel(reason);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RunEventAsync(FundingTicket ticket, EventRun run, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var connector = await ConnectorAsync(scope.ServiceProvider, cancellationToken);
            if (connector is null)
            {
                _logger.LogWarning("FundingTake {Symbol} has no live account connection. The step waits for the next scan.", ticket.Symbol);
                return;
            }

            var market = scope.ServiceProvider.GetRequiredService<IPublicMarketDataClient>();
            if (!ClockFresh())
            {
                await SyncClockAsync(market, cancellationToken);
            }

            for (var guard = 0; guard < 12 && !cancellationToken.IsCancellationRequested; guard++)
            {
                var options = _options.CurrentValue ?? new FundingTakeOptions();
                var step = FundingTake.NextStep(ticket.Phase, ticket.FundingAt, ticket.OppositeOpenedAt, ServerNow(), options);
                switch (step)
                {
                    case FundingTakeStep.WaitForEntry:
                        if (!await EnterAsync(scope.ServiceProvider, connector, ticket, run, options, cancellationToken))
                        {
                            return;
                        }

                        break;
                    case FundingTakeStep.DropBeforeEntry:
                        if (ticket.EntrySent)
                        {
                            await AdoptEntryAsync(connector, ticket, null, ticket.EntrySentAt ?? FundingTake.EntryAt(ticket.FundingAt, options), cancellationToken);
                            break;
                        }

                        await SkipAsync(ticket, "The entry second passed before the order could be sent.");
                        return;
                    case FundingTakeStep.Flip:
                        await FlipAsync(connector, ticket, options, cancellationToken);
                        break;
                    case FundingTakeStep.CloseReceive:
                        if (!await CloseAsync(connector, ticket, "The flip second was missed, so the position was closed at the market.", cancellationToken))
                        {
                            return;
                        }

                        break;
                    case FundingTakeStep.HoldOpposite:
                        await HoldAsync(connector, market, ticket, options, cancellationToken);
                        break;
                    case FundingTakeStep.CloseOpposite:
                        if (!await CloseAsync(connector, ticket, "Held " + options.ShortHoldSeconds.ToString(CultureInfo.InvariantCulture) + " seconds. Closed at the market.", cancellationToken))
                        {
                            return;
                        }

                        break;
                    default:
                        return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "FundingTake {Symbol} step failed in {Phase}. The next scan resumes it.", ticket.Symbol, ticket.Phase);
        }
        finally
        {
            _runs.TryRemove(new KeyValuePair<string, EventRun>(Key(ticket), run));
        }
    }

    /// <summary>A stop left behind on a flat coin would close a position somebody opens there later.</summary>
    private async Task CancelOwnStopAsync(IExchangeConnector connector, FundingTicket ticket, CancellationToken cancellationToken)
    {
        if (ticket.Phase != FundingTakePhases.Opposite)
        {
            return;
        }

        try
        {
            await connector.CancelOrderAsync(ticket.Symbol, ticket.ClientOrderId + FundingTake.StopSuffix, null, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "FundingTake {Symbol} stop was not cancelled after the close.", ticket.Symbol);
        }
    }

    private async Task<ExchangeOrder?> SendAsync(IExchangeConnector connector, PlaceOrderRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await connector.PlaceOrderAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "FundingTake {Symbol} order {ClientId} returned an error. Binance is checked for what happened.", request.Symbol, request.ClientOrderId);
            return null;
        }
    }

    private async Task<OrderLookup?> LookupAsync(IExchangeConnector connector, string clientId, string symbol, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var lookup = await connector.GetOrderAsync(clientId, null, symbol, cancellationToken);
                if (lookup.Kind != OrderLookupKind.Unavailable)
                {
                    return lookup;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "FundingTake {Symbol} order {ClientId} lookup failed.", symbol, clientId);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);
        }

        return null;
    }

    private async Task<(bool Read, ExchangePosition? Position)> ReadPositionAsync(
        IExchangeConnector connector,
        string symbol,
        int attempts,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < Math.Max(1, attempts); attempt++)
        {
            try
            {
                var all = await connector.GetOpenPositionsAsync(cancellationToken);
                return (true, all.FirstOrDefault(position => position.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase) && position.Quantity > 0m));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "FundingTake {Symbol} positions were not read.", symbol);
            }

            if (attempt + 1 < attempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
            }
        }

        return (false, null);
    }

    private Task SkipAsync(FundingTicket ticket, string reason)
    {
        _logger.LogInformation("FundingTake {Symbol} not entered. {Reason}", ticket.Symbol, reason);
        return MutateAsync(() =>
        {
            ticket.Phase = FundingTakePhases.Closed;
            ticket.Closed = true;
            ticket.ClosedAt = ServerNow();
            ticket.CloseReason = "Not entered. " + reason;
            ticket.Quantity = 0m;
            ticket.RealizedPnl = 0m;
        });
    }

    private Task MarkClosedAsync(FundingTicket ticket, string reason)
    {
        _logger.LogInformation("FundingTake {Symbol} closed. {Reason}", ticket.Symbol, reason);
        return MutateAsync(() =>
        {
            ticket.Phase = FundingTakePhases.Closed;
            ticket.Closed = true;
            ticket.ClosedAt = ServerNow();
            ticket.CloseReason = reason;
        });
    }

    private static LiveEntryFacts EntryFacts(TradingOptions trading, ReconciliationState reconciliation) =>
        new(
            TradingMode.Live,
            trading.EntriesEnabled,
            trading.KillSwitchEnabled,
            reconciliation.IsFresh(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(Math.Max(1, trading.ReconciliationMaxAgeSeconds))),
            reconciliation.BlockReason is not null,
            true,
            true,
            true,
            false);

    private static string Signal(string side) =>
        FundingTake.IsLong(side) ? FundingTakeSignals.Long : FundingTakeSignals.Short;

    private static string Key(FundingTicket ticket) =>
        ticket.Symbol.ToUpperInvariant() + "|" + ticket.FundingAt.UtcTicks.ToString(CultureInfo.InvariantCulture);

    private static RiskProfile Copy(RiskProfile source, FundingTakeOptions options, decimal leverage, decimal stopPercent, decimal riskPercent) =>
        new()
        {
            Name = source.Name,
            RiskPerTradePercent = riskPercent,
            StopLossPercent = stopPercent,
            TakeProfitPercent = stopPercent,
            MaxLeverage = leverage,
            MaxDailyLossPercent = source.MaxDailyLossPercent,
            MaxWeeklyLossPercent = source.MaxWeeklyLossPercent,
            MaxDrawdownPercent = source.MaxDrawdownPercent,
            MaxPortfolioRiskPercent = Math.Max(options.MaxPortfolioRiskPercent, riskPercent * Math.Max(1, options.MaxOpen)),
            MaxSimultaneousPositions = Math.Max(1, options.MaxOpen),
            MaxConsecutiveLosses = source.MaxConsecutiveLosses,
            CooldownMinutes = 0,
            MinimumLiquidationSafetyBufferPercent = source.MinimumLiquidationSafetyBufferPercent,
            AllowLive = source.AllowLive,
            IsActive = source.IsActive
        };

    private static Task<IExchangeConnector?> ConnectorAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        LiveDeskConnector.ResolveAsync(services, cancellationToken);

    private static async Task<LiveAccountSnapshot> FreshAccountAsync(IServiceProvider services, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var cache = services.GetRequiredService<ILiveAccountCache>();
        if (cache.Current.UpdatedAt is not { } at || now - at >= TimeSpan.FromSeconds(15))
        {
            await services.GetRequiredService<IExchangeAccountService>().GetStatusAsync(Guid.Empty, cancellationToken);
        }

        return cache.Current;
    }

    private static async Task Delay(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}
