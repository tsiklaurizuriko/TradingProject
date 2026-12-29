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

namespace TradingPlatform.Api.Hosting;

/// <summary>
/// Scans every USD-M coin. When the next funding is at least 1% in either direction, the coin is prepared a minute
/// before settlement. A separate timer on the Binance server clock then opens the receiving side 5 seconds before
/// settlement and, 1 second after it, sends one market order of twice the size: it closes the receiving side and opens
/// the opposite one. The opposite side gets a 2% last-price stop on Binance and is closed at the market after 5 minutes.
/// Live entries follow the same venue and <c>Trading:LiveTradingEnabled</c> switch as pump shorts.
/// </summary>
public sealed class FundingTakeWorker : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly TimeSpan ClockMaxAge = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ClockMaxRoundTrip = TimeSpan.FromMilliseconds(1500);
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
        _root = FindRepo(_environment.ContentRootPath);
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
        if (!options.Enabled)
        {
            await CancelArmedAsync("Funding Take was switched off before the entry.");
            await PublishAsync(account, checks, false, cancellationToken);
            return;
        }

        if (!FundingTake.InScanWindow(ServerNow(), options))
        {
            await PublishAsync(account, checks, options.Enabled, cancellationToken);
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
            await PublishAsync(account, checks, options.Enabled, cancellationToken);
            return;
        }

        await RefreshPlansAsync(premium, options);

        Dictionary<string, RankedUsdtSpotSymbol> filters;
        try
        {
            filters = (await market.GetPaperUniverseAsync(cancellationToken))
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

            if (account.OpenPositions.Any(position => position.Symbol.Equals(item.Row.Symbol, StringComparison.OrdinalIgnoreCase) && position.Quantity > 0m))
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

        await PublishAsync(account, checks, options.Enabled, cancellationToken);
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
    private async Task ArmAsync(
        IServiceProvider services,
        IExchangeConnector connector,
        IPublicMarketDataClient market,
        LiveAccountSnapshot account,
        TradingOptions trading,
        RankedUsdtSpotSymbol filter,
        FundingTakeDecision decision,
        FundingTakeCheckRow check,
        FundingTakeOptions options,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var fundingAt = decision.FundingAt!.Value;
        var store = services.GetRequiredService<ITradingStore>();
        var source = await store.GetNewsRiskAsync(cancellationToken);
        var (equity, available, equityBlock) = NewsTradeAdapter.LiveEquity(account, now, TimeSpan.FromMinutes(2));
        if (equityBlock is not null)
        {
            check.OrderState = "Rejected";
            check.Reason = equityBlock;
            return;
        }

        // The flip order opens the opposite side while the receiving side's margin is being released, so twice the margin must be free.
        if (available < options.EntryMarginUsdt * 2m * 1.02m)
        {
            check.OrderState = "Rejected";
            check.Reason = "Available balance is under twice the " + options.EntryMarginUsdt.ToString("0.##", CultureInfo.InvariantCulture) + " USDT entry. No order.";
            return;
        }

        int openCount;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            openCount = _book.Tickets.Count(ticket => !ticket.Closed);
        }
        finally
        {
            _gate.Release();
        }

        var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var openLoss = Math.Min(0m, account.OpenPositions.Sum(position => position.UnrealizedPnL));
        var dailyPnl = await store.SumClosedPnLSinceForModeAsync(TradingMode.Live, dayStart, cancellationToken) + openLoss;
        var weeklyPnl = await store.SumClosedPnLSinceForModeAsync(TradingMode.Live, BotEngine.WeekStart(now), cancellationToken) + openLoss;
        var streak = await store.GetLossStreakForModeAsync(TradingMode.Live, cancellationToken);
        var admin = await store.GetFirstAdminAsync(cancellationToken);
        var liveAccount = await services.GetRequiredService<IExchangeCredentialStore>().GetLiveAccountAsync(admin.Id, cancellationToken);
        decimal? drawdown = null;
        if (liveAccount is not null)
        {
            var (peak, lastPointAt) = await store.GetEquityPeakAsync(liveAccount.Id, TradingMode.Live, now.AddDays(-Math.Max(1, trading.EquityPeakLookbackDays)), cancellationToken);
            drawdown = BotEngine.DrawdownPercent(peak, lastPointAt, account.FuturesEquity, now);
        }

        var exchangeCap = await connector.GetMaxIsolatedLeverageAsync(decision.Symbol, cancellationToken);
        var leverage = Math.Max(1m, options.Leverage);
        if (exchangeCap > 0)
        {
            leverage = Math.Min(leverage, exchangeCap);
        }

        var side = decision.Signal == FundingTakeSignals.Short ? PositionSide.Short : PositionSide.Long;
        var stopPercent = Math.Max(0.1m, options.ShortStopPercent);

        // Risk per trade is set to the planned stop loss of the full margin, so the entry is sized by margin, not shrunk by the percent budget.
        var plannedLoss = options.EntryMarginUsdt * leverage * stopPercent / 100m;
        var riskPercent = Math.Ceiling(plannedLoss / available * 100m * 1.02m * 100m) / 100m;
        if (riskPercent > 100m)
        {
            check.OrderState = "Rejected";
            check.Reason = "The planned loss is larger than the available balance. No order.";
            return;
        }

        var profile = Copy(source, options, leverage, stopPercent, riskPercent);
        var snapshot = new RiskSnapshot
        {
            Equity = equity,
            AvailableBalance = available,
            Symbol = decision.Symbol,
            Price = decision.MarkPrice,
            Side = side,
            AccountDailyPnL = dailyPnl,
            AccountWeeklyPnL = weeklyPnl,
            DrawdownPercent = drawdown,
            SymbolAlreadyOpen = false,
            OpenPositionCount = openCount,
            ConsecutiveLosses = streak.ConsecutiveLosses,
            LastLossAt = streak.LastLossAt,
            MarketDataAgeMs = 0,
            Sizing = new RiskSizingHints
            {
                StepSize = filter.StepSize,
                MinQuantity = filter.MinQuantity,
                MinNotional = filter.MinNotional,
                QuantityPrecision = filter.QuantityPrecision,
                MaxMarginUsdt = options.EntryMarginUsdt,
                ExchangeMaxLeverage = exchangeCap,
                TakerFeePercent = await connector.GetTakerFeePercentAsync(decision.Symbol, cancellationToken) ?? RiskEngine.DefaultTakerFeePercent,
                SlippagePercent = RiskEngine.DefaultSlippagePercent
            }
        };

        var risk = services.GetRequiredService<IRiskEngine>();
        var clientId = FundingTake.ClientOrderId(decision.Symbol, fundingAt);
        var handoff = NewsTradeAdapter.Handoff(
            decision.Signal,
            decision.MarkPrice,
            filter.TickSize,
            profile,
            snapshot,
            risk,
            now,
            true,
            true,
            clientId);
        if (handoff.RiskDecision == "Approved")
        {
            var block = RiskLiveGuard.Reject(
                TradingMode.Live,
                profile,
                new LiveRiskFacts(
                    equity,
                    0m,
                    openCount,
                    0,
                    dailyPnl,
                    profile.RiskPerTradePercent,
                    handoff.Leverage,
                    profile.StopLossPercent,
                    handoff.Quantity,
                    handoff.Notional,
                    filter.MinQuantity,
                    filter.MinNotional,
                    available,
                    handoff.Margin,
                    trading.KillSwitchEnabled,
                    streak.ConsecutiveLosses,
                    streak.LastLossAt,
                    now,
                    profile.MaxDrawdownPercent <= 0m || drawdown is not null,
                    weeklyPnl,
                    drawdown));
            if (block is not null)
            {
                handoff = NewsTradeAdapter.Rejected(decision.Signal, block);
            }
        }

        if (handoff.RiskDecision != "Approved" || handoff.Request is null || handoff.Quantity <= 0m)
        {
            check.OrderState = "Rejected";
            check.Reason = handoff.RiskReason;
            _logger.LogInformation("FundingTake {Symbol} rejected. {Reason}", decision.Symbol, handoff.RiskReason);
            return;
        }

        await connector.PrepareSymbolRiskAsync(decision.Symbol, MarginMode.Isolated, (int)Math.Max(1m, Math.Floor(handoff.Leverage)), cancellationToken);

        if (!ClockFresh() && !await SyncClockAsync(market, cancellationToken))
        {
            check.OrderState = "Rejected";
            check.Reason = "The Binance clock could not be read, so the entry second cannot be timed. No order.";
            return;
        }

        if (ServerNow() > FundingTake.EntryAt(fundingAt, options).AddSeconds(-1))
        {
            check.OrderState = "Rejected";
            check.Reason = "Preparing took too long. The entry second has passed. No order.";
            return;
        }

        var ticket = new FundingTicket
        {
            Symbol = decision.Symbol.ToUpperInvariant(),
            Side = side == PositionSide.Short ? "Short" : "Long",
            Phase = FundingTakePhases.Armed,
            Quantity = handoff.Quantity,
            Entry = decision.MarkPrice,
            FundingRate = decision.Rate,
            FundingAt = fundingAt,
            ArmedAt = ServerNow(),
            ClientOrderId = clientId,
            Leverage = handoff.Leverage,
            TickSize = filter.TickSize
        };

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_book.Tickets.Any(item => item.Symbol.Equals(ticket.Symbol, StringComparison.OrdinalIgnoreCase) && (!item.Closed || item.FundingAt == fundingAt))
                || _book.Tickets.Count(item => !item.Closed) >= Math.Max(1, options.MaxOpen))
            {
                check.Reason = "Another Funding Take trade took this slot. No order.";
                return;
            }

            _book.Tickets.Add(ticket);
            await SaveLockedAsync();
        }
        finally
        {
            _gate.Release();
        }

        Launch(ticket);
        check.OrderState = "Armed";
        check.Quantity = ticket.Quantity;
        check.Reason = decision.Reason + " "
            + handoff.Leverage.ToString("0", CultureInfo.InvariantCulture) + "x. Entry at "
            + FundingTake.EntryAt(fundingAt, options).ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " UTC (Binance time).";
        _logger.LogInformation(
            "FundingTake {Symbol} armed: {Side} {Quantity} at {EntryAt:HH:mm:ss.fff}, flip at {FlipAt:HH:mm:ss.fff}. Funding {Rate}.",
            ticket.Symbol,
            ticket.Side,
            ticket.Quantity,
            FundingTake.EntryAt(fundingAt, options),
            FundingTake.FlipAt(fundingAt, options),
            decision.Rate);
    }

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
                            await AdoptEntryAsync(connector, ticket, null, ticket.EntrySentAt ?? ServerNow(), cancellationToken);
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

    /// <summary>Returns false when the ticket is finished (skipped) and the task should stop.</summary>
    private async Task<bool> EnterAsync(
        IServiceProvider services,
        IExchangeConnector connector,
        FundingTicket ticket,
        EventRun run,
        FundingTakeOptions options,
        CancellationToken cancellationToken)
    {
        if (ticket.EntrySent)
        {
            await AdoptEntryAsync(connector, ticket, null, ticket.EntrySentAt ?? ServerNow(), cancellationToken);
            return !ticket.Closed;
        }

        var entryAt = FundingTake.EntryAt(ticket.FundingAt, options);

        // Warms the signed connection, the key read and the request clock, and confirms the coin is still flat.
        await WaitUntilAsync(entryAt.AddSeconds(-2), cancellationToken);
        var (read, existing) = await ReadPositionAsync(connector, ticket.Symbol, 1, cancellationToken);
        if (read && existing is not null)
        {
            await SkipAsync(ticket, "The coin had another open position just before the entry.");
            return false;
        }

        await WaitUntilAsync(entryAt.AddSeconds(-1), cancellationToken);
        var blocked = run.CancelReason;
        if (blocked is null && !(_options.CurrentValue?.Enabled ?? false))
        {
            blocked = "Funding Take was switched off before the entry.";
        }

        if (blocked is null)
        {
            var trading = services.GetRequiredService<IOptions<TradingOptions>>().Value;
            var reconciliation = services.GetRequiredService<ReconciliationState>();
            blocked = LiveEntryGate.Block(EntryFacts(trading, reconciliation));
        }

        if (blocked is not null)
        {
            await SkipAsync(ticket, blocked);
            return false;
        }

        await MutateAsync(() => ticket.EntrySent = true);
        await WaitUntilAsync(entryAt, cancellationToken);
        if (run.CancelReason is { } late)
        {
            await AdoptEntryAsync(connector, ticket, null, ServerNow(), cancellationToken, late);
            return !ticket.Closed;
        }

        var sentAt = ServerNow();
        if (sentAt > FundingTake.LatestEntryAt(ticket.FundingAt, options))
        {
            await AdoptEntryAsync(connector, ticket, null, sentAt, cancellationToken, "The entry second was missed.");
            return !ticket.Closed;
        }

        var sending = SendAsync(
            connector,
            new PlaceOrderRequest(
                ticket.ClientOrderId + FundingTake.EntrySuffix,
                ticket.Symbol,
                FundingTake.IsLong(ticket.Side) ? OrderSide.Buy : OrderSide.Sell,
                OrderType.Market,
                ticket.Quantity,
                null,
                TimeSpan.FromSeconds(5)),
            cancellationToken);
        await MutateAsync(() => ticket.EntrySentAt = sentAt);

        // The connector re-reads fills for seconds after a market order. The flip cannot wait for that, so after
        // this deadline the fill is read from the order lookup or the position instead.
        var deadline = FundingTake.FlipAt(ticket.FundingAt, options).AddSeconds(-2) - ServerNow();
        if (deadline > TimeSpan.Zero)
        {
            await Task.WhenAny(sending, Task.Delay(deadline, cancellationToken));
        }

        var order = sending.IsCompletedSuccessfully ? sending.Result : null;
        await AdoptEntryAsync(connector, ticket, order, sentAt, cancellationToken);
        return !ticket.Closed;
    }

    /// <summary>
    /// Settles what the entry order did. The order result is used when it came back; otherwise Binance is asked by
    /// client id and then by position, so a sent order is never forgotten.
    /// </summary>
    private async Task AdoptEntryAsync(
        IExchangeConnector connector,
        FundingTicket ticket,
        ExchangeOrder? order,
        DateTimeOffset sentAt,
        CancellationToken cancellationToken,
        string? notSentReason = null)
    {
        if (order is null || order.FilledQuantity <= 0m)
        {
            var lookup = await LookupAsync(connector, ticket.ClientOrderId + FundingTake.EntrySuffix, ticket.Symbol, cancellationToken);
            if (lookup?.Order is { FilledQuantity: > 0m } found)
            {
                order = found;
            }
        }

        var fullyFilled = order is not null && order.FilledQuantity >= ticket.Quantity && ticket.Quantity > 0m;
        var (read, position) = fullyFilled
            ? (false, null)
            : await ReadPositionAsync(connector, ticket.Symbol, 3, cancellationToken);
        var filled = order?.FilledQuantity ?? 0m;
        if (filled <= 0m && read && position is not null && position.Side == (FundingTake.IsLong(ticket.Side) ? PositionSide.Long : PositionSide.Short))
        {
            filled = position.Quantity;
        }

        if (filled <= 0m)
        {
            if (!read)
            {
                _logger.LogWarning("FundingTake {Symbol} entry state is unknown (no order result, positions unreadable). The next scan checks again.", ticket.Symbol);
                return;
            }

            await SkipAsync(ticket, notSentReason ?? "The entry order was not filled.");
            return;
        }

        var price = order?.AverageFillPrice is > 0m ? order.AverageFillPrice.Value : position?.EntryPrice ?? 0m;
        var quantity = read && position is not null ? position.Quantity : filled;
        var filledAt = order?.ExchangeTimestamp ?? sentAt;
        await MutateAsync(() =>
        {
            ticket.Phase = FundingTakePhases.Receive;
            ticket.Quantity = quantity;
            if (price > 0m)
            {
                ticket.Entry = price;
            }

            ticket.EnteredAt = filledAt;
            ticket.FundingMissed = filledAt >= ticket.FundingAt;
        });
        _logger.LogInformation(
            "FundingTake {Symbol} {Side} {Quantity} filled at {Price}. Sent {Sent:+0.000;-0.000}s, filled {Filled:+0.000;-0.000}s from settlement.",
            ticket.Symbol,
            ticket.Side,
            quantity,
            price,
            (sentAt - ticket.FundingAt).TotalSeconds,
            (filledAt - ticket.FundingAt).TotalSeconds);
    }

    private async Task FlipAsync(IExchangeConnector connector, FundingTicket ticket, FundingTakeOptions options, CancellationToken cancellationToken)
    {
        var receive = FundingTake.IsLong(ticket.Side) ? PositionSide.Long : PositionSide.Short;
        ExchangeOrder? order = null;
        if (!ticket.FlipSent)
        {
            var flipAt = FundingTake.FlipAt(ticket.FundingAt, options);
            await WaitUntilAsync(flipAt.AddSeconds(-1.5), cancellationToken);
            var (read, position) = await ReadPositionAsync(connector, ticket.Symbol, 1, cancellationToken);
            if (read && position is null)
            {
                await MarkClosedAsync(ticket, "The position was already closed before the flip (stop, liquidation or manual close).");
                return;
            }

            if (read && position!.Side != receive)
            {
                await CloseAsync(connector, ticket, "The position was on the wrong side before the flip, so it was closed.", cancellationToken);
                return;
            }

            if (read && position!.Quantity != ticket.Quantity)
            {
                var actual = position.Quantity;
                await MutateAsync(() => ticket.Quantity = actual);
            }

            await MutateAsync(() => ticket.FlipSent = true);
            await WaitUntilAsync(flipAt, cancellationToken);
            var sentAt = ServerNow();
            if (sentAt > FundingTake.LatestFlipAt(ticket.FundingAt, options))
            {
                await CloseAsync(connector, ticket, "The flip second was missed, so the position was closed at the market.", cancellationToken);
                return;
            }

            var sending = SendAsync(
                connector,
                new PlaceOrderRequest(
                    ticket.ClientOrderId + FundingTake.FlipSuffix,
                    ticket.Symbol,
                    receive == PositionSide.Long ? OrderSide.Sell : OrderSide.Buy,
                    OrderType.Market,
                    ticket.Quantity * 2m,
                    null,
                    TimeSpan.FromSeconds(5)),
                cancellationToken);
            await MutateAsync(() => ticket.FlipSentAt = sentAt);
            await Task.WhenAny(sending, Task.Delay(TimeSpan.FromSeconds(3), cancellationToken));
            order = sending.IsCompletedSuccessfully ? sending.Result : null;
            _logger.LogInformation(
                "FundingTake {Symbol} flip sent {Sent:+0.000;-0.000}s from settlement. Filled {Filled} of {Quantity}.",
                ticket.Symbol,
                (sentAt - ticket.FundingAt).TotalSeconds,
                order?.FilledQuantity,
                ticket.Quantity * 2m);
        }

        await SettleFlipAsync(connector, ticket, order, options, cancellationToken);
    }

    /// <summary>The position on Binance decides what the flip did; the order result is only a fallback.</summary>
    private async Task SettleFlipAsync(
        IExchangeConnector connector,
        FundingTicket ticket,
        ExchangeOrder? order,
        FundingTakeOptions options,
        CancellationToken cancellationToken)
    {
        var receive = FundingTake.IsLong(ticket.Side) ? PositionSide.Long : PositionSide.Short;
        var (read, position) = await ReadPositionAsync(connector, ticket.Symbol, 5, cancellationToken);
        if (!read)
        {
            if (order is null)
            {
                order = (await LookupAsync(connector, ticket.ClientOrderId + FundingTake.FlipSuffix, ticket.Symbol, cancellationToken))?.Order;
            }

            if (order is null)
            {
                _logger.LogWarning("FundingTake {Symbol} flip result is unknown. Checking again.", ticket.Symbol);
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                return;
            }

            var (receiveLeft, oppositeOpen) = FundingTake.AfterFlip(ticket.Quantity, order.FilledQuantity);
            position = receiveLeft > 0m
                ? new ExchangePosition(ticket.Symbol, receive, receiveLeft, ticket.Entry, 0m)
                : oppositeOpen > 0m
                    ? new ExchangePosition(ticket.Symbol, receive == PositionSide.Long ? PositionSide.Short : PositionSide.Long, oppositeOpen, order.AverageFillPrice ?? 0m, 0m)
                    : null;
        }

        if (position is null)
        {
            await MarkClosedAsync(ticket, "The flip only closed the funding side; no opposite side opened.");
            return;
        }

        if (position.Side == receive)
        {
            await CloseAsync(connector, ticket, "The flip did not fill, so the funding side was closed at the market.", cancellationToken);
            return;
        }

        var entry = position.EntryPrice > 0m ? position.EntryPrice : order?.AverageFillPrice ?? 0m;
        var openedAt = order?.ExchangeTimestamp ?? ticket.FlipSentAt ?? ServerNow();
        await MutateAsync(() =>
        {
            ticket.Phase = FundingTakePhases.Opposite;
            ticket.OppositeQuantity = position.Quantity;
            ticket.OppositeEntry = entry;
            ticket.OppositeOpenedAt = openedAt;
        });
        _logger.LogInformation(
            "FundingTake {Symbol} flipped to {Side} {Quantity} at {Entry}, {At:+0.000;-0.000}s from settlement.",
            ticket.Symbol,
            position.Side,
            position.Quantity,
            entry,
            (openedAt - ticket.FundingAt).TotalSeconds);
        await PlaceStopAsync(connector, ticket, options, cancellationToken);
    }

    private async Task PlaceStopAsync(IExchangeConnector connector, FundingTicket ticket, FundingTakeOptions options, CancellationToken cancellationToken)
    {
        var opposite = FundingTake.Opposite(Signal(ticket.Side));
        if (ticket.OppositeEntry <= 0m)
        {
            _logger.LogWarning("FundingTake {Symbol} has no opposite entry price, so no stop was placed. The hold timer still closes it.", ticket.Symbol);
            return;
        }

        var stop = FundingTake.StopPrice(opposite, ticket.OppositeEntry, options.ShortStopPercent, ticket.TickSize);
        string? error;
        try
        {
            var result = await connector.PlaceClosePositionStopsAsync(
                ticket.Symbol,
                FundingTake.IsLong(opposite) ? OrderSide.Sell : OrderSide.Buy,
                stop,
                0m,
                ticket.ClientOrderId + FundingTake.StopSuffix,
                ticket.ClientOrderId + FundingTake.TakeSuffix,
                cancellationToken,
                placeTake: false,
                lastPriceTrigger: true);
            error = result.HasWorkingStop ? null : result.StopError ?? "Stop was not accepted.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = ex.Message;
        }

        await MutateAsync(() =>
        {
            ticket.StopPrice = stop;
            ticket.StopPlaced = error is null;
        });
        if (error is null)
        {
            return;
        }

        if (ProtectiveOrderMath.IsImmediateTrigger(error))
        {
            await CloseAsync(connector, ticket, "The price was already past the " + options.ShortStopPercent.ToString("0.##", CultureInfo.InvariantCulture) + "% stop. Closed at the market.", cancellationToken);
            return;
        }

        _logger.LogWarning("FundingTake {Symbol} stop was not accepted ({Error}). The worker watches the last price every second instead.", ticket.Symbol, error);
    }

    private async Task HoldAsync(
        IExchangeConnector connector,
        IPublicMarketDataClient market,
        FundingTicket ticket,
        FundingTakeOptions options,
        CancellationToken cancellationToken)
    {
        if (!ticket.StopPlaced)
        {
            await PlaceStopAsync(connector, ticket, options, cancellationToken);
            if (ticket.Closed)
            {
                return;
            }
        }

        var opposite = FundingTake.Opposite(Signal(ticket.Side));
        var exitAt = FundingTake.OppositeExitAt(ticket.OppositeOpenedAt ?? ServerNow(), options);

        // The stop on Binance protects the position, so nothing is asked until the hold ends.
        // The close step then finds out whether the stop already closed it.
        if (ticket.StopPlaced)
        {
            await WaitUntilAsync(exitAt, cancellationToken);
            return;
        }

        while (true)
        {
            var left = exitAt - ServerNow();
            if (left <= TimeSpan.Zero)
            {
                return;
            }

            var pause = TimeSpan.FromSeconds(1);
            await WaitUntilAsync(ServerNow() + (left < pause ? left : pause), cancellationToken);
            if (ServerNow() >= exitAt)
            {
                return;
            }

            decimal price;
            try
            {
                price = await market.GetLastPriceAsync(ticket.Symbol, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "FundingTake {Symbol} last price was not read.", ticket.Symbol);
                continue;
            }

            if (FundingTake.StopHit(opposite, ticket.OppositeEntry, price, options.ShortStopPercent))
            {
                await CloseAsync(connector, ticket, "The " + options.ShortStopPercent.ToString("0.##", CultureInfo.InvariantCulture) + "% stop was hit (watched by the worker). Closed at the market.", cancellationToken);
                return;
            }
        }
    }

    /// <summary>
    /// Closes whatever position this coin holds with reduce-only market orders. The coin was flat when the ticket was
    /// prepared, so any position on it belongs to this ticket. Returns false when Binance could not confirm it is flat.
    /// </summary>
    private async Task<bool> CloseAsync(IExchangeConnector connector, FundingTicket ticket, string reason, CancellationToken cancellationToken)
    {
        await CancelOrdersAsync(connector, ticket.Symbol, cancellationToken);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var (read, position) = await ReadPositionAsync(connector, ticket.Symbol, 3, cancellationToken);
            if (!read)
            {
                continue;
            }

            if (position is null)
            {
                var stoppedOut = attempt == 0 && ticket.Phase == FundingTakePhases.Opposite && ticket.StopPlaced;
                await MarkClosedAsync(ticket, stoppedOut ? "The stop closed it on Binance before the hold ended." : reason);
                return true;
            }

            if (attempt == 3)
            {
                break;
            }

            var count = 0;
            await MutateAsync(() => count = ++ticket.CloseAttempts);
            var clientId = ticket.ClientOrderId + FundingTake.CloseSuffix
                + (count > 1 ? count.ToString(CultureInfo.InvariantCulture) : string.Empty);
            var order = await SendAsync(
                connector,
                new PlaceOrderRequest(
                    clientId,
                    ticket.Symbol,
                    position.Side == PositionSide.Long ? OrderSide.Sell : OrderSide.Buy,
                    OrderType.Market,
                    position.Quantity,
                    null,
                    TimeSpan.FromSeconds(5),
                    ReduceOnly: true),
                cancellationToken);
            _logger.LogInformation(
                "FundingTake {Symbol} close {Side} {Quantity}: filled {Filled}.",
                ticket.Symbol,
                position.Side,
                position.Quantity,
                order?.FilledQuantity);
            await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);
        }

        _logger.LogError("FundingTake {Symbol} could not be confirmed flat. The next scan tries again.", ticket.Symbol);
        return false;
    }

    private async Task CancelOrdersAsync(IExchangeConnector connector, string symbol, CancellationToken cancellationToken)
    {
        try
        {
            await connector.CancelAllOrdersAsync(symbol, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "FundingTake {Symbol} open orders were not all cancelled.", symbol);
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

    private async Task MutateAsync(Action change)
    {
        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            change();
            await SaveLockedAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private Task SaveLockedAsync() => SaveAsync(StatePath(_root), _book);

    /// <summary>
    /// Realized PnL of every fill on the coin while the ticket was open (both sides), plus the funding payment
    /// when the receiving side was filled before settlement.
    /// </summary>
    private async Task RememberPnlAsync(IExchangeConnector connector, CancellationToken cancellationToken)
    {
        var serverNow = ServerNow();
        List<FundingTicket> pending;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            pending = _book.Tickets
                .Where(ticket => ticket.Closed
                                 && ticket.RealizedPnl is null
                                 && ticket.EnteredAt is not null
                                 && ticket.ClosedAt is { } closed
                                 && serverNow - closed > TimeSpan.FromSeconds(10)
                                 && serverNow - closed < TimeSpan.FromMinutes(30)
                                 && (!_pnlTriedAt.TryGetValue(Key(ticket), out var tried) || serverNow - tried >= TimeSpan.FromMinutes(1)))
                .ToList();
            foreach (var ticket in pending)
            {
                _pnlTriedAt[Key(ticket)] = serverNow;
            }
        }
        finally
        {
            _gate.Release();
        }

        foreach (var symbol in pending.Select(ticket => ticket.Symbol).Distinct(StringComparer.OrdinalIgnoreCase).Take(4))
        {
            IReadOnlyList<ExchangeFillPnl>? fills;
            try
            {
                fills = await connector.RecentFillPnlAsync(symbol, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "FundingTake {Symbol} fills were not read.", symbol);
                continue;
            }

            if (fills is null)
            {
                continue;
            }

            foreach (var ticket in pending.Where(item => item.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase)))
            {
                var from = ticket.EnteredAt!.Value.AddSeconds(-2);
                var to = ticket.ClosedAt!.Value.AddSeconds(30);
                var window = fills.Where(fill => fill.Time >= from && fill.Time <= to).ToList();
                if (!window.Any(fill => fill.RealizedPnl != 0m))
                {
                    continue;
                }

                var realized = window.Sum(fill => fill.RealizedPnl);
                var paid = !ticket.FundingMissed && ticket.EnteredAt < ticket.FundingAt && ticket.ClosedAt > ticket.FundingAt;
                var funding = paid ? FundingTake.FundingCash(Signal(ticket.Side), ticket.FundingRate, ticket.Quantity, ticket.Entry) : 0m;
                await MutateAsync(() => ticket.RealizedPnl = realized + funding);
            }
        }
    }

    private async Task PublishAsync(
        LiveAccountSnapshot account,
        List<FundingTakeCheckRow> fresh,
        bool enabled,
        CancellationToken cancellationToken)
    {
        var serverNow = ServerNow();
        var options = _options.CurrentValue ?? new FundingTakeOptions();
        List<FundingTakePositionRow> rows;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            // A prepared coin that never got its entry is not a trade. Its reason goes to the checks, not to the history.
            rows = _book.Tickets
                .Where(ticket => !(ticket.Closed && ticket.EnteredAt is null))
                .Select(ticket => Row(ticket, account, options, serverNow))
                .ToList();
            fresh.AddRange(_book.Tickets
                .Where(ticket => ticket.Closed && ticket.EnteredAt is null && ticket.ClosedAt is { } at && serverNow - at < TimeSpan.FromMinutes(10))
                .Select(ticket => new FundingTakeCheckRow
                {
                    At = ticket.ClosedAt!.Value,
                    Coin = ticket.Symbol,
                    Signal = Signal(ticket.Side),
                    OrderState = "Rejected",
                    Reason = ticket.CloseReason ?? "Not entered.",
                    FundingRate = ticket.FundingRate,
                    FundingAt = ticket.FundingAt
                }));
        }
        finally
        {
            _gate.Release();
        }

        var previous = FundingTakeDeskStore.Read(_root);
        var desk = new FundingTakeDeskFile
        {
            Enabled = enabled,
            LastScanUtc = DateTimeOffset.UtcNow,
            Positions = rows
                .OrderByDescending(row => row.Open)
                .ThenByDescending(row => row.OpenedAt)
                .ToList(),
            Decisions = FundingTakeDeskStore.Merge(fresh, previous.Decisions)
        };
        await FundingTakeDeskStore.WriteAsync(_root, desk, cancellationToken);
    }

    private static FundingTakePositionRow Row(FundingTicket ticket, LiveAccountSnapshot account, FundingTakeOptions options, DateTimeOffset serverNow)
    {
        var onOpposite = ticket.Phase == FundingTakePhases.Opposite;
        var signal = onOpposite ? FundingTake.Opposite(Signal(ticket.Side)) : Signal(ticket.Side);
        var side = FundingTake.IsLong(signal) ? "Long" : "Short";
        var live = ticket.Closed || ticket.Phase == FundingTakePhases.Armed
            ? null
            : account.OpenPositions.FirstOrDefault(position =>
                position.Symbol.Equals(ticket.Symbol, StringComparison.OrdinalIgnoreCase) && position.Side == side && position.Quantity > 0m);
        var paid = !ticket.FundingMissed && ticket.EnteredAt is { } entered && entered < ticket.FundingAt && serverNow >= ticket.FundingAt;
        var fundingCash = paid ? FundingTake.FundingCash(Signal(ticket.Side), ticket.FundingRate, ticket.Quantity, ticket.Entry) : 0m;
        decimal? openPnl = live is null ? null : live.UnrealizedPnL + fundingCash;
        var stage = ticket.Phase switch
        {
            FundingTakePhases.Armed => "Prepared. Enters at " + FundingTake.EntryAt(ticket.FundingAt, options).ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            FundingTakePhases.Opposite => "Opposite side. Closes at "
                + FundingTake.OppositeExitAt(ticket.OppositeOpenedAt ?? serverNow, options).ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                + (ticket.StopPrice > 0m ? ", stop " + ticket.StopPrice.ToString("0.########", CultureInfo.InvariantCulture) : string.Empty),
            FundingTakePhases.Closed => "Closed",
            _ => ticket.Closed ? "Closed" : "Collecting funding. Flips at " + FundingTake.FlipAt(ticket.FundingAt, options).ToString("HH:mm:ss", CultureInfo.InvariantCulture)
        };

        return new FundingTakePositionRow
        {
            Coin = ticket.Symbol,
            Side = side,
            Entry = onOpposite ? ticket.OppositeEntry : ticket.Phase == FundingTakePhases.Armed ? 0m : ticket.Entry,
            Mark = live?.MarkPrice,
            FundingRate = ticket.FundingRate,
            FundingAt = ticket.FundingAt,
            OpenedAt = ticket.EnteredAt ?? ticket.ArmedAt ?? ticket.FundingAt,
            Open = !ticket.Closed,
            CloseReason = ticket.CloseReason,
            Quantity = onOpposite ? ticket.OppositeQuantity : ticket.Quantity,
            Pnl = ticket.Closed ? ticket.RealizedPnl : openPnl,
            PnlKnown = ticket.Closed ? ticket.RealizedPnl is not null : live is not null,
            Stage = stage
        };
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

    private static async Task<IExchangeConnector?> ConnectorAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var admin = await services.GetRequiredService<ITradingStore>().GetFirstAdminAsync(cancellationToken);
        var account = await services.GetRequiredService<IExchangeCredentialStore>().GetLiveAccountAsync(admin.Id, cancellationToken);
        return account is null
            ? null
            : services.GetRequiredService<IExchangeConnectorFactory>().Create(TradingMode.Live, account.Id);
    }

    private static async Task<LiveAccountSnapshot> FreshAccountAsync(IServiceProvider services, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var cache = services.GetRequiredService<ILiveAccountCache>();
        if (cache.Current.UpdatedAt is not { } at || now - at >= TimeSpan.FromSeconds(15))
        {
            await services.GetRequiredService<IExchangeAccountService>().GetStatusAsync(Guid.Empty, cancellationToken);
        }

        return cache.Current;
    }

    private static async Task<FundingBook> LoadAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return File.Exists(path + ".bak") ? await ReadBookAsync(path + ".bak", cancellationToken) : new FundingBook();
        }

        try
        {
            return await ReadBookAsync(path, cancellationToken);
        }
        catch (JsonException) when (File.Exists(path + ".bak"))
        {
            return await ReadBookAsync(path + ".bak", cancellationToken);
        }
    }

    private static async Task<FundingBook> ReadBookAsync(string path, CancellationToken cancellationToken)
    {
        var book = JsonSerializer.Deserialize<FundingBook>(await File.ReadAllTextAsync(path, cancellationToken)) ?? new FundingBook();
        foreach (var ticket in book.Tickets)
        {
            if (ticket.Closed)
            {
                ticket.Phase = FundingTakePhases.Closed;
            }
            else if (string.IsNullOrWhiteSpace(ticket.Phase))
            {
                // Tickets from the hold-through-settlement version: the position is open on the funding side.
                ticket.Phase = FundingTakePhases.Receive;
                ticket.EntrySent = true;
                ticket.FlipSent = true;
            }
        }

        return book;
    }

    private static async Task SaveAsync(string path, FundingBook book)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(book, Json), CancellationToken.None);
        if (File.Exists(path))
        {
            File.Replace(temp, path, path + ".bak", ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(temp, path);
        }
    }

    private static string StatePath(string root) =>
        Path.Combine(root, "artifacts", "data", "funding-take", "state.json");

    private static string FindRepo(string start)
    {
        var dir = new DirectoryInfo(start);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "TradingPlatform.Api", "data", "futures-universe.json")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return start;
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

    private sealed class EventRun
    {
        private volatile string? _cancelReason;

        public Task Task { get; set; } = Task.CompletedTask;

        /// <summary>Set by the scan before the entry second. Ignored once the entry order is out.</summary>
        public string? CancelReason => _cancelReason;

        public void Cancel(string reason) => _cancelReason ??= reason;
    }

    private sealed class FundingBook
    {
        public List<FundingTicket> Tickets { get; set; } = [];
    }

    private sealed class FundingTicket
    {
        public string Symbol { get; set; } = string.Empty;

        /// <summary>The side that receives funding (Long or Short). The opposite side is derived from it.</summary>
        public string Side { get; set; } = "Long";
        public string Phase { get; set; } = string.Empty;
        public decimal Entry { get; set; }
        public decimal Quantity { get; set; }
        public decimal FundingRate { get; set; }
        public DateTimeOffset FundingAt { get; set; }
        public DateTimeOffset? ArmedAt { get; set; }
        public DateTimeOffset? EnteredAt { get; set; }
        public DateTimeOffset? EntrySentAt { get; set; }
        public bool EntrySent { get; set; }
        public bool FundingMissed { get; set; }
        public bool FlipSent { get; set; }
        public DateTimeOffset? FlipSentAt { get; set; }
        public decimal OppositeEntry { get; set; }
        public decimal OppositeQuantity { get; set; }
        public DateTimeOffset? OppositeOpenedAt { get; set; }
        public string ClientOrderId { get; set; } = string.Empty;
        public decimal TickSize { get; set; }
        public decimal StopPrice { get; set; }
        public decimal Leverage { get; set; }
        public bool StopPlaced { get; set; }
        public int CloseAttempts { get; set; }
        public decimal? RealizedPnl { get; set; }
        public bool Closed { get; set; }
        public DateTimeOffset? ClosedAt { get; set; }
        public string? CloseReason { get; set; }
    }
}
