using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TradingPlatform.Application.Abstractions.MarketData;
using TradingPlatform.Domain.Market;
using TradingPlatform.Domain.Trading;
using TradingPlatform.Research;
using TradingPlatform.Strategies.Engine;

namespace TradingPlatform.Trading;

/// <summary>Latest compression crowding count shared by every compression breakout bot. Bots mark demand; the worker idles without it.</summary>
public sealed class CompressionCrowdBook
{
    private readonly object _gate = new();
    private DateTimeOffset _wantedUntil;
    private CompressionCrowd? _latest;

    public void Want(DateTimeOffset now)
    {
        lock (_gate)
        {
            _wantedUntil = now.AddHours(2);
        }
    }

    public bool Wanted(DateTimeOffset now)
    {
        lock (_gate)
        {
            return now < _wantedUntil;
        }
    }

    public CompressionCrowd? Latest
    {
        get
        {
            lock (_gate)
            {
                return _latest;
            }
        }
    }

    public void Publish(CompressionCrowd crowd)
    {
        lock (_gate)
        {
            _latest = crowd;
        }
    }
}

/// <summary>
/// After each 4-hour UTC close, counts the coins of the research universe where the base compression breakout fired on
/// that close. Hourly bars per coin are cached and topped up incrementally. Public endpoints only. No orders are sent from here.
/// </summary>
public sealed class CompressionCrowdWorker : BackgroundService
{
    private static readonly TimeSpan Fallback = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan GiveUp = TimeSpan.FromMinutes(50);
    private const decimal PrefilterShare = 0.8m;
    private readonly IFuturesUniverseCatalog _catalog;
    private readonly IPublicMarketDataClient _market;
    private readonly CompressionCrowdBook _book;
    private readonly ILogger<CompressionCrowdWorker> _logger;
    private readonly ConcurrentDictionary<string, List<MarketCandle>> _series = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<string> _universe = [];
    private DateTime _universeDay;

    public CompressionCrowdWorker(
        IFuturesUniverseCatalog catalog,
        IPublicMarketDataClient market,
        CompressionCrowdBook book,
        ILogger<CompressionCrowdWorker> logger)
    {
        _catalog = catalog;
        _market = market;
        _book = book;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_book.Wanted(DateTimeOffset.UtcNow))
                {
                    using var background = MarketDataPriority.Background();
                    await TickAsync(DateTimeOffset.UtcNow, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Compression crowding refresh failed. Open positions are unchanged.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    /// <summary>The latest 4-hour UTC boundary at or before <paramref name="now"/>.</summary>
    public static DateTimeOffset DecisionClose(DateTimeOffset now)
    {
        var utc = now.UtcDateTime;
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour / ObservationStrategies.CompressionStepHours * ObservationStrategies.CompressionStepHours, 0, 0, TimeSpan.Zero);
    }

    /// <summary>Counts coins whose last bar closes at <paramref name="at"/> and where the base signal fired on it.</summary>
    public static CompressionCrowd Count(DateTimeOffset at, IEnumerable<IReadOnlyList<MarketCandle>> series)
    {
        var coins = 0;
        var fired = 0;
        foreach (var candles in series)
        {
            if (candles.Count == 0 || candles[^1].CloseTime.AddMilliseconds(1) != at)
            {
                continue;
            }

            coins++;
            if (ObservationStrategies.CompressionBase(candles, candles.Count - 1) is SignalType.Buy or SignalType.Sell)
            {
                fired++;
            }
        }

        return new CompressionCrowd(at, coins, fired);
    }

    private async Task TickAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var decision = DecisionClose(now);
        if (_book.Latest?.At == decision || now - decision >= GiveUp)
        {
            return;
        }

        if (_universeDay != now.UtcDateTime.Date || _universe.Count == 0)
        {
            _universe = await LoadUniverseAsync(now, cancellationToken);
            _universeDay = now.UtcDateTime.Date;
            _logger.LogInformation("Compression crowding universe: {Count} coins.", _universe.Count);
        }

        if (_universe.Count == 0)
        {
            return;
        }

        await RefreshSeriesAsync(now, cancellationToken);
        var present = _universe.Where(_series.ContainsKey).Select(c => (IReadOnlyList<MarketCandle>)_series[c]).ToList();
        var crowd = Count(decision, present);
        if (crowd.Coins < _universe.Count * 0.8 && now - decision < Fallback)
        {
            return;
        }

        _book.Publish(crowd);
        _logger.LogInformation(
            "Compression crowding {At:u}: base signal fired on {Fired} of {Coins} coins (limit {Limit}). No orders were sent.",
            decision, crowd.Fired, crowd.Coins, ObservationStrategies.CompressionMaxCrowd);
    }

    private async Task<IReadOnlyList<string>> LoadUniverseAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var contracts = await _catalog.GetDiscoveredAsync(cancellationToken);
        var names = contracts
            .Select(row => row.Symbol)
            .Where(CrossSectionMath.AcceptedName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var eligible = new ConcurrentBag<string>();
        var floor = ObservationStrategies.UniverseMinMedianQuoteVolume * PrefilterShare;
        await Parallel.ForEachAsync(
            names,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (symbol, token) =>
            {
                try
                {
                    var days = await _market.GetClosedKlinesAsync(symbol, Timeframe.OneDay, ObservationStrategies.UniverseDays + 2, token);
                    if (TopTraderRankWorker.MedianDailyQuote(days, now) >= floor)
                    {
                        eligible.Add(symbol);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Daily klines skipped for {Symbol}", symbol);
                }
            });
        return eligible.Order(StringComparer.Ordinal).ToList();
    }

    private async Task RefreshSeriesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (var stale in _series.Keys.Where(k => !_universe.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList())
        {
            _series.TryRemove(stale, out _);
        }

        await Parallel.ForEachAsync(
            _universe,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (symbol, token) =>
            {
                try
                {
                    var known = _series.TryGetValue(symbol, out var rows) ? rows : null;
                    if (known is { Count: > 0 } && known[^1].CloseTime.AddMilliseconds(1) >= DecisionClose(now))
                    {
                        return;
                    }

                    var missing = known is { Count: > 0 }
                        ? (int)Math.Ceiling((now - known[^1].CloseTime).TotalHours) + 2
                        : ObservationStrategies.HistoryBars;
                    var fresh = await _market.GetClosedKlinesAsync(symbol, Timeframe.OneHour, Math.Min(missing, ObservationStrategies.HistoryBars), token);
                    _series[symbol] = Merge(known, fresh, now);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Hourly klines skipped for {Symbol}", symbol);
                }
            });
    }

    /// <summary>Union by open time (fresh wins), closed bars only, newest <see cref="ObservationStrategies.HistoryBars"/> kept.</summary>
    public static List<MarketCandle> Merge(IReadOnlyList<MarketCandle>? known, IReadOnlyList<MarketCandle> fresh, DateTimeOffset now) =>
        (known ?? [])
            .Concat(fresh)
            .Where(c => c.CloseTime < now)
            .GroupBy(c => c.OpenTime)
            .Select(g => g.Last())
            .OrderBy(c => c.OpenTime)
            .TakeLast(ObservationStrategies.HistoryBars)
            .ToList();
}
