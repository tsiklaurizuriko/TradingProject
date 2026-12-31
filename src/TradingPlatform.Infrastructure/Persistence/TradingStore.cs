using Microsoft.EntityFrameworkCore;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Backtesting;
using TradingPlatform.Domain.Balances;
using TradingPlatform.Domain.Bots;
using TradingPlatform.Domain.Exchanges;
using TradingPlatform.Domain.Identity;
using TradingPlatform.Domain.Market;
using TradingPlatform.Domain.Operations;
using TradingPlatform.Domain.Orders;
using TradingPlatform.Domain.Positions;
using TradingPlatform.Domain.Risk;
using TradingPlatform.Domain.Signals;
using TradingPlatform.Domain.Strategies;
using TradingPlatform.Domain.Errors;
using TradingPlatform.Domain.Trades;
using TradingPlatform.Domain.Trading;
using TradingPlatform.Infrastructure.Persistence;

namespace TradingPlatform.Infrastructure.Persistence;

public sealed class TradingStore : ITradingStore
{
    private readonly TradingDbContext _db;

    public TradingStore(TradingDbContext db)
    {
        _db = db;
    }

    public async Task<User> GetFirstAdminAsync(CancellationToken cancellationToken = default) =>
        await _db.Users.OrderBy(u => u.CreatedAt).FirstAsync(cancellationToken);

    public Task<User?> GetUserAsync(Guid userId, CancellationToken cancellationToken = default) =>
        _db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);

    public async Task<IReadOnlyList<Bot>> GetRunningBotsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await BotsWithGraph().Where(b => b.Status == BotStatus.Running && !b.IsNotActive).ToListAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
    }

    public async Task<IReadOnlyList<Bot>> GetRunningLiveBotsAsync(CancellationToken cancellationToken = default) =>
        await _db.Bots
            .Where(bot => bot.Status == BotStatus.Running && bot.Mode == TradingMode.Live)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<LiveBotSlot>> GetRunningLiveSlotsAsync(CancellationToken cancellationToken = default)
    {
        var bots = await _db.Bots.AsNoTracking()
            .Where(bot => bot.Status == BotStatus.Running && bot.Mode == TradingMode.Live)
            .Select(bot => new
            {
                bot.Id,
                bot.Symbol,
                bot.StrategyVersionId,
                bot.RiskProfileId,
                bot.StartedAt
            })
            .ToListAsync(cancellationToken);
        var versionIds = bots.Select(bot => bot.StrategyVersionId).Distinct().ToList();
        var versions = await _db.StrategyVersions.AsNoTracking()
            .Where(version => versionIds.Contains(version.Id))
            .Select(version => new { version.Id, version.StrategyId })
            .ToListAsync(cancellationToken);
        var riskIds = bots.Select(bot => bot.RiskProfileId).Where(id => id != Guid.Empty).Distinct().ToList();
        var risks = await _db.RiskProfiles.IgnoreQueryFilters().AsNoTracking()
            .Where(risk => riskIds.Contains(risk.Id))
            .Select(risk => new { risk.Id, risk.MaxSimultaneousPositions })
            .ToListAsync(cancellationToken);
        var versionMap = versions.ToDictionary(version => version.Id, version => version.StrategyId);
        var riskMap = risks.ToDictionary(risk => risk.Id, risk => risk.MaxSimultaneousPositions);
        return bots
            .Select(bot => new LiveBotSlot(
                bot.Id,
                bot.Symbol,
                versionMap.GetValueOrDefault(bot.StrategyVersionId),
                riskMap.GetValueOrDefault(bot.RiskProfileId),
                bot.StartedAt))
            .ToList();
    }

    public async Task<IReadOnlyList<StrategyEntryClaim>> GetStrategyEntryClaimsAsync(
        IReadOnlyCollection<string> openSymbols,
        CancellationToken cancellationToken = default)
    {
        var symbols = openSymbols
            .Where(symbol => !string.IsNullOrWhiteSpace(symbol))
            .Select(symbol => symbol.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var working = await _db.Orders.AsNoTracking()
            .Where(order => order.Mode == TradingMode.Live
                && order.Type == OrderType.Market
                && order.ClientOrderId.StartsWith("L")
                && (order.Status == OrderStatus.New
                    || order.Status == OrderStatus.Submitting
                    || order.Status == OrderStatus.Submitted
                    || order.Status == OrderStatus.PartiallyFilled
                    || order.Status == OrderStatus.Uncertain))
            .Select(order => new StrategyEntryClaim(
                order.Symbol,
                order.BotId,
                false,
                order.ExchangeTimestamp ?? order.SubmittedAt ?? order.CreatedAt))
            .ToListAsync(cancellationToken);
        if (symbols.Length == 0)
        {
            return working;
        }

        var filled = await _db.Orders.AsNoTracking()
            .Where(order => order.Mode == TradingMode.Live
                && order.Type == OrderType.Market
                // An order that filled in part and then expired or was cancelled still opened the position.
                && (order.Status == OrderStatus.Filled
                    || (order.FilledQuantity > 0m
                        && (order.Status == OrderStatus.Expired || order.Status == OrderStatus.Cancelled)))
                && order.ClientOrderId.StartsWith("L")
                && symbols.Contains(order.Symbol))
            .Select(order => new StrategyEntryClaim(
                order.Symbol,
                order.BotId,
                true,
                order.ExchangeTimestamp ?? order.SubmittedAt ?? order.CreatedAt))
            .ToListAsync(cancellationToken);
        var lastClose = await LastCloseBySymbolAsync(symbols, cancellationToken);
        var latest = filled
            .Where(claim =>
            {
                var key = claim.Symbol.Trim().ToUpperInvariant();
                return !lastClose.TryGetValue(key, out var closed) || claim.CreatedAt > closed;
            })
            .GroupBy(order => order.Symbol, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(order => order.CreatedAt).First());
        return working.Concat(latest).ToList();
    }

    private async Task<Dictionary<string, DateTimeOffset>> LastCloseBySymbolAsync(
        IReadOnlyCollection<string> symbols,
        CancellationToken cancellationToken)
    {
        var lastClose = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        // A row retired while another row still holds the coin was a duplicate. The coin itself did not close.
        var closedPositions = await _db.Positions.AsNoTracking()
            .Where(position => position.ClosedAt != null
                && symbols.Contains(position.Symbol)
                && !_db.Positions.Any(held => held.Symbol == position.Symbol
                    && held.ClosedAt == null
                    && held.Quantity > 0m
                    && held.OpenedAt <= position.ClosedAt))
            .Select(position => new { position.Symbol, position.ClosedAt })
            .ToListAsync(cancellationToken);
        foreach (var row in closedPositions)
        {
            RememberClose(lastClose, row.Symbol, row.ClosedAt);
        }

        var closedTrades = await _db.Trades.AsNoTracking()
            .Where(trade => trade.ClosedAt != null && symbols.Contains(trade.Symbol))
            .Select(trade => new { trade.Symbol, trade.ClosedAt })
            .ToListAsync(cancellationToken);
        foreach (var row in closedTrades)
        {
            RememberClose(lastClose, row.Symbol, row.ClosedAt);
        }

        return lastClose;
    }

    private static void RememberClose(
        IDictionary<string, DateTimeOffset> lastClose,
        string symbol,
        DateTimeOffset? closedAt)
    {
        if (closedAt is not { } at || string.IsNullOrWhiteSpace(symbol))
        {
            return;
        }

        var key = symbol.Trim().ToUpperInvariant();
        if (!lastClose.TryGetValue(key, out var previous) || at > previous)
        {
            lastClose[key] = at;
        }
    }

    public async Task<IReadOnlyList<ExternalBook.OutsideMark>> GetOutsideBookMarksAsync(
        IReadOnlyCollection<string> openSymbols,
        DateTimeOffset since,
        CancellationToken cancellationToken = default)
    {
        var symbols = openSymbols
            .Where(symbol => !string.IsNullOrWhiteSpace(symbol))
            .Select(symbol => symbol.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (symbols.Length == 0)
        {
            return [];
        }

        var rows = await _db.Orders.AsNoTracking()
            .Where(order => order.Mode == TradingMode.Live
                && order.CreatedAt >= since
                && symbols.Contains(order.Symbol)
                // A refused order opened nothing, so it cannot take the coin from the bot that holds it.
                && !((order.Status == OrderStatus.Rejected || order.Status == OrderStatus.Failed) && order.FilledQuantity == 0m)
                && (order.ClientOrderId.StartsWith("news-")
                    || order.ClientOrderId.StartsWith("pump-")
                    || order.ClientOrderId.StartsWith("fund-")
                    || (order.Status == OrderStatus.Filled
                        && (order.Type == OrderType.Market || order.Type == OrderType.Limit)
                        && (order.ClientOrderId.StartsWith("ios_")
                            || order.ClientOrderId.StartsWith("android_")
                            || order.ClientOrderId.StartsWith("web_")
                            || order.ClientOrderId.StartsWith("electron_")))
                    || (order.Type == OrderType.Market
                        && order.Status == OrderStatus.Filled
                        && order.ClientOrderId.StartsWith("L"))))
            .Select(order => new
            {
                order.Symbol,
                order.ClientOrderId,
                At = order.ExchangeTimestamp ?? order.SubmittedAt ?? order.CreatedAt,
                order.Side
            })
            .ToListAsync(cancellationToken);
        return rows
            .Select(order =>
            {
                var outside = ExternalBook.IsNewsOrPump(order.ClientOrderId);
                var manual = ExternalBook.IsManual(order.ClientOrderId);
                return new ExternalBook.OutsideMark(
                    order.Symbol,
                    order.At,
                    !outside && !manual,
                    order.ClientOrderId,
                    order.Side.ToString(),
                    manual);
            })
            .ToList();
    }

    public async Task<IReadOnlyList<Bot>> ListBotsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await BotsWithGraph().ToListAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
    }

    public async Task<IReadOnlyList<Bot>> ListWorkspaceBotsAsync(
        Guid userId,
        TradingMode mode,
        CancellationToken cancellationToken = default) =>
        await BotsWithGraph()
            .Where(bot => bot.UserId == userId && bot.Mode == mode)
            .ToListAsync(cancellationToken);

    public Task<Bot?> GetBotAsync(Guid botId, CancellationToken cancellationToken = default) =>
        BotsWithGraph().FirstOrDefaultAsync(b => b.Id == botId, cancellationToken);

    public Task<Bot?> FindBotBySymbolAsync(
        Guid userId,
        string symbol,
        TradingMode mode,
        Guid? strategyId,
        Guid? riskProfileId,
        CancellationToken cancellationToken = default)
    {
        var name = symbol.ToUpperInvariant();
        var query = BotsWithGraph().Where(b => b.UserId == userId && b.Symbol == name && b.Mode == mode);
        if (strategyId is { } sid && sid != Guid.Empty)
        {
            query = query.Where(b => b.StrategyVersion.StrategyId == sid);
        }

        if (riskProfileId is { } rid && rid != Guid.Empty)
        {
            query = query.Where(b => b.RiskProfileId == rid);
        }

        return query.FirstOrDefaultAsync(cancellationToken);
    }

    public async Task AddBotAsync(Bot bot, CancellationToken cancellationToken = default)
    {
        await _db.Bots.AddAsync(bot, cancellationToken);
    }

    public async Task AddBotRunAsync(BotRun run, CancellationToken cancellationToken = default)
    {
        await _db.BotRuns.AddAsync(run, cancellationToken);
    }

    public async Task<StrategyVersion> GetSampleStrategyVersionAsync(CancellationToken cancellationToken = default)
    {
        var enabled = await _db.StrategyVersions
            .Include(v => v.Strategy)
            .Where(v => v.Strategy.IsEnabled)
            .OrderBy(v => v.VersionNumber)
            .FirstOrDefaultAsync(cancellationToken);
        if (enabled is not null)
        {
            return enabled;
        }

        return await _db.StrategyVersions
            .Include(v => v.Strategy)
            .OrderBy(v => v.VersionNumber)
            .FirstAsync(cancellationToken);
    }

    public async Task<StrategyVersion?> GetLatestStrategyVersionAsync(Guid strategyId, CancellationToken cancellationToken = default)
    {
        return await _db.StrategyVersions
            .Include(v => v.Strategy)
            .Where(v => v.StrategyId == strategyId)
            .OrderByDescending(v => v.VersionNumber)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Strategy>> ListStrategiesAsync(CancellationToken cancellationToken = default) =>
        await _db.Strategies
            .Include(s => s.Versions)
            .Include(s => s.RiskProfile)
            .Where(s => !s.IsArchived)
            .OrderBy(s => s.Name)
            .ToListAsync(cancellationToken);

    public Task<Strategy?> GetStrategyAsync(Guid strategyId, CancellationToken cancellationToken = default) =>
        _db.Strategies.Include(s => s.Versions).Include(s => s.RiskProfile).FirstOrDefaultAsync(s => s.Id == strategyId, cancellationToken);

    public async Task AddStrategyAsync(Strategy strategy, CancellationToken cancellationToken = default) =>
        await _db.Strategies.AddAsync(strategy, cancellationToken);

    public async Task<RiskProfile> GetConservativeRiskAsync(CancellationToken cancellationToken = default)
    {
        var books = await _db.RiskProfiles.OrderBy(r => r.RiskPerTradePercent).ToListAsync(cancellationToken);
        if (books.Count == 0)
        {
            await SystemRiskCatalog.EnsureAsync(_db, cancellationToken);
            books = await _db.RiskProfiles.OrderBy(r => r.RiskPerTradePercent).ToListAsync(cancellationToken);
        }

        if (books.Count == 0)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "No Isolated risk book is seeded.");
        }

        return books.FirstOrDefault(r => r.IsActive)
            ?? books.FirstOrDefault(r => string.Equals(r.Name, "LOW", StringComparison.OrdinalIgnoreCase))
            ?? books.FirstOrDefault(r => string.Equals(r.Name, "Low Risk", StringComparison.OrdinalIgnoreCase))
            ?? books.First();
    }

    public async Task<RiskProfile> GetNewsRiskAsync(CancellationToken cancellationToken = default)
    {
        await SystemRiskCatalog.EnsureAsync(_db, cancellationToken);
        var book = await _db.RiskProfiles.FirstOrDefaultAsync(
            row => row.Name == NewsRiskBook.Name && row.DeletedAt == null,
            cancellationToken);
        if (book is null)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "The NEWS risk book is missing.");
        }

        return book;
    }

    public Task<RiskProfile?> GetRiskProfileByIdAsync(Guid riskProfileId, CancellationToken cancellationToken = default) =>
        _db.RiskProfiles.FirstOrDefaultAsync(r => r.Id == riskProfileId, cancellationToken);

    public async Task<IReadOnlyList<RiskProfile>> ListRiskProfilesAsync(CancellationToken cancellationToken = default) =>
        await _db.RiskProfiles.OrderBy(r => r.RiskPerTradePercent).ThenBy(r => r.Name).ToListAsync(cancellationToken);

    public async Task AddRiskProfileAsync(RiskProfile risk, CancellationToken cancellationToken = default) =>
        await _db.RiskProfiles.AddAsync(risk, cancellationToken);

    public async Task<Symbol> UpsertSymbolAsync(
        string name,
        string baseAsset,
        string quoteAsset,
        decimal tickSize,
        decimal stepSize,
        decimal minQuantity,
        decimal minNotional,
        int pricePrecision,
        int quantityPrecision,
        CancellationToken cancellationToken = default)
    {
        var symbolName = name.ToUpperInvariant();
        var existing = await _db.Symbols.FirstOrDefaultAsync(s => s.Name == symbolName, cancellationToken);
        if (existing is null)
        {
            existing = new Symbol
            {
                Name = symbolName,
                BaseAsset = baseAsset,
                QuoteAsset = quoteAsset,
                TickSize = tickSize,
                StepSize = stepSize,
                MinQuantity = minQuantity,
                MinNotional = minNotional,
                PricePrecision = pricePrecision,
                QuantityPrecision = quantityPrecision,
                IsActive = true
            };
            await _db.Symbols.AddAsync(existing, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
            return existing;
        }

        existing.BaseAsset = baseAsset;
        existing.QuoteAsset = quoteAsset;
        existing.TickSize = tickSize;
        existing.StepSize = stepSize;
        existing.MinQuantity = minQuantity;
        existing.MinNotional = minNotional;
        existing.PricePrecision = pricePrecision;
        existing.QuantityPrecision = quantityPrecision;
        existing.IsActive = true;
        await _db.SaveChangesAsync(cancellationToken);
        return existing;
    }

    public Task<Symbol?> GetSymbolAsync(string name, CancellationToken cancellationToken = default) =>
        _db.Symbols.FirstOrDefaultAsync(s => s.Name == name.ToUpperInvariant(), cancellationToken);

    public async Task UpsertClosedCandleAsync(Guid symbolId, Timeframe timeframe, MarketCandle candle, CancellationToken cancellationToken = default)
    {
        var local = _db.MarketCandles.Local.FirstOrDefault(row =>
            row.SymbolId == symbolId && row.Timeframe == timeframe && row.OpenTime == candle.OpenTime);
        if (local is not null)
        {
            CopyClosedCandle(local, candle);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "MarketCandles" (
                "Id", "SymbolId", "Timeframe", "OpenTime", "CloseTime",
                "Open", "High", "Low", "Close", "Volume", "TradeCount",
                "IsClosed", "ExchangeTimestamp", "CreatedAt", "UpdatedAt")
            VALUES (
                {Guid.NewGuid()}, {symbolId}, {(int)timeframe}, {candle.OpenTime}, {candle.CloseTime},
                {candle.Open}, {candle.High}, {candle.Low}, {candle.Close}, {candle.Volume}, {candle.TradeCount},
                TRUE, {candle.ExchangeTimestamp}, {now}, {now})
            ON CONFLICT ("SymbolId", "Timeframe", "OpenTime")
            DO UPDATE SET
                "CloseTime" = EXCLUDED."CloseTime",
                "Open" = EXCLUDED."Open",
                "High" = EXCLUDED."High",
                "Low" = EXCLUDED."Low",
                "Close" = EXCLUDED."Close",
                "Volume" = EXCLUDED."Volume",
                "TradeCount" = EXCLUDED."TradeCount",
                "IsClosed" = TRUE,
                "ExchangeTimestamp" = EXCLUDED."ExchangeTimestamp",
                "UpdatedAt" = EXCLUDED."UpdatedAt"
            """,
            cancellationToken);
    }

    public Task<Position?> GetOpenPositionAsync(Guid botId, string symbol, CancellationToken cancellationToken = default) =>
        _db.Positions.FirstOrDefaultAsync(
            p => p.BotId == botId && p.Symbol == symbol && p.ClosedAt == null && p.Quantity > 0m,
            cancellationToken);

    public Task<Position?> GetOpenPositionByIdAsync(Guid positionId, CancellationToken cancellationToken = default) =>
        _db.Positions.FirstOrDefaultAsync(
            p => p.Id == positionId && p.ClosedAt == null && p.Quantity > 0m,
            cancellationToken);

    public async Task<IReadOnlyList<Position>> GetOpenPositionsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await _db.Positions
                .Where(p => p.ClosedAt == null && p.Quantity > 0m)
                .OrderByDescending(p => p.OpenedAt)
                .ToListAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
    }

    public async Task<IReadOnlyList<Position>> GetOpenPositionsForModeAsync(TradingMode mode, CancellationToken cancellationToken = default)
    {
        try
        {
            var rows = await _db.Positions
                .Include(p => p.Events)
                .Where(p => p.ClosedAt == null && p.Quantity > 0m)
                .OrderByDescending(p => p.OpenedAt)
                .ToListAsync(cancellationToken);
            var botIds = rows.Select(position => position.BotId).Distinct().ToList();
            var bots = await _db.Bots
                .Where(bot => botIds.Contains(bot.Id))
                .ToListAsync(cancellationToken);
            var versionIds = bots.Select(bot => bot.StrategyVersionId).Distinct().ToList();
            var versions = await _db.StrategyVersions
                .Where(version => versionIds.Contains(version.Id))
                .ToListAsync(cancellationToken);
            foreach (var bot in bots)
            {
                bot.StrategyVersion = versions.FirstOrDefault(version => version.Id == bot.StrategyVersionId)!;
            }

            foreach (var position in rows)
            {
                position.Bot = bots.FirstOrDefault(bot => bot.Id == position.BotId)!;
            }

            return rows
                .Where(position => position.Bot is null
                    ? mode == TradingMode.Live
                    : position.Bot.Mode == mode)
                .ToList();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
    }

    public Task<int> CountOpenPositionsAsync(Guid botId, CancellationToken cancellationToken = default) =>
        _db.Positions.CountAsync(p => p.BotId == botId && p.ClosedAt == null && p.Quantity > 0m, cancellationToken);

    public Task<int> CountOrdersSinceForModeAsync(TradingMode mode, DateTimeOffset sinceUtc, CancellationToken cancellationToken = default) =>
        _db.Orders.CountAsync(o => o.Mode == mode && o.CreatedAt >= sinceUtc, cancellationToken);

    public const string EquityAsset = "EQUITY";

    public async Task RecordEquityPointAsync(Guid exchangeAccountId, TradingMode mode, decimal equity, DateTimeOffset at, TimeSpan minGap, CancellationToken cancellationToken = default)
    {
        if (equity <= 0m)
        {
            return;
        }

        var cutoff = at - minGap;
        var recent = _db.BalanceSnapshots.Local.Any(row => row.ExchangeAccountId == exchangeAccountId && row.Mode == mode && row.Asset == EquityAsset && row.SnapshotAt > cutoff)
            || await _db.BalanceSnapshots.AnyAsync(row => row.ExchangeAccountId == exchangeAccountId && row.Mode == mode && row.Asset == EquityAsset && row.SnapshotAt > cutoff, cancellationToken);
        if (recent)
        {
            return;
        }

        await _db.BalanceSnapshots.AddAsync(new BalanceSnapshot
        {
            ExchangeAccountId = exchangeAccountId,
            Asset = EquityAsset,
            Free = equity,
            PortfolioValueQuote = equity,
            Mode = mode,
            SnapshotAt = at
        }, cancellationToken);
    }

    public async Task<(decimal? Peak, DateTimeOffset? LastAt)> GetEquityPeakAsync(Guid exchangeAccountId, TradingMode mode, DateTimeOffset sinceUtc, CancellationToken cancellationToken = default)
    {
        var rows = _db.BalanceSnapshots.Where(row => row.ExchangeAccountId == exchangeAccountId && row.Mode == mode && row.Asset == EquityAsset && row.SnapshotAt >= sinceUtc);
        if (!await rows.AnyAsync(cancellationToken))
        {
            return (null, null);
        }

        return (await rows.MaxAsync(row => row.PortfolioValueQuote, cancellationToken), await rows.MaxAsync(row => row.SnapshotAt, cancellationToken));
    }

    public async Task<decimal> SumClosedPnLSinceForModeAsync(TradingMode mode, DateTimeOffset sinceUtc, CancellationToken cancellationToken = default)
    {
        var rows = await LoadClosedSinceAsync(mode, sinceUtc, cancellationToken);
        return ClosedTripMatch.Unique(
            rows,
            t => t.Symbol,
            t => t.Quantity,
            t => t.OpenedAt,
            t => t.ClosedAt,
            t => t.CorrelationId,
            t => t.Fees).Sum(t => t.PnL);
    }

    public async Task<int> CollapseDuplicateClosedTripsAsync(CancellationToken cancellationToken = default)
    {
        var trades = await _db.Trades
            .IgnoreQueryFilters()
            .Where(t => t.ClosedAt != null)
            .ToListAsync(cancellationToken);
        if (trades.Count < 2)
        {
            return 0;
        }

        var keep = ClosedTripMatch.Unique(
                trades,
                t => t.Symbol,
                t => t.Quantity,
                t => t.OpenedAt,
                t => t.ClosedAt,
                t => t.CorrelationId,
                t => t.Fees)
            .Select(t => t.Id)
            .ToHashSet();
        var extras = trades.Where(t => !keep.Contains(t.Id)).ToList();
        if (extras.Count == 0)
        {
            return 0;
        }

        _db.Trades.RemoveRange(extras);
        return extras.Count;
    }

    public async Task StopRunningBotsForModeAsync(TradingMode mode, string reason, CancellationToken cancellationToken = default)
    {
        var bots = await _db.Bots
            .Where(b => b.Mode == mode && (b.Status == BotStatus.Running || b.Status == BotStatus.Starting))
            .ToListAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        foreach (var bot in bots)
        {
            bot.Status = BotStatus.Stopped;
            bot.StoppedAt = now;
            bot.LastError = reason;
        }
    }

    public async Task AddPositionAsync(Position position, CancellationToken cancellationToken = default)
    {
        await _db.Positions.AddAsync(position, cancellationToken);
    }

    public Task<bool> HasClientOrderAsync(string clientOrderId, CancellationToken cancellationToken = default) =>
        _db.Orders.AnyAsync(o => o.ClientOrderId == clientOrderId, cancellationToken);

    public async Task<bool> HasKnownOrderAsync(
        string? clientOrderId,
        string? exchangeOrderId,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(clientOrderId)
            && await _db.Orders.AnyAsync(o => o.ClientOrderId == clientOrderId, cancellationToken))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(exchangeOrderId)
            && await _db.Orders.AnyAsync(o => o.ExchangeOrderId == exchangeOrderId, cancellationToken);
    }

    public Task<Order?> GetOrderByClientOrderIdAsync(string clientOrderId, CancellationToken cancellationToken = default) =>
        _db.Orders.FirstOrDefaultAsync(o => o.ClientOrderId == clientOrderId, cancellationToken);

    public async Task<IReadOnlyList<Order>> GetUnresolvedLiveOrdersAsync(CancellationToken cancellationToken = default) =>
        await _db.Orders
            .Include(order => order.Executions)
            .Include(order => order.Bot)
            .ThenInclude(bot => bot.StrategyVersion)
            .Where(order => order.Mode == TradingMode.Live
                && (order.Status == OrderStatus.Uncertain
                    || order.Status == OrderStatus.Submitting
                    || order.Status == OrderStatus.PartiallyFilled))
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Order>> GetRestingLiveProtectionAsync(CancellationToken cancellationToken = default) =>
        await _db.Orders
            .Where(order => order.Mode == TradingMode.Live
                && (order.Type == OrderType.StopMarket || order.Type == OrderType.TakeProfitMarket)
                && (order.Status == OrderStatus.New
                    || order.Status == OrderStatus.Submitted
                    || order.Status == OrderStatus.Submitting))
            .ToListAsync(cancellationToken);

    public async Task AddPositionEventAsync(PositionEvent positionEvent, CancellationToken cancellationToken = default)
    {
        await _db.PositionEvents.AddAsync(positionEvent, cancellationToken);
    }

    public Task<bool> HasUnresolvedEntryAsync(Guid botId, string symbol, CancellationToken cancellationToken = default) =>
        _db.Orders.AnyAsync(
            order => order.BotId == botId
                && order.Symbol == symbol
                && (order.Status == OrderStatus.Uncertain
                    || order.Status == OrderStatus.PartiallyFilled
                    || order.Status == OrderStatus.Submitting),
            cancellationToken);

    public Task<int> CountOrdersSinceAsync(Guid botId, DateTimeOffset sinceUtc, CancellationToken cancellationToken = default) =>
        _db.Orders.CountAsync(o => o.BotId == botId && o.CreatedAt >= sinceUtc, cancellationToken);

    public async Task AddOrderAsync(Order order, CancellationToken cancellationToken = default)
    {
        await _db.Orders.AddAsync(order, cancellationToken);
    }

    /// <summary>An exchange trade id is booked once. A repeat (retry, second sync path, replayed event) is skipped.</summary>
    public async Task AddExecutionAsync(Execution execution, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(execution.ExchangeTradeId)
            && (_db.Executions.Local.Any(row => row.ExchangeTradeId == execution.ExchangeTradeId)
                || await _db.Executions.AnyAsync(row => row.ExchangeTradeId == execution.ExchangeTradeId, cancellationToken)))
        {
            return;
        }

        await _db.Executions.AddAsync(execution, cancellationToken);
    }

    public async Task AddSignalAsync(Signal signal, CancellationToken cancellationToken = default)
    {
        await _db.Signals.AddAsync(signal, cancellationToken);
    }

    public async Task AddTradeAsync(Trade trade, CancellationToken cancellationToken = default)
    {
        await _db.Trades.AddAsync(trade, cancellationToken);
    }

    public Task<bool> HasTradeCorrelationAsync(string correlationId, CancellationToken cancellationToken = default) =>
        _db.Trades.AnyAsync(t => t.CorrelationId == correlationId, cancellationToken);

    public async Task<IReadOnlyList<Trade>> FindClosedTradesAroundAsync(
        string symbol,
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        var name = symbol.ToUpperInvariant();
        var start = from - TimeSpan.FromMinutes(15);
        var end = to + TimeSpan.FromMinutes(15);
        return await _db.Trades
            .Where(t => t.Symbol == name
                && t.ClosedAt != null
                && t.ClosedAt >= start
                && t.ClosedAt <= end)
            .ToListAsync(cancellationToken);
    }

    public void RemoveTrade(Trade trade) => _db.Trades.Remove(trade);

    public Task<Trade?> FindClosedTradeNearAsync(
        string symbol,
        decimal quantity,
        DateTimeOffset openedAt,
        DateTimeOffset around,
        TimeSpan window,
        CancellationToken cancellationToken = default)
    {
        var name = symbol.ToUpperInvariant();
        var from = around - window;
        var to = around + window;
        return _db.Trades.FirstOrDefaultAsync(
            t => t.Symbol == name
                && t.ClosedAt != null
                && t.ClosedAt >= from
                && t.ClosedAt <= to
                && t.OpenedAt <= around
                && openedAt <= t.ClosedAt
                && t.Quantity == quantity,
            cancellationToken);
    }

    public Task<Trade?> GetOpenTradeAsync(Guid botId, CancellationToken cancellationToken = default) =>
        _db.Trades.FirstOrDefaultAsync(t => t.BotId == botId && t.ClosedAt == null, cancellationToken);

    public async Task<decimal> SumClosedPnLSinceAsync(Guid botId, DateTimeOffset sinceUtc, CancellationToken cancellationToken = default)
    {
        var rows = await _db.Trades
            .AsNoTracking()
            .Where(t => t.BotId == botId && t.ClosedAt != null && t.ClosedAt >= sinceUtc)
            .Select(t => new ClosedPnlRow(t.Symbol, t.Quantity, t.OpenedAt, t.ClosedAt, t.NetPnL ?? t.PnL, t.Fees, t.CorrelationId))
            .ToListAsync(cancellationToken);
        return ClosedTripMatch.Unique(
            rows,
            t => t.Symbol,
            t => t.Quantity,
            t => t.OpenedAt,
            t => t.ClosedAt,
            t => t.CorrelationId,
            t => t.Fees).Sum(t => t.PnL);
    }

    public async Task<(int ConsecutiveLosses, DateTimeOffset? LastLossAt)> GetLossStreakAsync(
        Guid botId,
        CancellationToken cancellationToken = default)
    {
        var recent = await _db.Trades
            .Where(t => t.BotId == botId && t.ClosedAt != null)
            .OrderByDescending(t => t.ClosedAt)
            .Take(20)
            .Select(t => new { PnL = t.NetPnL ?? t.PnL, t.ClosedAt })
            .ToListAsync(cancellationToken);

        var losses = 0;
        DateTimeOffset? lastLoss = null;
        foreach (var trade in recent)
        {
            if (trade.PnL >= 0m)
            {
                break;
            }

            losses++;
            lastLoss ??= trade.ClosedAt;
        }

        return (losses, lastLoss);
    }

    public async Task<(int ConsecutiveLosses, DateTimeOffset? LastLossAt)> GetLossStreakForModeAsync(
        TradingMode mode,
        CancellationToken cancellationToken = default)
    {
        var recent = await LoadClosedSinceAsync(mode, DateTimeOffset.UnixEpoch, cancellationToken, take: 80);
        var unique = ClosedTripMatch.Unique(
            recent,
            t => t.Symbol,
            t => t.Quantity,
            t => t.OpenedAt,
            t => t.ClosedAt,
            t => t.CorrelationId,
            t => t.Fees);
        return ClosedTripMatch.ConsecutiveLosses(unique, t => t.PnL, t => t.ClosedAt);
    }

    public async Task<(int ConsecutiveLosses, DateTimeOffset? LastLossAt)> GetSymbolLossStreakAsync(
        TradingMode mode,
        string symbol,
        CancellationToken cancellationToken = default)
    {
        var name = symbol.Trim().ToUpperInvariant();
        var recent = await _db.Trades
            .AsNoTracking()
            .Where(t => t.Bot.Mode == mode && t.Symbol == name && t.ClosedAt != null)
            .OrderByDescending(t => t.ClosedAt)
            .Take(40)
            .Select(t => new ClosedPnlRow(t.Symbol, t.Quantity, t.OpenedAt, t.ClosedAt, t.NetPnL ?? t.PnL, t.Fees, t.CorrelationId))
            .ToListAsync(cancellationToken);
        var unique = ClosedTripMatch.Unique(
            recent,
            t => t.Symbol,
            t => t.Quantity,
            t => t.OpenedAt,
            t => t.ClosedAt,
            t => t.CorrelationId,
            t => t.Fees);
        return ClosedTripMatch.ConsecutiveLosses(unique, t => t.PnL, t => t.ClosedAt);
    }

    private async Task<List<ClosedPnlRow>> LoadClosedSinceAsync(
        TradingMode mode,
        DateTimeOffset sinceUtc,
        CancellationToken cancellationToken,
        int? take = null)
    {
        var query = _db.Trades
            .AsNoTracking()
            .Where(t => t.ClosedAt != null && t.ClosedAt >= sinceUtc && t.Bot.Mode == mode)
            .OrderByDescending(t => t.ClosedAt);
        var limited = take is { } cap ? query.Take(cap) : query;
        return await limited
            .Select(t => new ClosedPnlRow(t.Symbol, t.Quantity, t.OpenedAt, t.ClosedAt, t.NetPnL ?? t.PnL, t.Fees, t.CorrelationId))
            .ToListAsync(cancellationToken);
    }

    private sealed record ClosedPnlRow(
        string Symbol,
        decimal Quantity,
        DateTimeOffset OpenedAt,
        DateTimeOffset? ClosedAt,
        decimal PnL,
        decimal Fees,
        string? CorrelationId);

    public async Task<Balance> GetOrCreateBalanceAsync(
        Guid exchangeAccountId,
        Guid? botId,
        string asset,
        TradingMode mode,
        decimal initialFree,
        CancellationToken cancellationToken = default)
    {
        var existing = await _db.Balances.FirstOrDefaultAsync(
            b => b.ExchangeAccountId == exchangeAccountId && b.BotId == botId && b.Asset == asset && b.Mode == mode,
            cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var balance = new Balance
        {
            ExchangeAccountId = exchangeAccountId,
            BotId = botId,
            Asset = asset,
            Mode = mode,
            Free = initialFree,
            Locked = 0m
        };
        await _db.Balances.AddAsync(balance, cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
        return balance;
    }

    public async Task<IReadOnlyList<Order>> GetRecentOrdersAsync(int take, CancellationToken cancellationToken = default) =>
        await _db.Orders
            .AsNoTracking()
            .OrderByDescending(o => o.CreatedAt)
            .Take(take)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Trade>> GetRecentTradesAsync(int take, CancellationToken cancellationToken = default) =>
        await _db.Trades
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Include(t => t.Bot)
            .Include(t => t.Strategy)
            .OrderByDescending(t => t.ClosedAt ?? t.OpenedAt)
            .Take(take)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<PerformanceTradeRow>> GetPerformanceTradesAsync(
        TradingMode mode,
        CancellationToken cancellationToken = default) =>
        await _db.Trades
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(t => t.Bot.Mode == mode)
            .OrderByDescending(t => t.ClosedAt ?? t.OpenedAt)
            .Take(5000)
            .Select(t => new PerformanceTradeRow(
                t.Id,
                t.BotId,
                t.Symbol,
                t.Quantity,
                t.EntryPrice,
                t.ExitPrice,
                t.PnL,
                t.PnLPercent,
                t.Fees,
                t.OpenedAt,
                t.ClosedAt,
                t.Strategy.Name,
                t.Bot.Mode.ToString(),
                t.Side == OrderSide.Sell ? "Short" : "Long",
                t.CorrelationId,
                t.FeeStatus,
                t.FeeAsset,
                t.NetPnL,
                t.FundingPnL))
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Signal>> GetRecentSignalsAsync(int take, CancellationToken cancellationToken = default) =>
        await _db.Signals.OrderByDescending(s => s.Timestamp).Take(take).ToListAsync(cancellationToken);

    public async Task StopAllRunningBotsAsync(string reason, CancellationToken cancellationToken = default)
    {
        var bots = await _db.Bots.Where(b => b.Status == BotStatus.Running || b.Status == BotStatus.Starting).ToListAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        foreach (var bot in bots)
        {
            bot.Status = BotStatus.Stopped;
            bot.StoppedAt = now;
            bot.LastError = reason;
        }
    }

    public async Task<IReadOnlyDictionary<string, string>> GetSettingsAsync(string keyPrefix, CancellationToken cancellationToken = default)
    {
        var prefix = keyPrefix ?? "";
        var rows = await _db.SystemSettings
            .Where(row => row.Key.StartsWith(prefix))
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(row => row.Key, row => row.Value, StringComparer.OrdinalIgnoreCase);
    }

    public async Task SetSettingAsync(string key, string value, string? description, CancellationToken cancellationToken = default)
    {
        var row = await _db.SystemSettings.FirstOrDefaultAsync(item => item.Key == key, cancellationToken);
        if (row is null)
        {
            _db.SystemSettings.Add(new SystemSetting
            {
                Key = key,
                Value = value,
                Description = description
            });
            return;
        }

        row.Value = value;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        if (description is not null)
        {
            row.Description = description;
        }
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken = default) => _db.SaveChangesAsync(cancellationToken);

    public async Task AddBacktestAsync(Backtest backtest, CancellationToken cancellationToken = default) =>
        await _db.Backtests.AddAsync(backtest, cancellationToken);

    private IQueryable<Bot> BotsWithGraph() =>
        _db.Bots
            .Include(b => b.StrategyVersion)
            .ThenInclude(v => v.Strategy)
            .Include(b => b.RiskProfile)
            .Include(b => b.ExchangeAccount);

    private static void CopyClosedCandle(MarketCandle target, MarketCandle source)
    {
        target.CloseTime = source.CloseTime;
        target.Open = source.Open;
        target.High = source.High;
        target.Low = source.Low;
        target.Close = source.Close;
        target.Volume = source.Volume;
        target.TradeCount = source.TradeCount;
        target.IsClosed = true;
        target.ExchangeTimestamp = source.ExchangeTimestamp;
    }
}
