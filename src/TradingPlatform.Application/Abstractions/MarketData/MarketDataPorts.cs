using TradingPlatform.Domain.Market;
using TradingPlatform.Domain.Trading;

namespace TradingPlatform.Application.Abstractions.MarketData;

public sealed record RankedUsdtSpotSymbol(
    string Symbol,
    string BaseAsset,
    string QuoteAsset,
    decimal QuoteVolume,
    decimal LastPrice,
    decimal PriceChangePercent,
    decimal TickSize,
    decimal StepSize,
    decimal MinQuantity,
    decimal MinNotional,
    int PricePrecision,
    int QuantityPrecision,
    decimal HighPrice = 0,
    decimal LowPrice = 0,
    int Trades24h = 0);

public sealed record CachedTicker(string Symbol, decimal Price, DateTimeOffset Timestamp);

/// <summary>Binance answered, but this coin has no last price. Settling and delisted contracts do this.</summary>
public sealed class SymbolPriceUnavailableException : Exception
{
    public SymbolPriceUnavailableException(string symbol)
        : base($"{symbol} has no last price. The coin is not trading, so this cycle was skipped.")
    {
        Symbol = symbol;
    }

    public string Symbol { get; }
}

public interface IPublicMarketDataClient
{
    Task<IReadOnlyList<MarketCandle>> GetClosedKlinesAsync(
        string symbol,
        Timeframe timeframe,
        int limit,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MarketCandle>> GetClosedKlinesRangeAsync(
        string symbol,
        Timeframe timeframe,
        DateTimeOffset start,
        DateTimeOffset end,
        int limit,
        CancellationToken cancellationToken = default);

    Task<decimal> GetLastPriceAsync(string symbol, CancellationToken cancellationToken = default);

    /// <summary>One ticker/price call for every symbol. Weight 2, not one request per coin.</summary>
    Task<IReadOnlyDictionary<string, decimal>> GetLastPricesAsync(CancellationToken cancellationToken = default);

    /// <summary>Contracts with their 24-hour figures, up to five minutes old. Enough for filters and rounding.</summary>
    Task<IReadOnlyList<RankedUsdtSpotSymbol>> GetUsdtUniverseAsync(CancellationToken cancellationToken = default);

    /// <summary>The same list with 24-hour figures no older than <paramref name="maxAge"/>, for scans that act on the current price.</summary>
    Task<IReadOnlyList<RankedUsdtSpotSymbol>> GetUsdtUniverseAsync(TimeSpan maxAge, CancellationToken cancellationToken = default) =>
        GetUsdtUniverseAsync(cancellationToken);

    Task<IReadOnlyList<DiscoveredFuturesContract>> DiscoverUsdtPerpetualsAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FuturesBookTicker>> GetBookTickersAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FuturesPremiumIndex>> GetPremiumIndexAsync(CancellationToken cancellationToken = default);

    /// <summary>Last two hourly open-interest prints. Null when Binance does not return them.</summary>
    Task<(decimal? Previous, decimal? Latest)> GetOpenInterestPairAsync(string symbol, CancellationToken cancellationToken = default);

    /// <summary>Open interest about 24 hours ago and the latest hourly print. Null when the series is short.</summary>
    Task<(decimal? DayAgo, decimal? Latest)> GetOpenInterestDayAsync(string symbol, CancellationToken cancellationToken = default);

    /// <summary>Current 8-hour funding rate from the premium index. Null when the symbol is missing.</summary>
    Task<decimal?> GetLastFundingRateAsync(string symbol, CancellationToken cancellationToken = default);

    /// <summary>USD-M server clock (<c>fapi/v1/time</c>). Null when Binance does not answer.</summary>
    Task<DateTimeOffset?> GetServerTimeAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<DateTimeOffset?>(null);

    /// <summary>
    /// <c>futures/data/openInterestHist</c> rows (<c>sumOpenInterest</c> at <c>timestamp</c>) between start and end.
    /// Binance keeps about 30 days. Empty means unavailable, never zero.
    /// </summary>
    Task<IReadOnlyList<TimedValue>> GetOpenInterestHistoryAsync(
        string symbol,
        Timeframe period,
        DateTimeOffset start,
        DateTimeOffset end,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<TimedValue>>([]);

    /// <summary>Settled funding rates (<c>fapi/v1/fundingRate</c>) at <c>fundingTime</c> between start and end.</summary>
    Task<IReadOnlyList<TimedValue>> GetFundingHistoryAsync(
        string symbol,
        DateTimeOffset start,
        DateTimeOffset end,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<TimedValue>>([]);

    /// <summary>
    /// <c>futures/data/topLongShortPositionRatio</c> rows (<c>longShortRatio</c> at <c>timestamp</c>) between start and end.
    /// Binance keeps about 30 days. Empty means unavailable.
    /// </summary>
    Task<IReadOnlyList<TimedValue>> GetTopTraderPositionRatioHistoryAsync(
        string symbol,
        Timeframe period,
        DateTimeOffset start,
        DateTimeOffset end,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<TimedValue>>([]);
}

public sealed record TimedValue(DateTimeOffset Time, decimal Value);

public interface IMarketDataCache
{
    void SetTicker(string symbol, decimal price, DateTimeOffset timestamp);
    bool TryGetTicker(string symbol, out decimal price);
    IReadOnlyList<CachedTicker> GetTickers();
    void SetKlines(string symbol, Timeframe timeframe, IReadOnlyList<MarketCandle> candles);
    IReadOnlyList<MarketCandle> GetKlines(string symbol, Timeframe timeframe);
    IReadOnlyList<string> GetKlineSymbols(Timeframe timeframe);
}

public interface ITradingRealtimePublisher
{
    Task PublishTickerAsync(string symbol, decimal price, DateTimeOffset timestamp, CancellationToken cancellationToken = default);
    Task PublishOverviewAsync(CancellationToken cancellationToken = default);
    Task PublishBotAsync(Guid botId, string status, CancellationToken cancellationToken = default);
}
