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

using TradingPlatform.Bots;

namespace TradingPlatform.Bots;

/// <summary>
/// Scans USD-M perps for a 150% rise in the last 24 hours. Coins listed under 14 days ago are skipped. The headline batch goes to the model once.
/// No real cause, and price 30% to 60% off that high, is a short. The short follows the low, is sold once more at half size 25% under the entry, closes when the drop turns up,
/// and is closed after 48 hours either way. After a win the coin waits until that rise falls back under the pump line;
/// after a loss it may be shorted again in the same pump. A stop in the first 15 minutes, with no move in favor, leaves the high open for one more short.
/// </summary>
public sealed partial class UnexplainedPumpWorker : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>
    /// An account read that began before a margin top-up can finish after it and still show the old liquidation price.
    /// Reads inside this window are not trusted for another top-up.
    /// </summary>
    private static readonly TimeSpan MarginSettle = TimeSpan.FromSeconds(60);

    /// <summary>After this an entry order Binance does not know, or ended without a fill, cannot fill any more.</summary>
    private static readonly TimeSpan EntrySettle = TimeSpan.FromSeconds(30);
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
            if (!await ScanningAsync(pump, stoppingToken))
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
        var root = RepoRoot.Find(_environment.ContentRootPath);
        var book = await LoadAsync(StatePath(root), cancellationToken);
        book.Asks ??= [];
        _modelCallsThisCycle = 0;
        var now = DateTimeOffset.UtcNow;
        var trading = scope.ServiceProvider.GetRequiredService<IOptions<TradingOptions>>().Value;
        var liveEntries = trading.VenueKind == TradingVenueKind.Live && trading.EntriesEnabled;
        var scanning = await ScanningAsync(pump, cancellationToken, scope.ServiceProvider);
        IExchangeConnector? connector = null;
        LiveAccountSnapshot account = scope.ServiceProvider.GetRequiredService<ILiveAccountCache>().Current;

        // Open shorts are managed whenever the venue is live. Turning entries off stops new orders, not exits.
        if (trading.VenueKind == TradingVenueKind.Live)
        {
            connector = await ConnectorAsync(scope.ServiceProvider, cancellationToken);
            if (connector is not null)
            {
                account = await FreshAccountAsync(scope.ServiceProvider, now, cancellationToken);
                await ManageExitsAsync(scope.ServiceProvider, connector, account, book, pump, now, cancellationToken);
                await RememberPnlAsync(connector, book, now, cancellationToken);
                await SaveAsync(StatePath(root), book, cancellationToken);
            }
        }

        // After the exits, so a market scan that fails does not leave an open short unmanaged.
        if (!scanning)
        {
            await SaveAsync(StatePath(root), book, cancellationToken);
            await PublishAsync(root, book, account, [], scanning, now, cancellationToken);
            return book.Tickets.Any(ticket => !ticket.Closed);
        }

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
            await PublishAsync(root, book, account, checks, scanning, now, cancellationToken);
            return book.Tickets.Any(ticket => !ticket.Closed);
        }

        var store = new FileNewsStore(Path.Combine(root, _options.CurrentValue.StorePath));
        var events = await store.LoadEventsAsync(cancellationToken);
        var http = _http.CreateClient("news");
        http.Timeout = TimeSpan.FromSeconds(20);
        var filters = liveEntries
            ? (await market.GetUsdtUniverseAsync(cancellationToken)).ToDictionary(row => row.Symbol, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, RankedUsdtSpotSymbol>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in candidates)
        {
            // An entry without a confirmed fill or a working stop goes to the 15-second guard before more news is read.
            if (book.Tickets.LastOrDefault() is { Closed: false } newest && (newest.Pending || newest.StopExposed) && newest.EnteredAt >= now)
            {
                break;
            }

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
        await PublishAsync(root, book, account, checks, scanning, now, cancellationToken);
        return book.Tickets.Any(ticket => !ticket.Closed);
    }

    private async Task<bool> ScanningAsync(UnexplainedPumpOptions pump, CancellationToken cancellationToken, IServiceProvider? services = null)
    {
        if (!pump.Enabled)
        {
            return false;
        }

        if (services is not null)
        {
            return await DeskRunSwitch.IsOnAsync(services.GetRequiredService<ITradingStore>(), DeskRunSwitch.PumpKey, cancellationToken);
        }

        using var scope = _scopes.CreateScope();
        return await DeskRunSwitch.IsOnAsync(scope.ServiceProvider.GetRequiredService<ITradingStore>(), DeskRunSwitch.PumpKey, cancellationToken);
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

    private static Task<IExchangeConnector?> ConnectorAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        LiveDeskConnector.ResolveAsync(services, cancellationToken);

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
