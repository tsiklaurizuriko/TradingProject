using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingPlatform.Application.Abstractions;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Abstractions.MarketData;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Market;
using TradingPlatform.Domain.News;
using TradingPlatform.Domain.Risk;
using TradingPlatform.Domain.Trading;
using TradingPlatform.Infrastructure.Persistence;
using TradingPlatform.News;
using TradingPlatform.Risk;
using TradingPlatform.Trading;

using TradingPlatform.Bots;

namespace TradingPlatform.Bots;

/// <summary>
/// Polls each news provider on its own interval, then scores new events on the trading cadence.
/// A provider failure is recorded and does not stop the others. It does not place orders unless news trading is running.
/// </summary>
public sealed partial class NewsLiveWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IHttpClientFactory _http;
    private readonly IHostEnvironment _environment;
    private readonly IOptionsMonitor<NewsOptions> _options;
    private readonly ILogger<NewsLiveWorker> _logger;
    private readonly NewsPollSchedule _schedule = new();
    private readonly List<NewsEvent> _pending = [];
    private bool _scheduleSeeded;
    private DateTimeOffset _nextTradeUtc = DateTimeOffset.MinValue;

    public NewsLiveWorker(
        IServiceScopeFactory scopes,
        IHttpClientFactory http,
        IHostEnvironment environment,
        IOptionsMonitor<NewsOptions> options,
        ILogger<NewsLiveWorker> logger)
    {
        _scopes = scopes;
        _http = http;
        _environment = environment;
        _options = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var options = _options.CurrentValue;
            if (!options.Enabled)
            {
                await Delay(TimeSpan.FromMinutes(1), stoppingToken);
                continue;
            }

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
                _logger.LogWarning(ex, "News worker cycle failed. Check order records to determine whether an order was sent before the failure.");
                try
                {
                    await NewsLiveAnalyzer.WriteWorkerFailureAsync(RepoRoot.Find(_environment.ContentRootPath), ex, stoppingToken);
                }
                catch (Exception reportException)
                {
                    _logger.LogWarning(reportException, "Could not update the News live status report after a failed cycle.");
                }
            }

            await Delay(NextWait(options), stoppingToken);
        }
    }

    private async Task CycleAsync(NewsOptions options, CancellationToken cancellationToken)
    {
        var root = RepoRoot.Find(_environment.ContentRootPath);
        var catalog = NewsAssetCatalog.LoadUniverse(root);
        var store = new FileNewsStore(Path.Combine(root, options.StorePath));
        var now = DateTimeOffset.UtcNow;
        var from = now.AddHours(-6);
        var http = _http.CreateClient("news");
        http.Timeout = TimeSpan.FromSeconds(30);
        using var scope = _scopes.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<NewsDatabase>();
        await RecoverOrdersAsync(scope.ServiceProvider, cancellationToken);
        if (!_scheduleSeeded)
        {
            foreach (var health in await database.ProviderHealthAsync(cancellationToken))
            {
                if (health.LastAttemptUtc is DateTimeOffset last)
                {
                    _schedule.Remember(health.Provider, last);
                }

                if (health.NextEligibleUtc is DateTimeOffset next)
                {
                    _schedule.DelayUntil(health.Provider, next);
                }
            }

            _scheduleSeeded = true;
        }

        var due = new List<INewsProvider>();
        foreach (var provider in NewsProviderCatalog.Create(options, http))
        {
            var interval = TimeSpan.FromMinutes(NewsProviderCatalog.PollIntervalMinutes(options, provider.ScheduleKey));
            if (_schedule.TryBegin(provider.Name, now, interval))
            {
                due.Add(provider);
            }
        }

        NewsCollectionResult collected;
        try
        {
            var collector = new NewsCollector(options, due, store, catalog);
            collected = await collector.CollectDetailedAsync(from, now, cancellationToken);
        }
        finally
        {
            var finished = DateTimeOffset.UtcNow;
            foreach (var provider in due)
            {
                _schedule.Complete(provider.Name, finished);
            }
        }

        foreach (var failure in collected.Providers.Where(item => !item.Succeeded))
        {
            _logger.LogWarning("News provider {Provider} failed: {Error}", failure.Provider, failure.Error);
        }
        var fetchedArticles = collected.RawArticlesFetched;
        var failedProviders = collected.Providers.Where(item => !item.Succeeded).Select(item => item.Provider).ToArray();

        var schedules = due.ToDictionary(provider => provider.Name, provider => provider.ScheduleKey, StringComparer.Ordinal);
        var disabledCredentialReports = NewsProviderCatalog.DisabledCredentialReports(options, now);
        var reports = collected.Providers.Select(item => WithNextPoll(options, item, schedules.GetValueOrDefault(item.Provider, item.Provider))).Concat(disabledCredentialReports).ToList();
        if (collected.Events.Count > 0 || reports.Count > 0)
        {
            await database.SaveIngestionAsync(collected.Events, reports, cancellationToken);
            _pending.AddRange(collected.Events);
            if (collected.Providers.Count > 0)
            {
                var sessionStatus = await database.GetOrCreateSessionAsync(cancellationToken);
                sessionStatus.LastStatus = string.Join("; ", collected.Providers.Select(report => report.Succeeded
                    ? report.Provider + " fetched " + report.Fetched + ", rejected " + report.Rejected
                    : report.Provider + " failed: " + report.Error));
                if (sessionStatus.LastStatus.Length > 500)
                {
                    sessionStatus.LastStatus = sessionStatus.LastStatus[..500];
                }

                await database.SaveAsync(cancellationToken);
            }
        }

        if (now < _nextTradeUtc)
        {
            return;
        }

        if (!await scope.ServiceProvider.GetRequiredService<IWorkerLease>().HoldAsync(WorkerLeaseNames.NewsTrading, cancellationToken))
        {
            _pending.Clear();
            _nextTradeUtc = DateTimeOffset.UtcNow.AddMinutes(Math.Max(1, options.PollMinutes));
            _logger.LogInformation("Another host holds the news trading lease. Scoring and signals are left to that host.");
            return;
        }

        var remembered = new NewsPipeline(options, catalog: catalog).Build(
            await database.RecentArticlesAsync(now.AddMinutes(-options.Strategy.MaxNewsAgeMinutes), cancellationToken),
            out var rememberedFilteredByQualityGates);
        if (remembered.Count > 0)
        {
            await database.SaveIngestionAsync(remembered, [], cancellationToken);
            _pending.AddRange(remembered);
        }

        var events = _pending
            .GroupBy(item => item.EventId, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToList();
        var alreadyDecided = 0;
        if (options.Ai.Enabled && events.Count > 0)
        {
            var fresh = new List<NewsEvent>(events.Count);
            foreach (var item in events)
            {
                if (await database.HasFinalSignalAsync(item.EventId, cancellationToken))
                {
                    alreadyDecided++;
                    continue;
                }

                fresh.Add(item);
            }

            if (alreadyDecided > 0)
            {
                _logger.LogInformation(
                    "NewsDeduplicated {Count} events already have a decision and were not analyzed again.",
                    alreadyDecided);
            }

            events = fresh;
        }
        var session = await database.GetOrCreateSessionAsync(cancellationToken);
        var trading = scope.ServiceProvider.GetRequiredService<IOptions<TradingOptions>>().Value;
        var risk = scope.ServiceProvider.GetRequiredService<IRiskEngine>();
        var profile = await scope.ServiceProvider.GetRequiredService<ITradingStore>().GetNewsRiskAsync(cancellationToken);
        var scoped = events
            .Where(item => item.MarketScope != MarketScope.Global || item.AffectedAssets.Count > 0)
            .ToList();
        if (options.Ai.Enabled)
        {
            await AnalyzeNewsAsync(options, catalog, events, scope.ServiceProvider, database, cancellationToken);
        }

        var decisionTime = DateTimeOffset.UtcNow;
        var market = await LoadMarketAsync(options, scoped, cancellationToken);
        IReadOnlyDictionary<string, NewsMarketFacts> facts = new Dictionary<string, NewsMarketFacts>(StringComparer.OrdinalIgnoreCase);
        if (options.Ai.Enabled)
        {
            facts = await BuildFactsAsync(options, scope.ServiceProvider.GetRequiredService<IPublicMarketDataClient>(), market, events, decisionTime, cancellationToken);
        }

        var report = NewsLiveAnalyzer.Analyze(options, catalog, scoped, market, options.Ai.Enabled ? decisionTime : now);
        report.Diagnostics.Add("ProviderArticlesFetched=" + fetchedArticles);
        report.Diagnostics.Add("ProviderPollsAttempted=" + collected.Providers.Count);
        report.Diagnostics.Add("ProviderFailures=" + (failedProviders.Length == 0 ? "0" : string.Join(',', failedProviders)));
        report.Diagnostics.Add("ProvidersDisabledForMissingCredentials=" + (disabledCredentialReports.Count == 0 ? "0" : string.Join(',', disabledCredentialReports.Select(item => item.Provider))));
        report.Diagnostics.Add("EventsBuiltFromCurrentPoll=" + collected.Events.Count);
        report.Diagnostics.Add("EventsFilteredByQualityGatesCurrentPoll=" + collected.EventsFilteredByQualityGates);
        report.Diagnostics.Add("EventsRebuiltFromRecentArticles=" + remembered.Count);
        report.Diagnostics.Add("EventsFilteredByQualityGatesRecentArticles=" + rememberedFilteredByQualityGates);
        report.Diagnostics.Add("EventsSkippedAsAlreadyDecided=" + alreadyDecided);
        report.Diagnostics.Add("EventsSentToMarketScoring=" + scoped.Count);
        report.Diagnostics.Add("EventsWithoutMappedTargets=" + scoped.Count(item => !NewsLiveAnalyzer.Targets(item, catalog).Any()));
        if (options.Ai.Enabled)
        {
            foreach (var item in events)
            {
                if (report.Decisions.Any(row => (row.EventId ?? row.Record?.EventId) == item.EventId))
                {
                    continue;
                }

                report.Decisions.Add(NewsTradeDecisionEngine.Decide(
                    item,
                    new NewsAssetContext("UNKNOWN", string.Empty),
                    decisionTime,
                    new Dictionary<string, IReadOnlyList<MarketCandle>>(),
                    NewsMarketFacts.Missing("UNKNOWN"),
                    options,
                    new NewsDecisionContext()));
            }
        }

        foreach (var item in events.Where(item => item.MarketScope == MarketScope.Global && item.AffectedAssets.Count == 0))
        {
            report.Errors.Add("Global event " + item.EventId + " was stored. It was not scored against every coin in this cycle.");
        }

        if (session.Running)
        {
            session.Mode = "Live";
            await database.SaveAsync(cancellationToken);
        }

        IExchangeConnector? connector = null;
        Guid? liveAccountId = null;
        if (session.Running)
        {
            var admin = await scope.ServiceProvider.GetRequiredService<ITradingStore>().GetFirstAdminAsync(cancellationToken);
            var account = await scope.ServiceProvider.GetRequiredService<IExchangeCredentialStore>().GetLiveAccountAsync(admin.Id, cancellationToken);
            if (account is null)
            {
                report.Errors.Add("News trading is running but no live Binance account is saved. No order was sent.");
            }
            else
            {
                liveAccountId = account.Id;
                connector = scope.ServiceProvider.GetRequiredService<IExchangeConnectorFactory>().Create(TradingMode.Live, account.Id);
            }
        }
        report.Diagnostics.Add("NewsSessionRunning=" + session.Running);
        report.Diagnostics.Add("EntriesEnabled=" + trading.EntriesEnabled);
        report.Diagnostics.Add("LiveAccountAvailable=" + (liveAccountId is not null));
        report.Diagnostics.Add("LiveConnectorAvailable=" + (connector is not null));

        var reconciliation = scope.ServiceProvider.GetRequiredService<ReconciliationState>();
        var tradingStore = scope.ServiceProvider.GetRequiredService<ITradingStore>();
        var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var accountSnapshot = scope.ServiceProvider.GetRequiredService<ILiveAccountCache>().Current;
        var openLoss = Math.Min(0m, accountSnapshot.OpenPositions.Sum(row => row.UnrealizedPnL));
        decimal? drawdown = null;
        if (session.Running && liveAccountId is { } accountId)
        {
            var (peak, lastPointAt) = await tradingStore.GetEquityPeakAsync(accountId, TradingMode.Live, now.AddDays(-Math.Max(1, trading.EquityPeakLookbackDays)), cancellationToken);
            drawdown = BotEngine.DrawdownPercent(peak, lastPointAt, accountSnapshot.FuturesEquity, now);
        }

        var live = new NewsLiveContext(
            accountSnapshot,
            scope.ServiceProvider.GetRequiredService<IPublicMarketDataClient>(),
            session.Running ? await tradingStore.SumClosedPnLSinceForModeAsync(TradingMode.Live, dayStart, cancellationToken) + openLoss : 0m,
            session.Running ? await tradingStore.GetLossStreakForModeAsync(TradingMode.Live, cancellationToken) : (0, null),
            session.Running ? await tradingStore.SumClosedPnLSinceForModeAsync(TradingMode.Live, BotEngine.WeekStart(now), cancellationToken) + openLoss : 0m,
            drawdown);
        await PersistSignalsAsync(scope.ServiceProvider.GetRequiredService<TradingDbContext>(), database, events, report, session, profile, risk, connector, live, options.Ai.Enabled ? decisionTime : now, options, trading, reconciliation, market, facts, cancellationToken);
        if (options.Ai.Enabled && connector is not null)
        {
            // Read again: orders and model calls above can take minutes.
            await CloseExpiredHorizonsAsync(database, connector, scope.ServiceProvider.GetRequiredService<ILiveAccountCache>().Current, DateTimeOffset.UtcNow, cancellationToken);
        }

        report.SessionRunning = session.Running;
        report.Diagnostics.Add("ActionableSignalsAfterRisk=" + report.Decisions.Count(item => item.Signal != NewsMarketSignals.NoTrade));
        await NewsLiveAnalyzer.WriteAsync(root, report, options.Strategy.Timeframes.Execution, cancellationToken);
        var candidates = report.Decisions.Count(item => item.Signal != NewsMarketSignals.NoTrade);
        _pending.Clear();
        _nextTradeUtc = DateTimeOffset.UtcNow.AddMinutes(Math.Max(1, options.PollMinutes));
        _logger.LogInformation(
            "News cycle stored {Events} events and {Candidates} signals in the database. Approved live signals are sent to Binance USD-M.",
            events.Count,
            candidates);
    }

    private async Task<Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<MarketCandle>>>> LoadMarketAsync(
        NewsOptions options,
        IReadOnlyList<NewsEvent> events,
        CancellationToken cancellationToken)
    {
        var symbols = events
            .SelectMany(item => item.AffectedAssets.Select(asset => asset.Symbol)
                .Concat(item.Assets.Select(asset => asset + "USDT")))
            .Where(symbol => !string.IsNullOrWhiteSpace(symbol))
            .Select(symbol => symbol!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var frames = new[]
        {
            options.Strategy.Timeframes.Execution,
            options.Strategy.Timeframes.Flow,
            options.Strategy.Timeframes.Structure,
            options.Strategy.Timeframes.Trend,
            options.Ai.Enabled ? "1m" : string.Empty
        }.Where(frame => !string.IsNullOrWhiteSpace(frame)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (options.Ai.Enabled && symbols.Count > 0 && !symbols.Contains("BTCUSDT", StringComparer.OrdinalIgnoreCase))
        {
            symbols.Add("BTCUSDT");
        }
        var result = new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<MarketCandle>>>(StringComparer.OrdinalIgnoreCase);
        if (symbols.Count == 0)
        {
            return result;
        }

        using var scope = _scopes.CreateScope();
        var market = scope.ServiceProvider.GetRequiredService<IPublicMarketDataClient>();
        foreach (var symbol in symbols)
        {
            var book = new Dictionary<string, IReadOnlyList<MarketCandle>>(StringComparer.OrdinalIgnoreCase);
            foreach (var timeframe in frames)
            {
                if (!TimeframeExtensions.TryParseInterval(timeframe, out var parsed))
                {
                    continue;
                }

                try
                {
                    var candles = await market.GetClosedKlinesAsync(symbol, parsed, 80, cancellationToken);
                    if (candles.Count > 0)
                    {
                        book[timeframe] = candles;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "News market candles were unavailable for {Symbol} {Timeframe}", symbol, timeframe);
                }
            }

            result[symbol] = book;
        }

        return result;
    }

    private NewsProviderReport WithNextPoll(NewsOptions options, NewsProviderReport report, string scheduleKey)
    {
        var interval = TimeSpan.FromMinutes(NewsProviderCatalog.PollIntervalMinutes(options, scheduleKey));
        var wait = !report.Succeeded && NewsBackoff.IsRateLimited(report.Error)
            ? NewsBackoff.Delay(report.Provider, interval)
            : interval;
        var next = report.AttemptedAtUtc.Add(wait);
        if (wait > interval)
        {
            _schedule.DelayUntil(report.Provider, next);
        }

        return report with { Enabled = true, NextEligibleUtc = next };
    }

    private TimeSpan NextWait(NewsOptions options)
    {
        var now = DateTimeOffset.UtcNow;
        var untilTrade = _nextTradeUtc <= now ? TimeSpan.Zero : _nextTradeUtc - now;
        var providers = NewsProviderCatalog.ScheduledSources(options)
            .Select(source => (source.Name, TimeSpan.FromMinutes(NewsProviderCatalog.PollIntervalMinutes(options, source.ScheduleKey))));
        var untilProvider = _schedule.TimeUntilNext(now, providers);
        var wait = untilTrade < untilProvider ? untilTrade : untilProvider;
        if (_ordersUnsettled || wait < TimeSpan.FromSeconds(15))
        {
            wait = TimeSpan.FromSeconds(15);
        }

        if (wait > TimeSpan.FromMinutes(5))
        {
            wait = TimeSpan.FromMinutes(5);
        }

        return wait;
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

    private static void MarkNotACoin(NewsEvent item)
    {
        item.AnalysisStatus = "NoCoin";
        item.AnalysisError = "This news is not about a Binance coin. It was not sent to the model.";
        item.ShouldConsiderTrading = false;
    }
}
