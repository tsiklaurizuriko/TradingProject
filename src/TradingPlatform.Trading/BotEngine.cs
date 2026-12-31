using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingPlatform.Application.Abstractions;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Abstractions.MarketData;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Balances;
using TradingPlatform.Domain.Bots;
using TradingPlatform.Domain.Errors;
using TradingPlatform.Domain.Market;
using TradingPlatform.Domain.Orders;
using TradingPlatform.Domain.Positions;
using TradingPlatform.Domain.Risk;
using TradingPlatform.Domain.Signals;
using TradingPlatform.Domain.Trades;
using TradingPlatform.Domain.Trading;
using TradingPlatform.Research;
using TradingPlatform.Risk;
using TradingPlatform.Strategies.Engine;
using TradingPlatform.Strategies.Indicators;
using ExecutionFill = TradingPlatform.Domain.Orders.Execution;

namespace TradingPlatform.Trading;

public sealed partial class BotEngine : IBotEngine
{
    private readonly ITradingStore _store;
    private readonly IPublicMarketDataClient _market;
    private readonly IMarketDataCache _cache;
    private readonly IStrategyEngine _strategy;
    private readonly StrategyDefinitionValidator _validator;
    private readonly IRiskEngine _risk;
    private readonly IExchangeConnectorFactory _connectors;
    private readonly ILiveAccountCache _live;
    private readonly ITradingRealtimePublisher _publisher;
    private readonly IClock _clock;
    private readonly ICorrelationIdAccessor _correlation;
    private readonly TradingOptions _options;
    private readonly LiveIsolatedReconciler _reconcile;
    private readonly ReconciliationState _reconciliation;
    private readonly ILogger<BotEngine> _logger;
    private readonly IExchangeAccountService? _accounts;
    private readonly IExchangeCredentialStore? _credentials;
    private readonly BotCycleState _state;
    private readonly TopTraderRankBook _topTraderRanks;
    private readonly CompressionCrowdBook _compressionCrowds;
    private readonly Dictionary<string, Symbol?> _cycleSymbols = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _cycleUnpriced = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _publishedSymbols = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _storedCandles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, HashSet<string>> _strategySlots = new();
    private readonly Dictionary<string, StrategyMarketInputs> _cycleMarketInputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _cyclePriceAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _outsideBook = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<string, FuturesBookTicker>? _cycleBook;

    public BotEngine(
        ITradingStore store,
        IPublicMarketDataClient market,
        IMarketDataCache cache,
        IStrategyEngine strategy,
        StrategyDefinitionValidator validator,
        IRiskEngine risk,
        IExchangeConnectorFactory connectors,
        ILiveAccountCache live,
        ITradingRealtimePublisher publisher,
        IClock clock,
        ICorrelationIdAccessor correlation,
        IOptions<TradingOptions> options,
        LiveIsolatedReconciler reconcile,
        ILogger<BotEngine> logger,
        IExchangeAccountService? accounts = null,
        ReconciliationState? reconciliation = null,
        BotCycleState? cycleState = null,
        TopTraderRankBook? topTraderRanks = null,
        CompressionCrowdBook? compressionCrowds = null,
        IExchangeCredentialStore? credentials = null)
    {
        _credentials = credentials;
        _state = cycleState ?? new BotCycleState();
        _topTraderRanks = topTraderRanks ?? new TopTraderRankBook();
        _compressionCrowds = compressionCrowds ?? new CompressionCrowdBook();
        _store = store;
        _market = market;
        _cache = cache;
        _strategy = strategy;
        _validator = validator;
        _risk = risk;
        _connectors = connectors;
        _live = live;
        _publisher = publisher;
        _clock = clock;
        _correlation = correlation;
        _options = options.Value;
        _reconcile = reconcile;
        _reconciliation = reconciliation ?? new ReconciliationState();
        _logger = logger;
        _accounts = accounts;
    }

    public async Task EvaluateRunningBotsAsync(CancellationToken cancellationToken = default)
    {
        _state.BeginCycle();
        try
        {
            await RefreshLiveIsolatedBookAsync(cancellationToken);
            await _reconcile.ReconcileAsync(cancellationToken);
            await RecoverUnresolvedOrdersAsync(cancellationToken);
            if (_options.KillSwitchEnabled)
            {
                await _store.StopAllRunningBotsAsync("Kill switch is active.", cancellationToken);
                await _store.SaveChangesAsync(cancellationToken);
                return;
            }
            var bots = await _store.GetRunningBotsAsync(cancellationToken);
            _cycleBook = null;
            await RecordLiveEquityAsync(bots, cancellationToken);
            await HandOffStoppedSnapshotsAsync(cancellationToken);
            await LoadOutsideBookAsync(cancellationToken);
            await WatchUnattendedLivePositionsAsync(bots, cancellationToken);
            var cycleKlines = new Dictionary<string, IReadOnlyList<MarketCandle>>(StringComparer.OrdinalIgnoreCase);
            var cyclePrices = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            var cycleFilters = await LoadCycleFiltersAsync(cancellationToken);
            await ProtectOpenPositionsAsync(bots, cycleFilters, cancellationToken);
            var book = (await _store.GetOpenPositionsForModeAsync(TradingMode.Live, cancellationToken)).ToList();
            await RebuildStrategySlotsAsync(bots, book, cancellationToken);
            _cycleSymbols.Clear();
            _cycleUnpriced.Clear();
            _publishedSymbols.Clear();
            _storedCandles.Clear();
            _cycleMarketInputs.Clear();
            _cyclePriceAt.Clear();
            var due = SelectDueBots(bots, book);
            var cycleStarted = System.Diagnostics.Stopwatch.StartNew();
            await PrefetchDueMarketAsync(due, cycleKlines, cyclePrices, cancellationToken);
            var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var maxReconcileAge = TimeSpan.FromSeconds(Math.Max(1, _options.ReconciliationMaxAgeSeconds));
            var lastReconcileAttempt = _clock.UtcNow;
            foreach (var bot in due)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_reconciliation.IsFresh(_clock.UtcNow, maxReconcileAge)
                    && _clock.UtcNow - lastReconcileAttempt >= TimeSpan.FromSeconds(20))
                {
                    lastReconcileAttempt = _clock.UtcNow;
                    await RefreshLiveIsolatedBookAsync(cancellationToken);
                    await _reconcile.ReconcileAsync(cancellationToken);
                    await LoadOutsideBookAsync(cancellationToken);
                    await ProtectOpenPositionsAsync(bots, cycleFilters, cancellationToken);
                    var refreshed = (await _store.GetOpenPositionsForModeAsync(TradingMode.Live, cancellationToken)).ToList();
                    book.Clear();
                    book.AddRange(refreshed);
                    await RebuildStrategySlotsAsync(bots, book, cancellationToken);
                }

                try
                {
                    await EvaluateBotAsync(bot, bots, book, cycleKlines, cyclePrices, cycleFilters, claimed, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Bot {BotId} cycle failed", bot.Id);
                    bot.LastError = ex.Message;
                }
            }

            await _store.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Bot cycle evaluated {Due} of {Running} running bots in {ElapsedMs} ms.",
                due.Count,
                bots.Count,
                cycleStarted.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
    }

    private async Task<FuturesBookTicker?> BookTickerAsync(string symbol, CancellationToken cancellationToken)
    {
        if (_cycleBook is null)
        {
            try
            {
                _cycleBook = (await _market.GetBookTickersAsync(cancellationToken))
                    .GroupBy(row => row.Symbol, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Book tickers unavailable this cycle");
                _cycleBook = new Dictionary<string, FuturesBookTicker>(StringComparer.OrdinalIgnoreCase);
            }
        }

        return _cycleBook.TryGetValue(symbol, out var row) ? row : null;
    }

    private async Task RefreshLiveIsolatedBookAsync(CancellationToken cancellationToken)
    {
        if (_accounts is null)
        {
            return;
        }

        var current = _live.Current;
        if (current.UpdatedAt is { } at && DateTimeOffset.UtcNow - at < TimeSpan.FromSeconds(15))
        {
            return;
        }

        try
        {
            await _accounts.GetStatusAsync(Guid.Empty, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "LIVE Isolated snapshot skipped this cycle");
        }
    }

    private static string CycleKlineKey(string symbol, Timeframe timeframe) =>
        $"{symbol.ToUpperInvariant()}|{timeframe}";

    private async Task<IReadOnlyList<MarketCandle>> GetCycleKlinesAsync(
        string symbol,
        Timeframe timeframe,
        Dictionary<string, IReadOnlyList<MarketCandle>> cycleKlines,
        CancellationToken cancellationToken,
        int? limit = null)
    {
        var key = limit is null ? CycleKlineKey(symbol, timeframe) : $"{CycleKlineKey(symbol, timeframe)}|{limit}";
        if (cycleKlines.TryGetValue(key, out var hit))
        {
            return hit;
        }

        var candles = await _market.GetClosedKlinesAsync(symbol, timeframe, limit ?? _options.KlineLimit, cancellationToken);
        cycleKlines[key] = candles;
        return candles;
    }

    private async Task<(decimal Price, bool Tradable)> GetCycleLastPriceAsync(
        string symbol,
        IReadOnlyList<MarketCandle> candles,
        Dictionary<string, decimal> cyclePrices,
        CancellationToken cancellationToken)
    {
        if (cyclePrices.TryGetValue(symbol, out var hit))
        {
            return (hit, !_cycleUnpriced.Contains(symbol));
        }

        var tradable = true;
        decimal lastPrice;
        try
        {
            lastPrice = await _market.GetLastPriceAsync(symbol, cancellationToken);
            if (lastPrice > 0m)
            {
                _cyclePriceAt[symbol] = _clock.UtcNow;
            }
        }
        catch (SymbolPriceUnavailableException) when (candles.Count == 0)
        {
            throw;
        }
        catch (SymbolPriceUnavailableException)
        {
            tradable = false;
            _cycleUnpriced.Add(symbol);
            lastPrice = candles[^1].Close;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) when (candles.Count > 0)
        {
            lastPrice = candles[^1].Close;
        }

        if (lastPrice <= 0m && candles.Count > 0)
        {
            lastPrice = candles[^1].Close;
        }

        cyclePrices[symbol] = lastPrice;
        return (lastPrice, tradable);
    }

    private async Task<Dictionary<string, RankedUsdtSpotSymbol>> LoadCycleFiltersAsync(CancellationToken cancellationToken)
    {
        var filters = new Dictionary<string, RankedUsdtSpotSymbol>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var row in await _market.GetUsdtUniverseAsync(cancellationToken))
            {
                filters[row.Symbol] = row;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "USD-M exchange filters were not refreshed this cycle.");
        }

        return filters;
    }

    private async Task<Symbol?> ResolveSymbolFiltersAsync(
        string name,
        IReadOnlyDictionary<string, RankedUsdtSpotSymbol>? cycleFilters,
        CancellationToken cancellationToken)
    {
        Symbol? stored;
        if (_cycleSymbols.TryGetValue(name, out var cachedSymbol))
        {
            stored = cachedSymbol;
        }
        else
        {
            stored = await _store.GetSymbolAsync(name, cancellationToken);
            _cycleSymbols[name] = stored;
        }
        RankedUsdtSpotSymbol? ranked = null;
        if (cycleFilters is not null)
        {
            cycleFilters.TryGetValue(name, out ranked);
        }
        else
        {
            try
            {
                ranked = (await _market.GetUsdtUniverseAsync(cancellationToken))
                    .FirstOrDefault(row => string.Equals(row.Symbol, name, StringComparison.OrdinalIgnoreCase));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not refresh exchange filters for {Symbol}", name);
            }
        }

        if (ranked is null)
        {
            return stored;
        }

        if (stored is not null
            && stored.TickSize == ranked.TickSize
            && stored.StepSize == ranked.StepSize
            && stored.MinQuantity == ranked.MinQuantity
            && stored.MinNotional == ranked.MinNotional
            && stored.PricePrecision == ranked.PricePrecision
            && stored.QuantityPrecision == ranked.QuantityPrecision)
        {
            return stored;
        }

        var upserted = await _store.UpsertSymbolAsync(
            ranked.Symbol,
            ranked.BaseAsset,
            ranked.QuoteAsset,
            ranked.TickSize,
            ranked.StepSize,
            ranked.MinQuantity,
            ranked.MinNotional,
            ranked.PricePrecision,
            ranked.QuantityPrecision,
            cancellationToken);
        _cycleSymbols[name] = upserted;
        return upserted;
    }

    private List<Bot> SelectDueBots(IReadOnlyList<Bot> running, IReadOnlyList<Position> book)
    {
        var due = new List<Bot>();
        var now = _clock.UtcNow;
        var liveBook = _live.Current.OpenPositions;
        var liveAuth = IsolatedOccupancy.HasFreshFuturesBook(_live.Current);
        foreach (var bot in running)
        {
            if (bot.Status is not BotStatus.Running)
            {
                continue;
            }

            if (bot.Mode != TradingMode.Live)
            {
                due.Add(bot);
                continue;
            }

            var position = FindOpenPosition(book, bot);
            var liveOrders = liveAuth ? _live.Current.OpenOrders : null;
            var coinOpen = IsolatedOccupancy.IsCoinBusy(bot.Symbol, book, liveBook, liveOrders, liveAuth, now);
            if (position is null && _outsideBook.Contains(IsolatedOccupancy.CoinKey(bot.Symbol)))
            {
                bot.LastError = ExternalBook.StandDown;
                continue;
            }

            if (position is null && coinOpen)
            {
                var owner = IsolatedOccupancy.PickLiveOwner(bot.Symbol, running, book, bot.Mode);
                bot.LastError = owner is null
                    ? $"Isolated {bot.Symbol} is already occupied. This bot will not enter."
                    : $"Isolated {bot.Symbol} is occupied by {owner.Name}. This bot will not enter.";
                continue;
            }

            if (position is null && !coinOpen && StrategySlotsFull(bot))
            {
                var cap = bot.RiskProfile?.MaxSimultaneousPositions ?? 0;
                bot.LastError = cap > 0
                    ? $"This strategy already has {cap} open. Waiting for one to close."
                    : "This strategy already has its open positions. Waiting for one to close.";
                continue;
            }

            if (position is null && !coinOpen && !FlatCandleIsDue(bot, now))
            {
                continue;
            }

            due.Add(bot);
        }

        return due;
    }

    private bool FlatCandleIsDue(Bot bot, DateTimeOffset now)
    {
        return BotCycleSchedule.FlatCandleDue(now, bot.Timeframe, _state.FlatCandleDecided(bot.Id));
    }

    private void RememberFlatCandle(Bot bot, IReadOnlyList<MarketCandle> candles)
    {
        if (candles.Count == 0)
        {
            return;
        }

        _state.SetFlatCandleDecided(bot.Id, candles[^1].CloseTime);
    }

    private static Position? FindOpenPosition(IReadOnlyList<Position> book, Bot bot) =>
        book.FirstOrDefault(row =>
            row.BotId == bot.Id
            && row.Quantity > 0m
            && row.ClosedAt == null
            && string.Equals(row.Symbol, bot.Symbol, StringComparison.OrdinalIgnoreCase));

    private async Task<StrategyMarketInputs> CycleMarketInputsAsync(
        string templateKey,
        string symbol,
        Timeframe timeframe,
        IReadOnlyList<MarketCandle> candles,
        CancellationToken cancellationToken)
    {
        if (!StrategyMarketContext.NeedsAny(templateKey) || candles.Count == 0)
        {
            return StrategyMarketInputs.None;
        }

        var key = $"{symbol}|{timeframe}|{StrategyTemplateKeys.CanonicalId(templateKey)}|{candles[^1].CloseTime.UtcTicks}";
        if (_cycleMarketInputs.TryGetValue(key, out var hit))
        {
            return hit;
        }

        var inputs = await StrategyMarketContext.LoadAsync(_market, templateKey, symbol, timeframe, candles, cancellationToken);
        _cycleMarketInputs[key] = inputs;
        return inputs;
    }

    private int? SpecialKlineLimit(Bot bot) =>
        TemplateKey(bot) is StrategyTemplateKeys.TsMomentum285 or StrategyTemplateKeys.BtcDailyMax10 ? 500
        : StrategyTemplateKeys.LocksStrategyStop(TemplateKey(bot)) ? 500
        : StrategyTemplateKeys.CanonicalId(TemplateKey(bot)) == StrategyTemplateKeys.ImpulseCatch ? RefactoredStrategyEvaluator.Pump.HistoryBars
        : StrategyTemplateKeys.IsObservation(TemplateKey(bot)) ? ObservationStrategies.HistoryBars
        : StrategyTemplateKeys.CanonicalId(TemplateKey(bot)) == StrategyTemplateKeys.MomentumRelativeStrengthNew ? 1500
        : StrategyTemplateKeys.IsProductionNew(TemplateKey(bot)) ? 500
        : null;

    private async Task PrefetchDueMarketAsync(
        IReadOnlyList<Bot> due,
        Dictionary<string, IReadOnlyList<MarketCandle>> cycleKlines,
        Dictionary<string, decimal> cyclePrices,
        CancellationToken cancellationToken)
    {
        var plans = new List<(string Symbol, Timeframe Timeframe, int? Limit, string Key)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var bot in due)
        {
            if (bot.Mode != TradingMode.Live || bot.Status is not BotStatus.Running)
            {
                continue;
            }

            AddKlinePlan(plans, seen, bot.Symbol, bot.Timeframe, SpecialKlineLimit(bot));
            if (StrategyTemplateKeys.IsNearMiss(TemplateKey(bot)))
            {
                foreach (var timeframe in new[]
                {
                    Timeframe.OneMinute,
                    Timeframe.ThreeMinutes,
                    Timeframe.FiveMinutes,
                    Timeframe.FifteenMinutes,
                    Timeframe.OneHour
                })
                {
                    AddKlinePlan(plans, seen, bot.Symbol, timeframe, 500);
                }
            }
        }

        var fetched = new System.Collections.Concurrent.ConcurrentBag<(string Key, IReadOnlyList<MarketCandle> Candles)>();
        await Parallel.ForEachAsync(
            plans,
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken },
            async (plan, token) =>
            {
                if (TryFreshCachedKlines(plan.Symbol, plan.Timeframe, plan.Limit ?? _options.KlineLimit, out var cached))
                {
                    fetched.Add((plan.Key, cached));
                    return;
                }

                var candles = await _market.GetClosedKlinesAsync(
                    plan.Symbol,
                    plan.Timeframe,
                    plan.Limit ?? _options.KlineLimit,
                    token);
                fetched.Add((plan.Key, candles));
            });
        foreach (var row in fetched)
        {
            cycleKlines[row.Key] = row.Candles;
        }

        try
        {
            var prices = await _market.GetLastPricesAsync(cancellationToken);
            foreach (var plan in plans)
            {
                if (prices.TryGetValue(plan.Symbol, out var price) && price > 0m)
                {
                    cyclePrices[plan.Symbol] = price;
                    _cyclePriceAt[plan.Symbol] = _clock.UtcNow;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Bulk last-price snapshot was unavailable. Due coins will use a single-coin price.");
        }
    }

    private static void AddKlinePlan(
        List<(string Symbol, Timeframe Timeframe, int? Limit, string Key)> plans,
        HashSet<string> seen,
        string symbol,
        Timeframe timeframe,
        int? limit)
    {
        var key = limit is null ? CycleKlineKey(symbol, timeframe) : $"{CycleKlineKey(symbol, timeframe)}|{limit}";
        if (!seen.Add(key))
        {
            return;
        }

        plans.Add((symbol, timeframe, limit, key));
    }

    private bool TryFreshCachedKlines(
        string symbol,
        Timeframe timeframe,
        int limit,
        out IReadOnlyList<MarketCandle> candles)
    {
        candles = _cache.GetKlines(symbol, timeframe);
        if (candles.Count < limit || candles.Count == 0)
        {
            return false;
        }

        var freshUntil = candles[^1].CloseTime + timeframe.ToDuration();
        return _clock.UtcNow < freshUntil;
    }

    private StrategyDefinition ParsedDefinition(Bot bot)
    {
        return _state.Definition(bot.StrategyVersionId, () => _validator.Parse(bot.StrategyVersion.DefinitionJson));
    }
}
