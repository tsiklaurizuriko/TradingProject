using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingPlatform.Application.Abstractions;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Abstractions.MarketData;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Bots;
using TradingPlatform.Domain.Errors;
using TradingPlatform.Domain.Orders;
using TradingPlatform.Domain.Positions;
using TradingPlatform.Domain.Risk;
using TradingPlatform.Domain.Strategies;
using TradingPlatform.Domain.Trades;
using TradingPlatform.Domain.Trading;
using TradingPlatform.Risk;
using TradingPlatform.Strategies.Engine;

namespace TradingPlatform.Trading;

public sealed partial class BotLifecycleService : IBotLifecycleService
{
    private const int WorkspaceBatchSize = 10;

    private readonly ITradingStore _store;
    private readonly IPublicMarketDataClient _market;
    private readonly IMarketDataCache _cache;
    private readonly IClock _clock;
    private readonly ICorrelationIdAccessor _correlation;
    private readonly ITradingRealtimePublisher _publisher;
    private readonly IExchangeCredentialStore _credentials;
    private readonly ITradeEligibility _eligibility;
    private readonly IMarketScanner _scanner;
    private readonly TradingOptions _options;
    private readonly ILogger<BotLifecycleService> _logger;

    public BotLifecycleService(
        ITradingStore store,
        IPublicMarketDataClient market,
        IMarketDataCache cache,
        IClock clock,
        ICorrelationIdAccessor correlation,
        ITradingRealtimePublisher publisher,
        IExchangeCredentialStore credentials,
        ITradeEligibility eligibility,
        IMarketScanner scanner,
        IOptions<TradingOptions> options,
        ILogger<BotLifecycleService> logger)
    {
        _store = store;
        _market = market;
        _cache = cache;
        _clock = clock;
        _correlation = correlation;
        _publisher = publisher;
        _credentials = credentials;
        _eligibility = eligibility;
        _scanner = scanner;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<BotDto> StartSymbolAsync(
        Guid userId,
        string symbol,
        TradingMode mode,
        Guid? strategyId = null,
        Guid? riskProfileId = null,
        CancellationToken cancellationToken = default)
    {
        if (_options.KillSwitchEnabled)
        {
            throw new DomainException(ErrorCodes.KillSwitchActive, "Kill switch is active.");
        }

        var name = symbol.Trim().ToUpperInvariant();
        var universe = await _market.GetUsdtUniverseAsync(cancellationToken);
        var ranked = universe.FirstOrDefault(s => string.Equals(s.Symbol, name, StringComparison.OrdinalIgnoreCase));
        if (ranked is null)
        {
            throw new DomainException(ErrorCodes.InvalidSymbol, $"{name} is not a Binance USD-M USDT perpetual.");
        }

        await EnsureTradeEligibleAsync(name, cancellationToken);

        if (mode != TradingMode.Live)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, $"Trading mode {mode} is not supported. Only live mode is accepted.");
        }

        var user = userId == Guid.Empty
            ? await _store.GetFirstAdminAsync(cancellationToken)
            : await _store.GetUserAsync(userId, cancellationToken) ?? await _store.GetFirstAdminAsync(cancellationToken);

        var strategyVersion = strategyId is { } sid && sid != Guid.Empty
            ? await _store.GetLatestStrategyVersionAsync(sid, cancellationToken)
            : await _store.GetSampleStrategyVersionAsync(cancellationToken);
        if (strategyVersion is null)
        {
            throw new DomainException(ErrorCodes.StrategyInvalid, "Strategy was not found.");
        }

        EnsureStrategyEnabled(strategyVersion.Strategy);
        if (!SymbolScope.Allows(strategyVersion.Strategy.AppliesToAllSymbols, strategyVersion.Strategy.AllowedSymbolsCsv, name))
        {
            throw new DomainException(
                ErrorCodes.InvalidSymbol,
                $"{strategyVersion.Strategy.Name} is not assigned to {name}. Open Strategies and add this coin, or set the strategy to all coins.");
        }

        var risk = await ResolveRiskAsync(strategyVersion.Strategy.RiskProfileId ?? riskProfileId, cancellationToken);
        RiskLiveGuard.EnsureAllowed(mode, risk);

        Domain.Exchanges.ExchangeAccount account;
        if (mode == TradingMode.Live)
        {
            var live = await _credentials.GetLiveAccountAsync(user.Id, cancellationToken)
                ?? throw new DomainException(ErrorCodes.LiveTradingDisabled, "Save a Binance API key on Exchanges before starting a live bot.");
            var keys = await _credentials.GetAsync(live.Id, cancellationToken);
            if (keys is null)
            {
                throw new DomainException(ErrorCodes.LiveTradingDisabled, "Save a Binance API key on Exchanges before starting a live bot.");
            }

            account = live;
        }
        else
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "Only a live account can be used. A paper account was not created.");
        }

        await _store.UpsertSymbolAsync(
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
        _cache.SetTicker(ranked.Symbol, ranked.LastPrice, _clock.UtcNow);

        var bot = await _store.FindBotBySymbolAsync(user.Id, name, mode, strategyVersion.StrategyId, null, cancellationToken);
        if (bot is not null)
        {
            EnsureActive(bot);
        }

        if (bot is null)
        {
            var display = UsdtSpotUniverse.DisplayNameOf(name);
            bot = new Bot
            {
                UserId = user.Id,
                ExchangeAccountId = account.Id,
                StrategyVersionId = strategyVersion.Id,
                StrategyVersion = strategyVersion,
                RiskProfileId = risk.Id,
                RiskProfile = risk,
                Name = $"{display} {strategyVersion.Strategy.Name} {risk.Name} {mode}",
                Status = BotStatus.Created,
                Mode = mode,
                Symbol = name,
                Timeframe = strategyVersion.Timeframe
            };
            await _store.AddBotAsync(bot, cancellationToken);
            await _store.SaveChangesAsync(cancellationToken);
            bot = await _store.FindBotBySymbolAsync(user.Id, name, mode, strategyVersion.StrategyId, risk.Id, cancellationToken)
                ?? throw new DomainException(ErrorCodes.BotNotFound, "Bot was not created.");
        }
        else if (bot.Status != BotStatus.Running)
        {
            bot.StrategyVersionId = strategyVersion.Id;
            bot.StrategyVersion = strategyVersion;
            bot.Timeframe = strategyVersion.Timeframe;
            bot.RiskProfileId = risk.Id;
            bot.RiskProfile = risk;
        }

        if (bot.Status == BotStatus.Running)
        {
            throw new DomainException(ErrorCodes.BotAlreadyRunning, $"{name} is already running.");
        }

        var mapped = await StartWithoutConflictAsync(bot, cancellationToken);
        await _publisher.PublishOverviewAsync(cancellationToken);
        _logger.LogInformation("Started {Mode} bot for {Symbol} only. Other coins stay stopped.", mode, name);
        return mapped;
    }


    public async Task<BotDto> StartAsync(Guid botId, CancellationToken cancellationToken = default)
    {
        if (_options.KillSwitchEnabled)
        {
            throw new DomainException(ErrorCodes.KillSwitchActive, "Kill switch is active.");
        }

        var bot = await _store.GetBotAsync(botId, cancellationToken)
            ?? throw new DomainException(ErrorCodes.BotNotFound, "Bot was not found.");

        if (bot.Mode != TradingMode.Live)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, $"This bot is stored as {bot.Mode}. It cannot be started.");
        }

        var keys = await _credentials.GetAsync(bot.ExchangeAccountId, cancellationToken);
        if (keys is null)
        {
            throw new DomainException(ErrorCodes.LiveTradingDisabled, "Save a Binance API key on Exchanges before starting a live bot.");
        }

        RiskLiveGuard.EnsureAllowed(bot.Mode, bot.RiskProfile ?? await _store.GetConservativeRiskAsync(cancellationToken));

        if (bot.Status == BotStatus.Running)
        {
            throw new DomainException(ErrorCodes.BotAlreadyRunning, "Bot is already running.");
        }

        await AttachLatestStrategyAsync(bot, cancellationToken);
        var mapped = await StartWithoutConflictAsync(bot, cancellationToken);
        await _publisher.PublishOverviewAsync(cancellationToken);
        return mapped;
    }

    public async Task<StartBotsResult> StartAllIdleAsync(
        Guid userId,
        TradingMode mode,
        Guid? preferredStrategyId = null,
        CancellationToken cancellationToken = default)
    {
        if (_options.KillSwitchEnabled)
        {
            throw new DomainException(ErrorCodes.KillSwitchActive, "Kill switch is active.");
        }

        if (mode != TradingMode.Live)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, $"Trading mode {mode} is not supported. Only live mode is accepted.");
        }

        var user = userId == Guid.Empty
            ? await _store.GetFirstAdminAsync(cancellationToken)
            : await _store.GetUserAsync(userId, cancellationToken) ?? await _store.GetFirstAdminAsync(cancellationToken);

        if (mode == TradingMode.Live)
        {
            var live = await _credentials.GetLiveAccountAsync(user.Id, cancellationToken)
                ?? throw new DomainException(ErrorCodes.LiveTradingDisabled, "Save a Binance API key on Exchanges before starting a live bot.");
            var keys = await _credentials.GetAsync(live.Id, cancellationToken);
            if (keys is null)
            {
                throw new DomainException(ErrorCodes.LiveTradingDisabled, "Save a Binance API key on Exchanges before starting a live bot.");
            }

            RiskLiveGuard.EnsureAllowed(mode, await _store.GetConservativeRiskAsync(cancellationToken));
        }

        var bots = (await _store.ListWorkspaceBotsAsync(user.Id, mode, cancellationToken))
            .Where(bot => bot.Status != BotStatus.Running)
            .Where(bot => MatchesStrategy(bot, preferredStrategyId))
            .OrderBy(bot => bot.Symbol)
            .ThenBy(bot => bot.Name)
            .ToList();
        var locked = bots.RemoveAll(bot => bot.IsNotActive);

        var started = 0;
        var failed = locked;
        string? detail = locked > 0 ? $"{locked} bot(s) are marked not active and were not started." : null;
        var dirty = 0;
        foreach (var bot in bots)
        {
            try
            {
                await AttachLatestStrategyAsync(bot, cancellationToken);
                await MarkRunningAsync(bot, cancellationToken);
                started++;
                dirty++;
            }
            catch (Exception ex)
            {
                failed++;
                detail = ex.Message;
                _logger.LogWarning(ex, "Start-all skipped {Mode} bot {BotId} {Symbol}", mode, bot.Id, bot.Symbol);
            }

            if (dirty >= WorkspaceBatchSize)
            {
                await FlushWorkspaceProgressAsync(cancellationToken);
                dirty = 0;
            }
        }

        if (dirty > 0)
        {
            await FlushWorkspaceProgressAsync(cancellationToken);
        }

        _logger.LogInformation(
            "Start-all {Mode} strategy {StrategyId}: started {Started}, failed {Failed}.",
            mode,
            preferredStrategyId,
            started,
            failed);
        return new StartBotsResult(started, failed, detail);
    }

    public async Task<StopBotsResult> StopAllRunningAsync(
        Guid userId,
        TradingMode mode,
        Guid? strategyId = null,
        CancellationToken cancellationToken = default)
    {
        if (mode != TradingMode.Live)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, $"Trading mode {mode} is not supported. Only live mode is accepted.");
        }

        var user = userId == Guid.Empty
            ? await _store.GetFirstAdminAsync(cancellationToken)
            : await _store.GetUserAsync(userId, cancellationToken) ?? await _store.GetFirstAdminAsync(cancellationToken);

        var bots = (await _store.ListWorkspaceBotsAsync(user.Id, mode, cancellationToken))
            .Where(bot => bot.Status == BotStatus.Running)
            .Where(bot => MatchesStrategy(bot, strategyId))
            .OrderBy(bot => bot.Symbol)
            .ThenBy(bot => bot.Id)
            .ToList();

        var stopped = 0;
        var failed = 0;
        string? detail = null;
        var dirty = 0;
        var now = _clock.UtcNow;
        foreach (var bot in bots)
        {
            try
            {
                bot.Status = BotStatus.Stopped;
                bot.StoppedAt = now;
                bot.LastError = "Stopped. Open positions were left in place.";
                stopped++;
                dirty++;
            }
            catch (Exception ex)
            {
                failed++;
                detail = ex.Message;
                _logger.LogWarning(ex, "Stop-all skipped {Mode} bot {BotId} {Symbol}", mode, bot.Id, bot.Symbol);
            }

            if (dirty >= WorkspaceBatchSize)
            {
                await FlushWorkspaceProgressAsync(cancellationToken);
                dirty = 0;
            }
        }

        if (dirty > 0)
        {
            await FlushWorkspaceProgressAsync(cancellationToken);
        }

        _logger.LogInformation(
            "Stop-all {Mode} strategy {StrategyId}: stopped {Stopped}, failed {Failed}. Positions were not closed.",
            mode,
            strategyId,
            stopped,
            failed);
        return new StopBotsResult(stopped, failed, detail);
    }

    public async Task<SetBotsActiveResult> SetStrategyBotsNotActiveAsync(
        Guid userId,
        TradingMode mode,
        Guid strategyId,
        bool isNotActive,
        CancellationToken cancellationToken = default)
    {
        if (mode != TradingMode.Live)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, $"Trading mode {mode} is not supported. Only live mode is accepted.");
        }

        if (strategyId == Guid.Empty)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "Pick a strategy group.");
        }

        var user = userId == Guid.Empty
            ? await _store.GetFirstAdminAsync(cancellationToken)
            : await _store.GetUserAsync(userId, cancellationToken) ?? await _store.GetFirstAdminAsync(cancellationToken);

        var bots = (await _store.ListWorkspaceBotsAsync(user.Id, mode, cancellationToken))
            .Where(bot => MatchesStrategy(bot, strategyId))
            .ToList();

        var updated = 0;
        var stopped = 0;
        var now = _clock.UtcNow;
        foreach (var bot in bots)
        {
            if (bot.IsNotActive != isNotActive)
            {
                bot.IsNotActive = isNotActive;
                updated++;
            }

            if (!isNotActive)
            {
                if (bot.Status != BotStatus.Running)
                {
                    bot.LastError = "Active again. Press Start when you want it to trade.";
                }

                continue;
            }

            if (bot.Status is BotStatus.Running or BotStatus.Starting)
            {
                bot.Status = BotStatus.Stopped;
                bot.StoppedAt = now;
                stopped++;
            }

            bot.LastError = "Not active. Open positions were left in place.";
        }

        if (bots.Count > 0)
        {
            await FlushWorkspaceProgressAsync(cancellationToken);
        }

        _logger.LogInformation(
            "Strategy {StrategyId} {Mode} bots set IsNotActive={IsNotActive}: {Updated} updated, {Stopped} stopped. Positions were not closed.",
            strategyId,
            mode,
            isNotActive,
            updated,
            stopped);
        return new SetBotsActiveResult(updated, stopped);
    }

    private static void EnsureActive(Bot bot)
    {
        if (bot.IsNotActive)
        {
            throw new DomainException(
                ErrorCodes.ValidationFailed,
                $"{bot.Symbol} is marked not active. Untick Not active on its group before starting it.");
        }
    }

    private static bool MatchesStrategy(Bot bot, Guid? strategyId) =>
        strategyId is not { } id || id == Guid.Empty || bot.StrategyVersion?.StrategyId == id;

    private async Task FlushWorkspaceProgressAsync(CancellationToken cancellationToken)
    {
        await _store.SaveChangesAsync(cancellationToken);
        await _publisher.PublishOverviewAsync(cancellationToken);
    }

    private async Task AttachLatestStrategyAsync(Bot bot, CancellationToken cancellationToken)
    {
        var latest = await _store.GetLatestStrategyVersionAsync(bot.StrategyVersion.StrategyId, cancellationToken);
        EnsureStrategyEnabled(latest?.Strategy ?? bot.StrategyVersion.Strategy);
        if (latest is null || latest.Id == bot.StrategyVersionId)
        {
            return;
        }

        bot.StrategyVersionId = latest.Id;
        bot.StrategyVersion = latest;
        bot.Timeframe = latest.Timeframe;
    }

    private async Task MarkRunningAsync(Bot bot, CancellationToken cancellationToken)
    {
        EnsureActive(bot);
        bot.Status = BotStatus.Running;
        bot.StartedAt = _clock.UtcNow;
        bot.StoppedAt = null;
        bot.LastError = "Waiting for the first live cycle. No order is sent until the strategy fires.";
        bot.StrategyVersion.IsImmutable = true;
        bot.StrategyVersion.FirstUsedAt ??= _clock.UtcNow;
        await _store.AddBotRunAsync(new BotRun
        {
            BotId = bot.Id,
            Status = BotStatus.Running,
            StartedAt = _clock.UtcNow,
            CorrelationId = _correlation.GetOrCreate()
        }, cancellationToken);
    }

    private async Task<BotDto> StartWithoutConflictAsync(Bot bot, CancellationToken cancellationToken)
    {
        await MarkRunningAsync(bot, cancellationToken);
        await _store.SaveChangesAsync(cancellationToken);
        await _publisher.PublishBotAsync(bot.Id, bot.Status.ToString(), cancellationToken);
        return Map(bot);
    }

    public async Task<BotDto> StopAsync(Guid botId, CancellationToken cancellationToken = default)
    {
        var bot = await _store.GetBotAsync(botId, cancellationToken)
            ?? throw new DomainException(ErrorCodes.BotNotFound, "Bot was not found.");
        bot.Status = BotStatus.Stopped;
        bot.StoppedAt = _clock.UtcNow;
        bot.LastError = "Stopped.";
        await _store.SaveChangesAsync(cancellationToken);
        await _publisher.PublishBotAsync(bot.Id, bot.Status.ToString(), cancellationToken);
        await _publisher.PublishOverviewAsync(cancellationToken);
        return Map(bot);
    }

    public async Task EmergencyStopAsync(CancellationToken cancellationToken = default)
    {
        await _store.StopAllRunningBotsAsync("Emergency stop.", cancellationToken);
        await _store.SaveChangesAsync(cancellationToken);
        await _publisher.PublishOverviewAsync(cancellationToken);
    }

    private async Task EnsureTradeEligibleAsync(string symbol, CancellationToken cancellationToken)
    {
        IReadOnlyList<MarketScanRow> scan;
        try
        {
            scan = await _scanner.ScanAsync(cancellationToken);
        }
        catch
        {
            scan = [];
        }

        var row = scan.FirstOrDefault(item => string.Equals(item.Contract.Symbol, symbol, StringComparison.OrdinalIgnoreCase));
        var decision = row is not null
            ? _eligibility.Evaluate(row)
            : _eligibility.Evaluate(
                (await _market.GetUsdtUniverseAsync(cancellationToken))
                    .FirstOrDefault(item => string.Equals(item.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                ?? throw new DomainException(ErrorCodes.InvalidSymbol, $"{symbol} is not a Binance USD-M USDT perpetual."));
        if (!decision.Eligible)
        {
            throw new DomainException(
                ErrorCodes.ValidationFailed,
                $"{symbol} is watched but not currently eligible to trade. {decision.Reason}");
        }
    }

    private async Task<RiskProfile> ResolveRiskAsync(Guid? riskProfileId, CancellationToken cancellationToken)
    {
        if (riskProfileId is { } id && id != Guid.Empty)
        {
            var selected = await _store.GetRiskProfileByIdAsync(id, cancellationToken);
            if (selected is not null)
            {
                return selected;
            }
        }

        return await _store.GetConservativeRiskAsync(cancellationToken);
    }

    private static void EnsureStrategyEnabled(Strategy strategy)
    {
        if (!strategy.IsEnabled)
        {
            throw new DomainException(
                ErrorCodes.StrategyInvalid,
                $"{strategy.Name} is disabled. Enable it on Strategies. The template is not deleted.");
        }
    }
}
