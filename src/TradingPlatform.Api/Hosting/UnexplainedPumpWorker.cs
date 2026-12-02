using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Abstractions.MarketData;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Market;
using TradingPlatform.Domain.Positions;
using TradingPlatform.Domain.Risk;
using TradingPlatform.Domain.Trading;
using TradingPlatform.News;
using TradingPlatform.Risk;
using TradingPlatform.Trading;

namespace TradingPlatform.Api.Hosting;

/// <summary>
/// Scans USD-M perps for a 150% rise in the last 24 hours. Coins listed under 14 days ago are skipped. The headline batch goes to the model once.
/// No real cause, and price 30% to 60% off that high, is a short. The short follows the low, closes when the drop turns up,
/// and is closed after 48 hours either way. After a win the coin waits until that rise falls back under the pump line;
/// after a loss it may be shorted again in the same pump. A stop in the first 15 minutes, with no move in favor, leaves the high open for one more short.
/// </summary>
public sealed class UnexplainedPumpWorker : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>
    /// An account read that began before a margin top-up can finish after it and still show the old liquidation price.
    /// Reads inside this window are not trusted for another top-up.
    /// </summary>
    private static readonly TimeSpan MarginSettle = TimeSpan.FromSeconds(60);
    private readonly IServiceScopeFactory _scopes;
    private readonly IHttpClientFactory _http;
    private readonly IHostEnvironment _environment;
    private readonly IOptionsMonitor<NewsOptions> _options;
    private readonly INewsLanguageModel _model;
    private readonly ILogger<UnexplainedPumpWorker> _logger;
    private readonly Dictionary<string, (DateTimeOffset At, PumpNewsBundle Bundle)> _bundles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>First futures bar per coin. <see cref="DateTimeOffset.MinValue"/> means older than the window of <c>Days</c> it was read with.</summary>
    private readonly Dictionary<string, (DateTimeOffset At, int Days)> _listedAt = new(StringComparer.OrdinalIgnoreCase);
    private int _modelCallsThisCycle;

    public UnexplainedPumpWorker(
        IServiceScopeFactory scopes,
        IHttpClientFactory http,
        IHostEnvironment environment,
        IOptionsMonitor<NewsOptions> options,
        INewsLanguageModel model,
        ILogger<UnexplainedPumpWorker> logger)
    {
        _scopes = scopes;
        _http = http;
        _environment = environment;
        _options = options;
        _model = model;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var pump = _options.CurrentValue.UnexplainedPump ?? new UnexplainedPumpOptions();
            if (!pump.Enabled)
            {
                // No new shorts, but a short that is already open keeps its stop, follow and hold limit.
                var stillOpen = false;
                try
                {
                    stillOpen = await GuardOpenShortsAsync(pump, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Unexplained-pump exit check failed while new shorts are off.");
                    stillOpen = true;
                }

                await Delay(stillOpen ? TimeSpan.FromSeconds(15) : TimeSpan.FromMinutes(1), stoppingToken);
                continue;
            }

            var open = false;
            try
            {
                open = await CycleAsync(pump, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Unexplained-pump cycle failed. Open shorts were not changed by the failed cycle.");

                // The 15-second guard still runs; it returns at once when no short is open.
                open = true;
            }

            var wait = TimeSpan.FromMinutes(Math.Max(1, pump.PollMinutes));
            if (!open)
            {
                await Delay(wait, stoppingToken);
                continue;
            }

            var guardUntil = DateTimeOffset.UtcNow + wait;
            while (open && DateTimeOffset.UtcNow < guardUntil && !stoppingToken.IsCancellationRequested)
            {
                await Delay(TimeSpan.FromSeconds(15), stoppingToken);
                if (stoppingToken.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    open = await GuardOpenShortsAsync(pump, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Unexplained-pump exit check failed. The open short was left as it is.");
                }
            }
        }
    }

    private async Task<bool> CycleAsync(UnexplainedPumpOptions pump, CancellationToken cancellationToken)
    {
        using var scope = _scopes.CreateScope();
        var scanner = scope.ServiceProvider.GetRequiredService<IMarketScanner>();
        var market = scope.ServiceProvider.GetRequiredService<IPublicMarketDataClient>();
        var root = FindRepo(_environment.ContentRootPath);
        var book = await LoadAsync(StatePath(root), cancellationToken);
        book.Asks ??= [];
        _modelCallsThisCycle = 0;
        var now = DateTimeOffset.UtcNow;
        var trading = scope.ServiceProvider.GetRequiredService<IOptions<TradingOptions>>().Value;
        var liveEntries = trading.VenueKind == TradingVenueKind.Live && trading.EntriesEnabled;
        IExchangeConnector? connector = null;
        LiveAccountSnapshot account = scope.ServiceProvider.GetRequiredService<ILiveAccountCache>().Current;

        // Open shorts are managed whenever the venue is live. Turning entries off stops new orders, not exits.
        if (trading.VenueKind == TradingVenueKind.Live)
        {
            connector = await ConnectorAsync(scope.ServiceProvider, cancellationToken);
            if (connector is not null)
            {
                account = await FreshAccountAsync(scope.ServiceProvider, now, cancellationToken);
                await ManageExitsAsync(connector, account, book, pump, now, cancellationToken);
                await RememberPnlAsync(connector, book, now, cancellationToken);
                await SaveAsync(StatePath(root), book, cancellationToken);
            }
        }

        // After the exits, so a market scan that fails does not leave an open short unmanaged.
        var rows = await scanner.ScanAsync(cancellationToken);
        var candidates = rows
            .Where(row => row.QuoteVolume24h >= pump.MinQuoteVolume && row.LastPrice > 0m && row.High24h > 0m)
            .Select(row => (Row: row, Rise: UnexplainedPumpShort.TryOneDayRise(row.High24h, row.LastPrice, row.PriceChangePercent, out var rise) ? rise : 0m))
            .Where(item => item.Rise >= pump.MinRise)
            .OrderByDescending(item => item.Rise)
            .Take(20)
            .Select(item => item.Row)
            .ToList();
        foreach (var symbol in NoteCooling(book, rows, pump.MinRise))
        {
            _logger.LogInformation("UnexplainedPump {Symbol} rise fell back under the pump line. A new pump can be shorted.", symbol);
        }

        var seen = new HashSet<string>(candidates.Select(row => row.Contract.Symbol), StringComparer.OrdinalIgnoreCase);
        var retrying = book.Tickets
            .Where(ticket => ticket.Closed && ticket.WickRetry)
            .Select(ticket => ticket.Symbol)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (retrying.Contains(row.Contract.Symbol) && seen.Add(row.Contract.Symbol))
            {
                candidates.Add(row);
            }
        }

        var checks = new List<UnexplainedPumpCheckRow>();
        if (candidates.Count == 0)
        {
            _logger.LogInformation("Unexplained-pump scan found no coin up enough to check. No order.");
            await SaveAsync(StatePath(root), book, cancellationToken);
            await PublishAsync(root, book, account, checks, pump.Enabled, now, cancellationToken);
            return book.Tickets.Any(ticket => !ticket.Closed);
        }

        var store = new FileNewsStore(Path.Combine(root, _options.CurrentValue.StorePath));
        var events = await store.LoadEventsAsync(cancellationToken);
        var http = _http.CreateClient("news");
        http.Timeout = TimeSpan.FromSeconds(20);
        var filters = liveEntries
            ? (await market.GetPaperUniverseAsync(cancellationToken)).ToDictionary(row => row.Symbol, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, RankedUsdtSpotSymbol>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in candidates)
        {
            try
            {
                await ConsiderAsync(row, market, http, events, book, checks, pump, filters, trading, connector, account, scope.ServiceProvider, now, liveEntries, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Unexplained-pump check failed for {Symbol}. That coin was skipped.", row.Contract.Symbol);
            }
        }

        await SaveAsync(StatePath(root), book, cancellationToken);
        await PublishAsync(root, book, account, checks, pump.Enabled, now, cancellationToken);
        return book.Tickets.Any(ticket => !ticket.Closed);
    }

    private async Task<bool> GuardOpenShortsAsync(UnexplainedPumpOptions pump, CancellationToken cancellationToken)
    {
        using var scope = _scopes.CreateScope();
        var root = FindRepo(_environment.ContentRootPath);
        var book = await LoadAsync(StatePath(root), cancellationToken);
        if (!book.Tickets.Any(ticket => !ticket.Closed))
        {
            return false;
        }

        var trading = scope.ServiceProvider.GetRequiredService<IOptions<TradingOptions>>().Value;
        if (trading.VenueKind != TradingVenueKind.Live)
        {
            return false;
        }

        var connector = await ConnectorAsync(scope.ServiceProvider, cancellationToken);
        if (connector is null)
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        var account = await FreshAccountAsync(scope.ServiceProvider, now, cancellationToken);
        await ManageExitsAsync(connector, account, book, pump, now, cancellationToken);
        await RememberPnlAsync(connector, book, now, cancellationToken);
        await SaveAsync(StatePath(root), book, cancellationToken);
        await PublishAsync(root, book, account, [], pump.Enabled, now, cancellationToken);
        return book.Tickets.Any(ticket => !ticket.Closed);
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

    /// <summary>
    /// The coin's first hourly bar when it is newer than <paramref name="minListedDays"/> plus a day, otherwise
    /// <see cref="DateTimeOffset.MinValue"/>. Null when Binance returned nothing, and that is asked again next cycle.
    /// A first bar does not move, so a read answer is kept.
    /// </summary>
    private async Task<DateTimeOffset?> ListedAtAsync(
        IPublicMarketDataClient market,
        string symbol,
        int minListedDays,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (minListedDays <= 0)
        {
            return DateTimeOffset.MinValue;
        }

        if (_listedAt.TryGetValue(symbol, out var known) && (known.Days >= minListedDays || known.At != DateTimeOffset.MinValue))
        {
            return known.At;
        }

        var start = now.AddDays(-(minListedDays + 1));
        IReadOnlyList<MarketCandle> bars;
        try
        {
            // Ending a few hours back keeps this a one-off read instead of a live kline subscription. A coin listed
            // since then returns nothing and waits like any unreadable one.
            bars = await market.GetClosedKlinesRangeAsync(symbol, Timeframe.OneHour, start, now.AddHours(-3), (minListedDays + 2) * 24, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "UnexplainedPump {Symbol} listing date could not be read.", symbol);
            return null;
        }

        if (bars.Count == 0)
        {
            return null;
        }

        var first = bars.Min(bar => bar.OpenTime);
        var listedAt = first <= start.AddHours(1) ? DateTimeOffset.MinValue : first;
        _listedAt[symbol] = (listedAt, minListedDays);
        return listedAt;
    }

    private async Task ConsiderAsync(
        MarketScanRow row,
        IPublicMarketDataClient market,
        HttpClient http,
        IReadOnlyList<NewsEvent> events,
        PumpBook book,
        List<UnexplainedPumpCheckRow> checks,
        UnexplainedPumpOptions pump,
        IReadOnlyDictionary<string, RankedUsdtSpotSymbol> filters,
        TradingOptions trading,
        IExchangeConnector? connector,
        LiveAccountSnapshot account,
        IServiceProvider services,
        DateTimeOffset now,
        bool liveEntries,
        CancellationToken cancellationToken)
    {
        var symbol = row.Contract.Symbol;
        var move = UnexplainedPumpShort.Measure(row.High24h, row.LastPrice, row.PriceChangePercent, pump.MinRise);
        if (move is null)
        {
            return;
        }

        var young = UnexplainedPumpShort.ListingBlock(await ListedAtAsync(market, symbol, pump.MinListedDays, now, cancellationToken), now, pump.MinListedDays);
        if (young is not null)
        {
            checks.Add(new UnexplainedPumpCheckRow
            {
                At = now,
                Coin = symbol,
                Signal = UnexplainedPumpSignals.NoTrade,
                Reason = young,
                Rise = move.Rise,
                DaySpan = move.DaySpan,
                PumpHigh = move.PumpHigh,
                Entry = row.LastPrice
            });
            _logger.LogInformation("UnexplainedPump {Symbol} NO_TRADE {Reason}", symbol, young);
            return;
        }

        var bars = await market.GetClosedKlinesAsync(symbol, Timeframe.FifteenMinutes, 97, cancellationToken);
        var dump = UnexplainedPumpShort.Reversal(move.PumpHigh, row.LastPrice, bars, pump.ReversalDrop, pump.MaxDropFromHigh);
        var news = await NewsAsync(http, symbol, row.Contract.BaseAsset, events, move, book, now, cancellationToken);
        var decision = UnexplainedPumpShort.Decide(symbol, move, dump, news, row.LastPrice, row.QuoteVolume24h, pump);
        var check = new UnexplainedPumpCheckRow
        {
            At = now,
            Coin = symbol,
            Signal = decision.Signal,
            OrderState = "NotSent",
            Reason = decision.Reason,
            Rise = decision.Rise,
            DaySpan = decision.DaySpan,
            PumpHigh = decision.PumpHigh,
            Entry = decision.EntryPrice,
            ValidUntil = UnexplainedPumpShort.ValidUntil(bars, move.PumpHigh, pump.MinRise, now)
        };
        checks.Add(check);
        _logger.LogInformation("UnexplainedPump {Symbol} {Signal} {Reason}", symbol, decision.Signal, decision.Reason);
        if (decision.Signal != UnexplainedPumpSignals.Short)
        {
            return;
        }

        var day = now.UtcDateTime.ToString("yyyy-MM-dd");
        if (!MaySend(book, symbol, decision.PumpHigh, now, out var block))
        {
            check.OrderState = "Filled";
            check.Reason = block;
            return;
        }

        if (!liveEntries || connector is null)
        {
            check.Reason = decision.Reason + " Live entries are off, so no order was sent.";
            _logger.LogInformation("UnexplainedPump {Symbol} short is ready. Live entries are off, so no order was sent.", symbol);
            return;
        }

        if (account.OpenPositions.Any(position => position.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase)))
        {
            check.OrderState = "Filled";
            check.Reason = "This coin already has an open position.";
            _logger.LogInformation("UnexplainedPump {Symbol} already has an open position. No second order.", symbol);
            return;
        }

        decimal fresh;
        try
        {
            fresh = await market.GetLastPriceAsync(symbol, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            check.OrderState = "Rejected";
            check.Reason = "The price could not be read again before the order. No order.";
            _logger.LogWarning(ex, "UnexplainedPump {Symbol} price could not be read again before the order. No order.", symbol);
            return;
        }

        if (!UnexplainedPumpShort.InEntryZone(decision.PumpHigh, fresh, pump.ReversalDrop, pump.MaxDropFromHigh))
        {
            check.OrderState = "Rejected";
            check.Reason = "Price moved to " + fresh.ToString(CultureInfo.InvariantCulture) + ", outside the entry zone, before the order. No order.";
            _logger.LogInformation("UnexplainedPump {Symbol} price moved to {Price}, outside the entry zone. No order.", symbol, fresh);
            return;
        }

        await SubmitAsync(services, connector, account, trading, filters, book, decision with { EntryPrice = fresh }, check, now, day, cancellationToken);
    }

    private static bool MaySend(PumpBook book, string symbol, decimal pumpHigh, DateTimeOffset now, out string block)
    {
        var mine = book.Tickets
            .Where(ticket => ticket.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
            .OrderBy(ticket => ticket.EnteredAt)
            .ToList();
        var open = mine.Any(ticket => !ticket.Closed);
        var latest = mine.LastOrDefault();
        var wick = latest is { Closed: true, WickRetry: true };
        var consumed = wick
            ? mine.LastOrDefault(ticket => ticket.Closed && !ticket.WickRetry)
            : latest is { Closed: true } ? latest : null;
        var lost = consumed?.RealizedPnl is < 0m;
        var reason = UnexplainedPumpShort.ReentryBlock(
            open, pumpHigh, consumed?.PumpHigh, consumed?.Cooled == true, wick, lost, LossReentries(mine));
        block = reason ?? string.Empty;
        return reason is null;
    }

    /// <summary>Shorts taken after a loss in the pump that is still running. Cooling marks them and ends the count.</summary>
    private static int LossReentries(IEnumerable<PumpTicket> mine) =>
        mine.Count(ticket => ticket.LossReentry && !ticket.Cooled && !ticket.WickRetry);

    /// <summary>Marks a closed short. A wick leaves the high open for one retry and does not count as cooled.</summary>
    private static bool Finish(PumpTicket ticket, DateTimeOffset now, string reason)
    {
        ticket.Closed = true;
        ticket.ClosedAt ??= now;
        ticket.CloseReason ??= reason;
        if (!ticket.FollowsWick && UnexplainedPumpShort.WickStop(ticket.Entry, ticket.BestMark, now - ticket.EnteredAt))
        {
            ticket.WickRetry = true;
        }

        return ticket.WickRetry;
    }

    /// <summary>A coin whose last finished short is still hot cools when its 24-hour rise prints under the pump line.</summary>
    private static List<string> NoteCooling(PumpBook book, IReadOnlyList<MarketScanRow> rows, decimal minRise)
    {
        var bySymbol = new Dictionary<string, MarketScanRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            bySymbol.TryAdd(row.Contract.Symbol, row);
        }

        var cooled = new List<string>();
        foreach (var ticket in book.Tickets)
        {
            if (!ticket.Closed || ticket.Cooled || ticket.WickRetry || string.IsNullOrWhiteSpace(ticket.Symbol))
            {
                continue;
            }

            if (!bySymbol.TryGetValue(ticket.Symbol, out var row))
            {
                continue;
            }

            if (!UnexplainedPumpShort.RiseHasEnded(row.High24h, row.LastPrice, row.PriceChangePercent, minRise))
            {
                continue;
            }

            ticket.Cooled = true;
            if (!cooled.Contains(ticket.Symbol, StringComparer.OrdinalIgnoreCase))
            {
                cooled.Add(ticket.Symbol);
            }
        }

        return cooled;
    }

    private static int SameDayOrders(PumpBook book, string symbol, DateTimeOffset now) =>
        book.Tickets.Count(ticket =>
            ticket.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase)
            && ticket.Day == now.UtcDateTime.ToString("yyyy-MM-dd"));

    private async Task SubmitAsync(
        IServiceProvider services,
        IExchangeConnector connector,
        LiveAccountSnapshot account,
        TradingOptions trading,
        IReadOnlyDictionary<string, RankedUsdtSpotSymbol> filters,
        PumpBook book,
        UnexplainedPumpDecision decision,
        UnexplainedPumpCheckRow check,
        DateTimeOffset now,
        string day,
        CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<ITradingStore>();
        var source = await store.GetNewsRiskAsync(cancellationToken);
        var stopPercent = UnexplainedPumpShort.MaxStopPercent;
        if (stopPercent <= 0m)
        {
            check.OrderState = "Rejected";
            check.Reason = "Stop above the high does not fit Isolated margin. No order.";
            _logger.LogInformation("UnexplainedPump {Symbol} stop above the high does not fit Isolated margin. No order.", decision.Symbol);
            return;
        }

        // 10% of equity as margin at 9x, at most 100 USDT. The 50% band above the high still closes the short in software; the exchange stop is the 9x cap.
        var profile = Copy(source, stopPercent, 80m, UnexplainedPumpShort.OrderLeverage);
        profile.RiskPerTradePercent = UnexplainedPumpShort.RiskPerTradePercent;
        profile.MaxPortfolioRiskPercent = UnexplainedPumpShort.MaxPortfolioRiskPercent;
        var (equity, available, equityBlock) = NewsTradeAdapter.LiveEquity(account, now, TimeSpan.FromMinutes(2));
        if (equityBlock is not null)
        {
            check.OrderState = "Rejected";
            check.Reason = equityBlock;
            _logger.LogInformation("UnexplainedPump {Symbol} {Reason}", decision.Symbol, equityBlock);
            return;
        }

        filters.TryGetValue(decision.Symbol, out var filter);
        if (filter is null)
        {
            check.OrderState = "Rejected";
            check.Reason = "No Binance USD-M filters. No order.";
            _logger.LogInformation("UnexplainedPump {Symbol} has no Binance USD-M filters. No order.", decision.Symbol);
            return;
        }

        var openLoss = Math.Min(0m, account.OpenPositions.Sum(position => position.UnrealizedPnL));
        var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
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

        var entryMargin = UnexplainedPumpShort.EntryMargin(equity);
        var exchangeCap = await connector.GetMaxIsolatedLeverageAsync(decision.Symbol, cancellationToken);
        var leverageCeiling = exchangeCap > 0 ? Math.Min(exchangeCap, UnexplainedPumpShort.OrderLeverage) : UnexplainedPumpShort.OrderLeverage;
        var bracket = await connector.GetMaintenanceBracketAsync(
            decision.Symbol, entryMargin * leverageCeiling, cancellationToken);
        var maintenanceRate = bracket?.Rate ?? RiskEngine.DefaultMaintenanceMarginRate;
        var liquidationBuffer = profile.MinimumLiquidationSafetyBufferPercent > 0m ? profile.MinimumLiquidationSafetyBufferPercent : 1m;
        var topUp = UnexplainedPumpShort.TopUpMargin(leverageCeiling, maintenanceRate, bracket?.Amount ?? 0m, liquidationBuffer, entryMargin);
        if (topUp > 0m)
        {
            _logger.LogInformation(
                "UnexplainedPump {Symbol} maintenance margin is {Rate}. {TopUp} USDT is added to the position after the fill so the stop clears liquidation.",
                decision.Symbol,
                maintenanceRate,
                topUp);
        }

        var openPump = book.Tickets.Count(ticket =>
            !ticket.Closed
            && account.OpenPositions.Any(position => position.Symbol.Equals(ticket.Symbol, StringComparison.OrdinalIgnoreCase) && position.Side == "Short"));
        var snapshot = new RiskSnapshot
        {
            Equity = equity,
            AvailableBalance = available,
            Symbol = decision.Symbol,
            Price = decision.EntryPrice,
            Side = PositionSide.Short,
            AccountDailyPnL = dailyPnl,
            AccountWeeklyPnL = weeklyPnl,
            DrawdownPercent = drawdown,
            SymbolAlreadyOpen = false,
            OpenPositionCount = openPump,
            ConsecutiveLosses = streak.ConsecutiveLosses,
            LastLossAt = streak.LastLossAt,
            MarketDataAgeMs = 0,
            Sizing = new RiskSizingHints
            {
                StepSize = filter.StepSize,
                MinQuantity = filter.MinQuantity,
                MinNotional = filter.MinNotional,
                QuantityPrecision = filter.QuantityPrecision,
                MaxMarginUsdt = entryMargin,
                ExchangeMaxLeverage = exchangeCap,
                MaintenanceMarginRate = bracket?.Rate ?? 0m,
                MaintenanceAmount = bracket?.Amount ?? 0m,
                ExtraIsolatedMarginUsdt = topUp,
                TakerFeePercent = await connector.GetTakerFeePercentAsync(decision.Symbol, cancellationToken) ?? RiskEngine.DefaultTakerFeePercent,
                SlippagePercent = RiskEngine.DefaultSlippagePercent
            }
        };
        var risk = services.GetRequiredService<IRiskEngine>();
        var handoff = NewsTradeAdapter.Handoff(
            "SHORT",
            decision.EntryPrice,
            filter.TickSize,
            profile,
            snapshot,
            risk,
            now,
            true,
            true,
            UnexplainedPumpShort.ClientOrderId(decision.Symbol, now, SameDayOrders(book, decision.Symbol, now)));
        if (handoff.RiskDecision == "Approved")
        {
            var block = RiskLiveGuard.Reject(
                TradingMode.Live,
                profile,
                new LiveRiskFacts(
                    equity,
                    0m,
                    openPump,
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
                handoff = NewsTradeAdapter.Rejected("SHORT", block);
            }
        }

        if (handoff.RiskDecision != "Approved" || handoff.Request is null)
        {
            check.OrderState = "Rejected";
            check.Reason = handoff.RiskReason;
            _logger.LogInformation("UnexplainedPump {Symbol} rejected. {Reason}", decision.Symbol, handoff.RiskReason);
            return;
        }

        var reconciliation = services.GetRequiredService<ReconciliationState>();
        var leverage = (int)Math.Max(1m, Math.Floor(handoff.Leverage));
        await connector.PrepareSymbolRiskAsync(decision.Symbol, MarginMode.Isolated, leverage, cancellationToken);

        // Reconciliation runs every few seconds while this cycle reads news, so freshness is judged at send time, not cycle start.
        var entryFacts = new LiveEntryFacts(
            TradingMode.Live,
            trading.EntriesEnabled,
            trading.KillSwitchEnabled,
            reconciliation.IsFresh(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(Math.Max(1, trading.ReconciliationMaxAgeSeconds))),
            reconciliation.BlockReason is not null,
            true,
            true,
            true,
            false);
        var gate = LiveEntryGate.Block(entryFacts);
        if (gate is not null)
        {
            check.OrderState = "Rejected";
            check.Reason = gate;
            _logger.LogWarning("UnexplainedPump {Symbol} order was not sent. {Reason}", decision.Symbol, gate);
            return;
        }

        var fill = await NewsTradeAdapter.SubmitAsync(connector, handoff.Request, entryFacts, cancellationToken);
        if (fill is null || fill.FilledQuantity <= 0m)
        {
            check.OrderState = "Rejected";
            check.Reason = "The order was not filled.";
            _logger.LogWarning("UnexplainedPump {Symbol} order was sent but not filled.", decision.Symbol);
            return;
        }

        var fillPrice = fill.AverageFillPrice is > 0m ? fill.AverageFillPrice.Value : decision.EntryPrice;
        var stopPrice = UnexplainedPumpShort.DisasterStopPrice(fillPrice);
        string? marginNote = null;
        var marginAdded = 0m;
        if (topUp > 0m)
        {
            var added = await connector.AddIsolatedMarginAsync(decision.Symbol, topUp, cancellationToken);
            if (!added)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                added = await connector.AddIsolatedMarginAsync(decision.Symbol, topUp, cancellationToken);
            }
            if (added)
            {
                marginAdded = topUp;
                marginNote = "Added " + topUp.ToString("0.00", CultureInfo.InvariantCulture) + " USDT margin so the stop clears liquidation.";
            }
            else
            {
                var liquidation = UnexplainedPumpShort.ShortLiquidationPercent(
                    handoff.Leverage, maintenanceRate, bracket?.Amount ?? 0m, fill.FilledQuantity * fillPrice);
                var inside = UnexplainedPumpShort.FallbackStopPercent(liquidation, liquidationBuffer);
                if (inside > 0m)
                {
                    stopPrice = UnexplainedPumpShort.StopPrice(fillPrice, inside);
                }

                marginNote = "Extra margin was not accepted. The stop sits "
                    + inside.ToString("0.##", CultureInfo.InvariantCulture) + "% above the fill, inside liquidation.";
                _logger.LogWarning("UnexplainedPump {Symbol} {Note}", decision.Symbol, marginNote);
            }
        }

        try
        {
            var info = await connector.GetSymbolInformationAsync(decision.Symbol, cancellationToken);
            stopPrice = LiveProtectivePrices.RoundToTick(stopPrice, info.TickSize, down: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "UnexplainedPump {Symbol} tick size was not read. The stop uses the raw price.", decision.Symbol);
        }

        var stops = await connector.PlaceClosePositionStopsAsync(
            decision.Symbol,
            OrderSide.Buy,
            stopPrice,
            handoff.TakeProfitPrice,
            handoff.Request.ClientOrderId + "-sl",
            handoff.Request.ClientOrderId + "-tp",
            cancellationToken,
            placeTake: false,
            lastPriceTrigger: true);
        check.OrderState = "Filled";
        if (!stops.HasWorkingStop)
        {
            check.Reason = "Filled. The exchange stop was not accepted (" + stops.StopError + "). The short stays open.";
            _logger.LogWarning(
                "UnexplainedPump {Symbol} exchange stop was not accepted ({Error}). The short stays open.",
                decision.Symbol,
                stops.StopError);
        }
        else if (marginNote is not null)
        {
            check.Reason = decision.Reason + " " + marginNote;
        }

        check.Entry = fillPrice;
        check.Quantity = fill.FilledQuantity;
        check.Stop = stopPrice;
        var prior = book.Tickets
            .Where(ticket => ticket.Symbol.Equals(decision.Symbol, StringComparison.OrdinalIgnoreCase))
            .OrderBy(ticket => ticket.EnteredAt)
            .ToList();
        var followsWick = prior.LastOrDefault() is { Closed: true, WickRetry: true };
        var consumed = followsWick
            ? prior.LastOrDefault(ticket => ticket.Closed && !ticket.WickRetry)
            : prior.LastOrDefault(ticket => ticket.Closed);
        var lossReentry = consumed is not null && UnexplainedPumpShort.LossReentry(
            consumed.Cooled,
            followsWick,
            consumed.RealizedPnl is < 0m,
            LossReentries(prior));
        book.Tickets.Add(new PumpTicket
        {
            Symbol = decision.Symbol,
            Day = day,
            PumpHigh = decision.PumpHigh,
            Entry = fillPrice,
            EnteredAt = now,
            ClientOrderId = handoff.Request.ClientOrderId,
            Quantity = fill.FilledQuantity,
            DisasterStop = stopPrice,
            RestingStop = stops.HasWorkingStop ? stopPrice : 0m,
            StopExposed = !stops.HasWorkingStop,
            FollowsWick = followsWick,
            LossReentry = lossReentry,
            MarginAdded = marginAdded,
            MarginAddedAt = marginAdded > 0m ? DateTimeOffset.UtcNow : null
        });
        _logger.LogInformation(
            "UnexplainedPump {Symbol} short filled at {Entry}. Stop is {Stop}.",
            decision.Symbol,
            fillPrice,
            stopPrice);
        if (lossReentry)
        {
            _logger.LogInformation(
                "UnexplainedPump {Symbol} lost the previous short in this pump, so it is shorted again.",
                decision.Symbol);
        }
    }

    private async Task ManageExitsAsync(
        IExchangeConnector connector,
        LiveAccountSnapshot account,
        PumpBook book,
        UnexplainedPumpOptions pump,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        foreach (var ticket in book.Tickets.Where(item => !item.Closed))
        {
            try
            {
                await ManageExitAsync(connector, account, ticket, pump, now, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "UnexplainedPump {Symbol} exit check failed. The other open shorts are still checked.", ticket.Symbol);
            }
        }
    }

    private async Task ManageExitAsync(
        IExchangeConnector connector,
        LiveAccountSnapshot account,
        PumpTicket ticket,
        UnexplainedPumpOptions pump,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var position = account.OpenPositions.FirstOrDefault(item =>
            item.Symbol.Equals(ticket.Symbol, StringComparison.OrdinalIgnoreCase) && item.Side == "Short" && item.Quantity > 0m);
        if (position is null)
        {
            if (account.FuturesBookFresh && now - ticket.EnteredAt > TimeSpan.FromMinutes(2))
            {
                var trailed = ticket.RestingStop > 0m && ticket.DisasterStop > ticket.RestingStop;
                if (Finish(ticket, now, trailed ? UnexplainedPumpShort.TurnedUp : "The short is no longer open.") && ticket.WickRetry)
                {
                    _logger.LogInformation(
                        "UnexplainedPump {Symbol} stopped before the drop started. That high stays open for one more short.",
                        ticket.Symbol);
                }
            }

            return;
        }

        if (position.MarkPrice > 0m && (ticket.BestMark <= 0m || position.MarkPrice < ticket.BestMark))
        {
            ticket.BestMark = position.MarkPrice;
            ticket.BestMarkAt = now;
        }

        try
        {
            await HoldLiquidationAsync(connector, account, ticket, position, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "UnexplainedPump {Symbol} liquidation check failed. It runs again on the next check.", ticket.Symbol);
        }

        if (UnexplainedPumpShort.PromoteClosedLow(
                ticket.Entry,
                ticket.BestMark,
                ticket.BestMarkAt,
                ticket.TrailMark,
                now,
                pump.FastTrailAfterPercent,
                out var closedLow))
        {
            ticket.TrailMark = closedLow;
        }

        var mark = position.MarkPrice;
        var throughHigh = mark > ticket.PumpHigh * (1m + pump.StopBuffer);
        var expired = now - ticket.EnteredAt >= TimeSpan.FromHours(Math.Max(1, pump.MaxHoldHours));
        var follow = UnexplainedPumpShort.Follow(
            ticket.Entry,
            ticket.TrailMark,
            ticket.DisasterStop,
            pump.TrailPercent,
            pump.TightTrailPercent,
            pump.TightenAfterPercent);
        string? passed = null;
        if (follow.Following && follow.Stop > mark && (ticket.RestingStop <= 0m || follow.Stop < ticket.RestingStop))
        {
            if (await RestFollowStopAsync(connector, ticket, follow.Stop, mark, cancellationToken))
            {
                passed = UnexplainedPumpShort.TurnedUp;
            }
        }
        else if (!follow.Following && ticket.RestingStop <= 0m && ticket.DisasterStop > mark)
        {
            var placed = await PlaceRestingStopAsync(connector, ticket, ticket.DisasterStop, cancellationToken);
            if (placed.HasWorkingStop)
            {
                ticket.RestingStop = ticket.DisasterStop;
                ticket.StopExposed = false;
                _logger.LogInformation("UnexplainedPump {Symbol} exchange stop is back at {Stop}.", ticket.Symbol, ticket.DisasterStop);
            }
            else
            {
                ticket.StopExposed = true;
                if (ProtectiveOrderMath.IsImmediateTrigger(placed.StopError))
                {
                    passed = UnexplainedPumpShort.StopPassed;
                }
            }
        }

        var bounce = passed ?? (UnexplainedPumpShort.TrailOverrun(follow, mark, ticket.RestingStop)
            ? UnexplainedPumpShort.TurnedUp
            : null);
        if (ticket.StopExposed && mark > 0m)
        {
            var guard = follow.Following && follow.Stop > 0m ? follow.Stop : ticket.DisasterStop;
            if (guard > 0m && mark >= guard)
            {
                bounce ??= follow.Following ? UnexplainedPumpShort.TurnedUp : "The exchange stop was missing. Closed on the mark.";
            }
        }

        if (bounce is null && !throughHigh && !expired)
        {
            return;
        }

        if (bounce is not null)
        {
            try
            {
                await connector.CancelAllOrdersAsync(ticket.Symbol, cancellationToken);
                ticket.RestingStop = 0m;
                ticket.StopExposed = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "UnexplainedPump {Symbol} old stop was left up while the drop is closed at the market.", ticket.Symbol);
            }
        }

        ticket.CloseAttempts++;
        var clientId = ticket.ClientOrderId + (bounce is not null ? "-bn" : throughHigh ? "-hi" : "-tm")
            + (ticket.CloseAttempts > 1 ? ticket.CloseAttempts.ToString(CultureInfo.InvariantCulture) : string.Empty);
        var closed = await connector.PlaceOrderAsync(
            new PlaceOrderRequest(clientId, ticket.Symbol, OrderSide.Buy, OrderType.Market, position.Quantity, null, TimeSpan.FromSeconds(5), ReduceOnly: true),
            cancellationToken);
        if (closed.FilledQuantity < position.Quantity)
        {
            _logger.LogWarning(
                "UnexplainedPump {Symbol} close filled {Filled} of {Quantity}. The short stays tracked and is closed again on the next check.",
                ticket.Symbol,
                closed.FilledQuantity,
                position.Quantity);
            return;
        }

        var closeReason = bounce ?? (throughHigh ? "Price went through the band above the pump." : "Hold time elapsed.");
        if (Finish(ticket, now, closeReason) && ticket.WickRetry)
        {
            _logger.LogInformation(
                "UnexplainedPump {Symbol} stopped before the drop started. That high stays open for one more short.",
                ticket.Symbol);
        }

        _logger.LogInformation(
            "UnexplainedPump {Symbol} short closed. {Reason}",
            ticket.Symbol,
            ticket.CloseReason);
    }

    /// <summary>
    /// Keeps the exchange liquidation above the working stop. Funding and a bracket change move it while the short is open,
    /// so the gap is read from Binance on every check and margin is added when it is too small.
    /// A snapshot older than the last top-up is skipped so the same gap is not paid twice.
    /// </summary>
    private async Task HoldLiquidationAsync(
        IExchangeConnector connector,
        LiveAccountSnapshot account,
        PumpTicket ticket,
        LiveOpenPosition position,
        CancellationToken cancellationToken)
    {
        if (position.LiquidationPrice <= 0m || !account.FuturesBookFresh)
        {
            return;
        }

        if (ticket.MarginAddedAt is { } added && (account.UpdatedAt is not { } read || read <= added + MarginSettle))
        {
            return;
        }

        var stop = ticket.RestingStop > 0m ? ticket.RestingStop : ticket.DisasterStop;
        var buffer = NewsRiskBook.MinimumLiquidationSafetyBufferPercent;
        if (UnexplainedPumpShort.MarginToHoldStop(position.LiquidationPrice, stop, position.Quantity, 0m, buffer) <= 0m)
        {
            return;
        }

        var bracket = await connector.GetMaintenanceBracketAsync(ticket.Symbol, position.Quantity * position.MarkPrice, cancellationToken);
        var amount = UnexplainedPumpShort.MarginToHoldStop(
            position.LiquidationPrice,
            stop,
            position.Quantity,
            bracket?.Rate ?? RiskEngine.DefaultMaintenanceMarginRate,
            buffer);
        if (await connector.AddIsolatedMarginAsync(ticket.Symbol, amount, cancellationToken))
        {
            ticket.MarginAddedAt = DateTimeOffset.UtcNow;
            ticket.MarginAdded += amount;
            _logger.LogInformation(
                "UnexplainedPump {Symbol} liquidation {Liquidation} was too close to the stop {Stop}. Added {Amount} USDT margin.",
                ticket.Symbol,
                position.LiquidationPrice,
                stop,
                amount);
            return;
        }

        _logger.LogWarning(
            "UnexplainedPump {Symbol} liquidation {Liquidation} is too close to the stop {Stop} and {Amount} USDT margin was not accepted. It is tried again on the next check.",
            ticket.Symbol,
            position.LiquidationPrice,
            stop,
            amount);
    }

    /// <summary>
    /// Pulls the resting buy stop down to <paramref name="stop"/>. The previous stop is put back if the new one is rejected,
    /// so a failed ratchet does not leave the short naked. True when the last price is already through the new stop:
    /// the drop has turned up and the short is closed at the market.
    /// </summary>
    private async Task<bool> RestFollowStopAsync(
        IExchangeConnector connector,
        PumpTicket ticket,
        decimal stop,
        decimal mark,
        CancellationToken cancellationToken)
    {
        var price = stop;
        try
        {
            var info = await connector.GetSymbolInformationAsync(ticket.Symbol, cancellationToken);
            price = LiveProtectivePrices.RoundToTick(stop, info.TickSize, down: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "UnexplainedPump {Symbol} tick size was not read. The follow stop uses the raw price.", ticket.Symbol);
        }

        if (price <= mark)
        {
            return false;
        }

        var previous = ticket.RestingStop;
        if (previous > 0m && price >= previous)
        {
            return false;
        }
        try
        {
            await connector.CancelAllOrdersAsync(ticket.Symbol, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "UnexplainedPump {Symbol} follow stop was left where it is.", ticket.Symbol);
            return false;
        }

        ticket.RestingStop = 0m;
        var placed = await PlaceRestingStopAsync(connector, ticket, price, cancellationToken);
        if (placed.HasWorkingStop)
        {
            ticket.RestingStop = price;
            ticket.StopExposed = false;
            _logger.LogInformation("UnexplainedPump {Symbol} follow stop is {Stop}.", ticket.Symbol, price);
            return false;
        }

        var passed = ProtectiveOrderMath.IsImmediateTrigger(placed.StopError);
        if (previous > mark && (await PlaceRestingStopAsync(connector, ticket, previous, cancellationToken)).HasWorkingStop)
        {
            ticket.RestingStop = previous;
            _logger.LogWarning("UnexplainedPump {Symbol} follow stop was not accepted. The previous stop is back at {Stop}.", ticket.Symbol, previous);
        }
        else
        {
            ticket.StopExposed = true;
            _logger.LogWarning("UnexplainedPump {Symbol} has no resting stop. The next mark through the line closes it.", ticket.Symbol);
        }

        if (passed)
        {
            _logger.LogInformation("UnexplainedPump {Symbol} last price is already through the follow stop {Stop}. The short is closed at the market.", ticket.Symbol, price);
        }

        return passed;
    }

    private async Task<ProtectiveStopsResult> PlaceRestingStopAsync(
        IExchangeConnector connector,
        PumpTicket ticket,
        decimal price,
        CancellationToken cancellationToken)
    {
        ticket.StopRevision++;
        var id = ticket.ClientOrderId + "-s" + ticket.StopRevision.ToString(CultureInfo.InvariantCulture);
        return await connector.PlaceClosePositionStopsAsync(
            ticket.Symbol,
            OrderSide.Buy,
            price,
            0m,
            id,
            id + "t",
            cancellationToken,
            placeTake: false,
            lastPriceTrigger: true);
    }

    private async Task<PumpNewsVerdict> NewsAsync(
        HttpClient http,
        string symbol,
        string baseAsset,
        IReadOnlyList<NewsEvent> events,
        PumpMove move,
        PumpBook book,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!_bundles.TryGetValue(symbol, out var cached) || now - cached.At >= TimeSpan.FromMinutes(15))
        {
            var bundle = await PumpNewsSearch.CollectAsync(http, symbol, baseAsset, events, now, cancellationToken);
            cached = (now, bundle);
            _bundles[symbol] = cached;
        }

        if (!cached.Bundle.InternetOk)
        {
            return PumpNewsVerdict.Incomplete(cached.Bundle.Failure);
        }

        var pack = PumpRiseReview.ForModel(cached.Bundle.Headlines, baseAsset, symbol);
        if (pack.Count == 0)
        {
            return PumpNewsVerdict.Clear("No headline in the window names " + baseAsset + ".");
        }

        var fingerprint = PumpRiseReview.Fingerprint(pack);
        var prior = book.Asks.LastOrDefault(item => item.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
        if (!PumpRiseReview.ShouldAsk(prior, fingerprint, now))
        {
            return PumpRiseReview.FromMemory(prior!);
        }

        var ai = _options.CurrentValue.Ai ?? new NewsAiOptions();
        if (!ai.Enabled || !ai.HasKey())
        {
            return PumpNewsVerdict.Incomplete("News AI has no key, so this rise was not judged. No short.");
        }

        if (_modelCallsThisCycle >= 3)
        {
            return PumpNewsVerdict.Incomplete("Waiting for the model. This coin is judged on the next scan.");
        }

        _modelCallsThisCycle++;
        var (system, user) = PumpRiseReview.Prompt(symbol, baseAsset, move.Rise, pack);
        var completion = await _model.CompleteAsync(
            new NewsModelRequest(ai.FastModel, system, user, TimeSpan.FromSeconds(Math.Max(5, ai.TimeoutSeconds))),
            cancellationToken);
        if (!completion.Succeeded || string.IsNullOrWhiteSpace(completion.Content) || !PumpRiseReview.TryParse(completion.Content, out var verdict))
        {
            var reason = completion.Succeeded
                ? "The model reply could not be read. No short."
                : completion.Error ?? "The model call failed. No short.";
            PumpRiseReview.Remember(book.Asks, new PumpAskRecord
            {
                Symbol = symbol,
                Fingerprint = fingerprint,
                AskedAt = now,
                Succeeded = false,
                Reason = reason
            });
            _logger.LogWarning("UnexplainedPump {Symbol} model was not used. {Reason}", symbol, reason);
            return PumpNewsVerdict.Incomplete(reason);
        }

        PumpRiseReview.Remember(book.Asks, new PumpAskRecord
        {
            Symbol = symbol,
            Fingerprint = fingerprint,
            AskedAt = now,
            Succeeded = true,
            CatalystFound = verdict.CatalystFound,
            Reason = verdict.Headline ?? verdict.Reason
        });
        _logger.LogInformation(
            "UnexplainedPump {Symbol} model {Verdict} {Reason}",
            symbol,
            verdict.CatalystFound ? "catalyst" : "no-catalyst",
            verdict.Reason);
        return verdict;
    }

    private static async Task<IExchangeConnector?> ConnectorAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var admin = await services.GetRequiredService<ITradingStore>().GetFirstAdminAsync(cancellationToken);
        var account = await services.GetRequiredService<IExchangeCredentialStore>().GetLiveAccountAsync(admin.Id, cancellationToken);
        return account is null
            ? null
            : services.GetRequiredService<IExchangeConnectorFactory>().Create(TradingMode.Live, account.Id);
    }

    private static RiskProfile Copy(RiskProfile source, decimal stopPercent, decimal takePercent, decimal leverage) =>
        new()
        {
            Name = source.Name,
            RiskPerTradePercent = source.RiskPerTradePercent,
            StopLossPercent = stopPercent,
            TakeProfitPercent = takePercent,
            MaxLeverage = leverage,
            MaxDailyLossPercent = source.MaxDailyLossPercent,
            MaxWeeklyLossPercent = source.MaxWeeklyLossPercent,
            MaxDrawdownPercent = source.MaxDrawdownPercent,
            MaxPortfolioRiskPercent = source.MaxPortfolioRiskPercent,
            MaxSimultaneousPositions = source.MaxSimultaneousPositions,
            MaxConsecutiveLosses = source.MaxConsecutiveLosses,
            CooldownMinutes = source.CooldownMinutes,
            MinimumLiquidationSafetyBufferPercent = source.MinimumLiquidationSafetyBufferPercent,
            AllowLive = source.AllowLive,
            IsActive = source.IsActive
        };

    private static async Task<PumpBook> LoadAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return File.Exists(path + ".bak") ? await ReadBookAsync(path + ".bak", cancellationToken) : new PumpBook();
        }

        try
        {
            return await ReadBookAsync(path, cancellationToken);
        }
        catch (JsonException) when (File.Exists(path + ".bak"))
        {
            // An empty book would forget open shorts, so a damaged file falls back to the previous save or fails the cycle.
            return await ReadBookAsync(path + ".bak", cancellationToken);
        }
    }

    private static async Task<PumpBook> ReadBookAsync(string path, CancellationToken cancellationToken)
    {
        var book = JsonSerializer.Deserialize<PumpBook>(await File.ReadAllTextAsync(path, cancellationToken)) ?? new PumpBook();
        book.Asks ??= [];
        return book;
    }

    /// <summary>Written to a temp file and swapped in, so a crash mid-write leaves the last good state and a .bak copy.</summary>
    private static async Task SaveAsync(string path, PumpBook book, CancellationToken cancellationToken)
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
        Path.Combine(root, "artifacts", "data", "pump-shorts", "state.json");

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

    private sealed class PumpBook
    {
        public List<PumpTicket> Tickets { get; set; } = [];

        public List<PumpAskRecord> Asks { get; set; } = [];
    }

    private sealed class PumpTicket
    {
        public string Symbol { get; set; } = string.Empty;
        public string Day { get; set; } = string.Empty;
        public decimal PumpHigh { get; set; }
        public decimal Entry { get; set; }
        public DateTimeOffset EnteredAt { get; set; }
        public string ClientOrderId { get; set; } = string.Empty;
        public decimal Quantity { get; set; }
        public decimal BestMark { get; set; }
        public DateTimeOffset BestMarkAt { get; set; }

        /// <summary>Lowest mark whose 5-minute bar has closed. The follow stop is measured from this, not from a low that is still printing.</summary>
        public decimal TrailMark { get; set; }
        public decimal DisasterStop { get; set; }
        public decimal RestingStop { get; set; }
        public int StopRevision { get; set; }
        public bool StopExposed { get; set; }
        public int CloseAttempts { get; set; }
        public decimal? RealizedPnl { get; set; }
        public bool Closed { get; set; }
        public DateTimeOffset? ClosedAt { get; set; }
        public string? CloseReason { get; set; }

        /// <summary>The 24-hour rise has printed back under the pump line since this short finished.</summary>
        public bool Cooled { get; set; }

        /// <summary>The stop hit before the drop started, so this high is still open for one more short.</summary>
        public bool WickRetry { get; set; }

        /// <summary>This short is that one retry. A second wick closes the high.</summary>
        public bool FollowsWick { get; set; }

        /// <summary>This short followed a loss in the same pump, before the rise cooled.</summary>
        public bool LossReentry { get; set; }

        /// <summary>USDT added to the Isolated position after the fill to keep liquidation above the stop.</summary>
        public decimal MarginAdded { get; set; }

        public DateTimeOffset? MarginAddedAt { get; set; }
    }

    private async Task RememberPnlAsync(IExchangeConnector connector, PumpBook book, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var symbols = book.Tickets
            .Where(ticket => ticket.Closed && (ticket.RealizedPnl is null || ticket.ClosedAt is null) && !string.IsNullOrWhiteSpace(ticket.Symbol))
            .Select(ticket => ticket.Symbol)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToList();
        foreach (var symbol in symbols)
        {
            var fills = await connector.RecentFillPnlAsync(symbol, cancellationToken);
            if (fills is null)
            {
                continue;
            }

            var tickets = book.Tickets
                .Where(ticket => ticket.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
                .OrderBy(ticket => ticket.EnteredAt)
                .ToList();
            for (var index = 0; index < tickets.Count; index++)
            {
                var ticket = tickets[index];
                if (!ticket.Closed || (ticket.RealizedPnl is not null && ticket.ClosedAt is not null))
                {
                    continue;
                }

                var from = ticket.EnteredAt;
                if (ticket.Quantity <= 0m)
                {
                    var quantity = PumpRealizedPnl.EntryQuantity(fills, from);
                    if (quantity > 0m)
                    {
                        ticket.Quantity = quantity;
                    }
                }

                if (PumpRealizedPnl.TryClose(fills, from, ticket.Quantity, out var close))
                {
                    if (ticket.RealizedPnl is not { } previous || previous != close.Realized)
                    {
                        _logger.LogInformation(
                            "UnexplainedPump {Symbol} result is {Pnl} from the fills that closed this short.",
                            ticket.Symbol,
                            close.Realized);
                    }

                    ticket.RealizedPnl = close.Realized;
                    ticket.ClosedAt = close.ClosedAt;
                }
                else if (ticket.RealizedPnl is not null)
                {
                    ticket.ClosedAt ??= now;
                }
            }
        }
    }

    private static async Task PublishAsync(
        string root,
        PumpBook book,
        LiveAccountSnapshot account,
        List<UnexplainedPumpCheckRow> fresh,
        bool enabled,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var previous = UnexplainedPumpDeskStore.Read(root);
        var desk = new UnexplainedPumpDeskFile
        {
            Enabled = enabled,
            LastScanUtc = now,
            Positions = book.Tickets
                .Select(ticket =>
                {
                    var live = account.OpenPositions.FirstOrDefault(position =>
                        position.Symbol.Equals(ticket.Symbol, StringComparison.OrdinalIgnoreCase) && position.Side == "Short");
                    return new UnexplainedPumpPositionRow
                    {
                        Coin = ticket.Symbol,
                        Side = "Short",
                        Entry = ticket.Entry,
                        PumpHigh = ticket.PumpHigh,
                        Mark = live?.MarkPrice,
                        OpenedAt = ticket.EnteredAt,
                        Open = !ticket.Closed,
                        CloseReason = ticket.CloseReason,
                        Quantity = ticket.Quantity > 0m ? ticket.Quantity : live?.Quantity ?? 0m,
                        Pnl = ticket.Closed ? ticket.RealizedPnl : live?.UnrealizedPnL,
                        PnlKnown = ticket.Closed ? ticket.RealizedPnl is not null : live is not null
                    };
                })
                .OrderByDescending(row => row.Open)
                .ThenByDescending(row => row.OpenedAt)
                .ToList(),
            Decisions = UnexplainedPumpDeskStore.Merge(fresh, previous.Decisions)
        };
        await UnexplainedPumpDeskStore.WriteAsync(root, desk, cancellationToken);
    }
}
