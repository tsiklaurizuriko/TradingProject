using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Bots;
using TradingPlatform.Domain.Errors;
using TradingPlatform.Domain.Identity;
using TradingPlatform.Domain.Orders;
using TradingPlatform.Domain.Positions;
using TradingPlatform.Domain.Trades;
using TradingPlatform.Domain.Trading;

namespace TradingPlatform.Binance;

public sealed partial class ExchangeAccountService : IExchangeAccountService
{
    private static readonly SemaphoreSlim HistoryGate = new(1, 1);
    private static readonly TimeSpan HistoryEvery = TimeSpan.FromMinutes(4);
    private static DateTimeOffset LastHistoryUtc = DateTimeOffset.MinValue;

    private readonly IExchangeCredentialStore _store;
    private readonly ITradingStore _trading;
    private readonly BinanceSignedRestClient _signed;
    private readonly ILiveAccountCache _cache;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<ExchangeAccountService> _logger;
    private readonly TradingVenueKind _venue;

    public ExchangeAccountService(
        IExchangeCredentialStore store,
        ITradingStore trading,
        BinanceSignedRestClient signed,
        ILiveAccountCache cache,
        IServiceScopeFactory scopes,
        ILogger<ExchangeAccountService> logger,
        IOptions<TradingOptions>? options = null)
    {
        _venue = options?.Value.VenueKind ?? TradingVenueKind.Live;
        _store = store;
        _trading = trading;
        _signed = signed;
        _cache = cache;
        _scopes = scopes;
        _logger = logger;
    }

    public async Task<ExchangeConnectionDto> GetStatusAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await ResolveUser(userId, cancellationToken);
        var account = await _store.GetLiveAccountAsync(user.Id, cancellationToken);
        var keys = account is null ? null : await _store.GetAsync(account.Id, cancellationToken);
        if (keys is null)
        {
            _cache.Set(new LiveAccountSnapshot { UpdatedAt = DateTimeOffset.UtcNow });
            return new ExchangeConnectionDto(false, false, false, null, null, "No live API key saved. Nothing trades until you start one coin.");
        }

        try
        {
            var previous = _cache.Current;
            var futures = await TryFuturesAsync(keys.Value.ApiKey, keys.Value.ApiSecret, cancellationToken);
            var canTrade = futures.CanTrade;
            var (ordersOk, openOrders) = await TryOpenOrdersAsync(keys.Value.ApiKey, keys.Value.ApiSecret, cancellationToken);
            var (positionsOk, fetchedPositions, positionError) = await TryFuturesPositionsAsync(keys.Value.ApiKey, keys.Value.ApiSecret, KnownCoins(previous, openOrders), cancellationToken);
            var openPositions = positionsOk ? fetchedPositions : previous.OpenPositions;
            var hint = Hint(keys.Value.ApiKey);
            var futuresEquity = futures.Equity > 0m ? futures.Equity : futures.Wallet;
            var tradable = futures.Available;
            var spotUsdt = previous.SpotUsdt;
            var fundingUsdt = previous.FundingUsdt;
            var usdtTotal = spotUsdt + fundingUsdt + futuresEquity;
            var message = positionsOk
                ? BuildMessage(canTrade, spotUsdt, fundingUsdt, futures.Wallet, futures.Available)
                : $"Binance position book unavailable. {positionError}";

            _logger.LogInformation(
                "Binance USD-M Isolated snapshot futuresWallet={Futures} futuresFree={Free} orders={Orders} positions={Positions}",
                futures.Wallet,
                futures.Available,
                openOrders.Count,
                openPositions.Count);

            _cache.Set(new LiveAccountSnapshot
            {
                HasKeys = true,
                CanTrade = canTrade,
                ApiKeyHint = hint,
                UsdtFree = tradable,
                SpotUsdt = spotUsdt,
                FundingUsdt = fundingUsdt,
                FuturesUsdt = futures.Wallet,
                FuturesEquity = futuresEquity,
                Message = message,
                Holdings = previous.Holdings,
                OpenOrders = openOrders,
                OpenOrdersFresh = ordersOk,
                OpenPositions = openPositions,
                FuturesBookFresh = positionsOk,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            try
            {
                await PersistOpenLedgerAsync(openOrders, openPositions, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Live Isolated open-order persist failed");
            }

            var forceHistory = positionsOk && await HasClosedSnapshotAsync(openPositions, cancellationToken);
            QueueHistoryPersist(keys.Value.ApiKey, keys.Value.ApiSecret, openPositions, forceHistory);
            return new ExchangeConnectionDto(
                true,
                canTrade,
                canTrade,
                hint,
                tradable,
                message,
                spotUsdt,
                fundingUsdt,
                futures.Wallet,
                usdtTotal);
        }
        catch (Exception ex)
        {
            var previous = _cache.Current;
            _logger.LogWarning(ex, "Binance live account read failed");
            _cache.Set(new LiveAccountSnapshot
            {
                HasKeys = true,
                CanTrade = previous.CanTrade,
                ApiKeyHint = Hint(keys.Value.ApiKey),
                UsdtFree = previous.UsdtFree,
                SpotUsdt = previous.SpotUsdt,
                FundingUsdt = previous.FundingUsdt,
                FuturesUsdt = previous.FuturesUsdt,
                FuturesEquity = previous.FuturesEquity,
                Message = ex.Message,
                Holdings = previous.Holdings,
                OpenOrders = previous.OpenOrders,
                OpenOrdersFresh = false,
                OpenPositions = previous.OpenPositions,
                FuturesBookFresh = false,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            return new ExchangeConnectionDto(
                true,
                false,
                false,
                Hint(keys.Value.ApiKey),
                previous.UsdtFree,
                ex.Message,
                previous.SpotUsdt,
                previous.FundingUsdt,
                previous.FuturesUsdt,
                previous.SpotUsdt + previous.FundingUsdt + (previous.FuturesEquity > 0m ? previous.FuturesEquity : previous.FuturesUsdt));
        }
    }

    public async Task<ExchangeConnectionDto> SaveLiveKeysAsync(Guid userId, string apiKey, string apiSecret, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(apiSecret))
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "API key and secret are required.");
        }

        var accountJson = _venue == TradingVenueKind.Testnet
            ? await _signed.GetFuturesAccountAsync(apiKey.Trim(), apiSecret.Trim(), cancellationToken)
            : await _signed.GetAccountAsync(apiKey.Trim(), apiSecret.Trim(), cancellationToken);
        var canTrade = accountJson.ValueKind == JsonValueKind.Object
            && accountJson.TryGetProperty("canTrade", out var trade)
            && trade.GetBoolean();
        if (!canTrade)
        {
            throw new DomainException(ErrorCodes.LiveTradingDisabled, "This Binance key cannot trade. Enable Spot trading and leave withdraw off.");
        }

        var user = await ResolveUser(userId, cancellationToken);
        var account = await _store.GetOrCreateLiveAccountAsync(user.Id, cancellationToken);
        await _store.StoreAsync(account.Id, apiKey, apiSecret, cancellationToken);
        return await GetStatusAsync(user.Id, cancellationToken);
    }

    private async Task<User> ResolveUser(Guid userId, CancellationToken cancellationToken)
    {
        return userId == Guid.Empty
            ? await _trading.GetFirstAdminAsync(cancellationToken)
            : await _trading.GetUserAsync(userId, cancellationToken) ?? await _trading.GetFirstAdminAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<LiveHolding>> TryFundingAsync(string apiKey, string apiSecret, CancellationToken cancellationToken)
    {
        try
        {
            var json = await _signed.GetFundingAssetsAsync(apiKey, apiSecret, cancellationToken);
            return HoldingsFromArray(json, "free", "locked");
        }
        catch (Exception ex)
        {
            _logger.LogInformation("Funding wallet skipped: {Message}", ex.Message);
            return [];
        }
    }

    private async Task<(decimal Available, decimal Wallet, decimal Equity, bool CanTrade)> TryFuturesAsync(string apiKey, string apiSecret, CancellationToken cancellationToken)
    {
        try
        {
            var json = await _signed.GetFuturesAccountAsync(apiKey, apiSecret, cancellationToken);
            if (json.ValueKind != JsonValueKind.Object)
            {
                return (0m, 0m, 0m, false);
            }

            var canTrade = !json.TryGetProperty("canTrade", out var trade) || trade.GetBoolean();
            var available = 0m;
            var wallet = 0m;
            var equity = 0m;
            if (json.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in assets.EnumerateArray())
                {
                    if (!row.TryGetProperty("asset", out var asset) || !IsUsdt(asset.GetString()))
                    {
                        continue;
                    }

                    available = row.TryGetProperty("availableBalance", out var free) ? ParseDecimal(free) : 0m;
                    wallet = row.TryGetProperty("walletBalance", out var bal)
                        ? ParseDecimal(bal)
                        : row.TryGetProperty("balance", out var balance)
                            ? ParseDecimal(balance)
                            : available;
                    var margin = row.TryGetProperty("marginBalance", out var marginEl) ? ParseDecimal(marginEl) : 0m;
                    var pnl = row.TryGetProperty("unrealizedProfit", out var pnlEl) ? ParseDecimal(pnlEl) : 0m;
                    equity = margin > 0m ? margin : wallet + pnl;
                    break;
                }
            }

            if (wallet == 0m && equity == 0m)
            {
                available = json.TryGetProperty("availableBalance", out var avail) ? ParseDecimal(avail) : 0m;
                wallet = json.TryGetProperty("totalWalletBalance", out var total) ? ParseDecimal(total) : available;
                equity = json.TryGetProperty("totalMarginBalance", out var accountMargin) ? ParseDecimal(accountMargin) : wallet;
            }

            return (available, wallet, equity > 0m ? equity : wallet, canTrade);
        }
        catch (Exception ex)
        {
            _logger.LogInformation("USD-M futures wallet skipped: {Message}", ex.Message);
        }

        return (0m, 0m, 0m, false);
    }

    private async Task<(bool Ok, IReadOnlyList<LiveOpenOrder> Rows)> TryOpenOrdersAsync(string apiKey, string apiSecret, CancellationToken cancellationToken)
    {
        var ok = true;
        var list = new List<LiveOpenOrder>();
        try
        {
            list.AddRange(ParseOrders(await _signed.GetFuturesOpenOrdersAsync(apiKey, apiSecret, cancellationToken), "Futures"));
        }
        catch (Exception ex)
        {
            ok = false;
            _logger.LogWarning("Futures open orders could not be read: {Message}", ex.Message);
        }

        try
        {
            list.AddRange(ParseAlgoOrders(await _signed.GetFuturesOpenAlgoOrdersAsync(apiKey, apiSecret, cancellationToken)));
        }
        catch (Exception ex)
        {
            ok = false;
            _logger.LogWarning("Futures open algo orders could not be read: {Message}", ex.Message);
        }

        return (ok, list);
    }

    private async Task<(bool Ok, IReadOnlyList<LiveOpenPosition> Rows, string? Error)> TryFuturesPositionsAsync(
        string apiKey,
        string apiSecret,
        IReadOnlyCollection<string> knownCoins,
        CancellationToken cancellationToken)
    {
        string? error = null;
        foreach (var version in new[] { "v3", "v2" })
        {
            try
            {
                var json = version == "v3"
                    ? await _signed.GetFuturesPositionsAsync(apiKey, apiSecret, cancellationToken)
                    : await _signed.GetFuturesPositionsV2Async(apiKey, apiSecret, cancellationToken);
                if (TryReadOpenPositions(json, out var rows))
                {
                    return (true, rows, null);
                }

                error = "Binance position book was not a list.";
            }
            catch (Exception ex)
            {
                error = ex.Message;
                _logger.LogInformation("Futures positions {Version} skipped: {Message}", version, ex.Message);
            }
        }

        var symbols = (await _trading.GetOpenPositionsForModeAsync(TradingMode.Live, cancellationToken))
            .Where(row => row.Quantity > 0m && row.ClosedAt is null)
            .Select(row => row.Symbol.Trim().ToUpperInvariant())
            .Concat(knownCoins)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (symbols.Count == 0)
        {
            return (false, [], error ?? "Binance position book was not readable.");
        }

        var confirmed = new List<LiveOpenPosition>();
        foreach (var symbol in symbols)
        {
            try
            {
                var json = await _signed.GetFuturesPositionsAsync(apiKey, apiSecret, cancellationToken, symbol);
                if (!TryReadOpenPositions(json, out var rows))
                {
                    return (false, [], error ?? $"Binance position book for {symbol} was not a list.");
                }

                confirmed.AddRange(rows);
            }
            catch (Exception ex)
            {
                _logger.LogInformation("Futures position {Symbol} skipped: {Message}", symbol, ex.Message);
                return (false, [], ex.Message);
            }
        }

        return (true, confirmed, null);
    }

    /// <summary>
    /// Coins a coin-by-coin read must ask for besides the bot rows. News, pump, funding and hand positions have no
    /// bot row, and leaving them out would report them as closed.
    /// </summary>
    internal static IReadOnlyCollection<string> KnownCoins(LiveAccountSnapshot previous, IReadOnlyList<LiveOpenOrder> openOrders) =>
        previous.OpenPositions.Where(row => row.Quantity > 0m).Select(row => row.Symbol)
            .Concat(openOrders.Select(row => row.Symbol))
            .Where(symbol => !string.IsNullOrWhiteSpace(symbol))
            .Select(symbol => symbol.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static bool TryReadOpenPositions(JsonElement json, out IReadOnlyList<LiveOpenPosition> rows)
    {
        if (json.ValueKind == JsonValueKind.Array)
        {
            rows = ReadOpenPositions(json);
            return true;
        }

        if (json.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in new[] { "positions", "data" })
            {
                if (json.TryGetProperty(name, out var nested) && nested.ValueKind == JsonValueKind.Array)
                {
                    rows = ReadOpenPositions(nested);
                    return true;
                }
            }

            if (json.TryGetProperty("symbol", out _) && json.TryGetProperty("positionAmt", out _))
            {
                rows = ReadOpenPositions(json);
                return true;
            }
        }

        rows = [];
        return false;
    }

    private static IReadOnlyList<LiveOpenPosition> ReadOpenPositions(JsonElement json)
    {
        var list = new List<LiveOpenPosition>();
        if (json.ValueKind == JsonValueKind.Object)
        {
            AddOpenPosition(list, json);
            return list;
        }

        if (json.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var row in json.EnumerateArray())
        {
            AddOpenPosition(list, row);
        }

        return list;
    }

    private static void AddOpenPosition(List<LiveOpenPosition> list, JsonElement row)
    {
        var amount = ParseDecimal(row, "positionAmt");
        if (amount == 0m)
        {
            return;
        }

        var symbol = row.TryGetProperty("symbol", out var symbolEl) ? symbolEl.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(symbol))
        {
            return;
        }

        var wallet = ParseDecimal(row, "isolatedWallet");
        list.Add(new LiveOpenPosition(
            symbol,
            amount > 0m ? "Long" : "Short",
            Math.Abs(amount),
            ParseDecimal(row, "entryPrice"),
            ParseDecimal(row, "markPrice"),
            ParseDecimal(row, "unRealizedProfit"),
            "Futures",
            ParseDecimal(row, "leverage"),
            wallet > 0m ? wallet : ParseDecimal(row, "isolatedMargin"),
            ParseDecimal(row, "liquidationPrice")));
    }

    private async Task<bool> HasClosedSnapshotAsync(
        IReadOnlyList<LiveOpenPosition> openPositions,
        CancellationToken cancellationToken)
    {
        var live = openPositions
            .Where(row => row.Quantity > 0m)
            .Select(row => row.Symbol.Trim().ToUpperInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var book = await _trading.GetOpenPositionsForModeAsync(TradingMode.Live, cancellationToken);
        return book.Any(row =>
            row.Quantity > 0m
            && row.ClosedAt is null
            && !live.Contains(row.Symbol.Trim().ToUpperInvariant()));
    }

}
