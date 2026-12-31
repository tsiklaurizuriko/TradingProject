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

public sealed partial class BotLifecycleService
{
    public async Task<CreateBotsResult> CreateSymbolBotsAsync(
        Guid userId,
        TradingMode mode,
        Guid strategyId,
        Guid riskProfileId,
        IReadOnlyList<string> symbols,
        CancellationToken cancellationToken = default)
    {
        if (mode != TradingMode.Live)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, $"Trading mode {mode} is not supported. Only live mode is accepted.");
        }

        var requested = (symbols ?? [])
            .Select(symbol => symbol.Trim().ToUpperInvariant())
            .Where(symbol => symbol.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (requested.Length == 0)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "Pick at least one coin.");
        }

        var user = userId == Guid.Empty
            ? await _store.GetFirstAdminAsync(cancellationToken)
            : await _store.GetUserAsync(userId, cancellationToken) ?? await _store.GetFirstAdminAsync(cancellationToken);

        var strategyVersion = await _store.GetLatestStrategyVersionAsync(strategyId, cancellationToken)
            ?? throw new DomainException(ErrorCodes.StrategyInvalid, "Strategy was not found.");
        EnsureStrategyEnabled(strategyVersion.Strategy);
        var risk = await ResolveRiskAsync(strategyVersion.Strategy.RiskProfileId ?? riskProfileId, cancellationToken);
        RiskLiveGuard.EnsureAllowed(mode, risk);

        Domain.Exchanges.ExchangeAccount account;
        if (mode == TradingMode.Live)
        {
            var live = await _credentials.GetLiveAccountAsync(user.Id, cancellationToken)
                ?? throw new DomainException(ErrorCodes.LiveTradingDisabled, "Save a Binance API key on Exchanges before creating a live bot.");
            var keys = await _credentials.GetAsync(live.Id, cancellationToken);
            if (keys is null)
            {
                throw new DomainException(ErrorCodes.LiveTradingDisabled, "Save a Binance API key on Exchanges before creating a live bot.");
            }

            account = live;
        }
        else
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "Only a live account can be used. A paper account was not created.");
        }

        var universe = (await _market.GetUsdtUniverseAsync(cancellationToken))
            .ToDictionary(row => row.Symbol, StringComparer.OrdinalIgnoreCase);
        var existing = (await _store.ListBotsAsync(cancellationToken))
            .Where(bot => bot.UserId == user.Id && bot.Mode == mode)
            .ToList();
        var created = 0;
        var skipped = 0;
        var groupNotActive = existing.Any(bot =>
            bot.StrategyVersion.StrategyId == strategyVersion.StrategyId && bot.IsNotActive);

        foreach (var name in requested)
        {
            if (!universe.TryGetValue(name, out var ranked))
            {
                skipped++;
                continue;
            }

            if (!SymbolScope.Allows(strategyVersion.Strategy.AppliesToAllSymbols, strategyVersion.Strategy.AllowedSymbolsCsv, name))
            {
                skipped++;
                continue;
            }

            var already = existing.Any(bot =>
                string.Equals(bot.Symbol, name, StringComparison.OrdinalIgnoreCase)
                && bot.StrategyVersion.StrategyId == strategyVersion.StrategyId);
            if (already)
            {
                skipped++;
                continue;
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

            var display = UsdtSpotUniverse.DisplayNameOf(name);
            var bot = new Bot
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
                Timeframe = strategyVersion.Timeframe,
                IsNotActive = groupNotActive,
                LastError = groupNotActive
                    ? "Created as not active because its group is not active."
                    : "Created. Start it when you want it to trade."
            };
            await _store.AddBotAsync(bot, cancellationToken);
            existing.Add(bot);
            created++;
        }

        if (created > 0)
        {
            await _store.SaveChangesAsync(cancellationToken);
            await _publisher.PublishOverviewAsync(cancellationToken);
        }

        _logger.LogInformation("Created {Created} {Mode} bots, skipped {Skipped}. None were started.", created, mode, skipped);
        return new CreateBotsResult(created, skipped);
    }
    public async Task<DeleteBotsResult> DeleteBotsAsync(
        IReadOnlyList<Guid> ids,
        TradingMode? requiredMode,
        CancellationToken cancellationToken = default)
    {
        var requested = (ids ?? [])
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToArray();
        if (requested.Length == 0)
        {
            throw new DomainException(ErrorCodes.ValidationFailed, "Pick at least one bot to delete.");
        }

        var deleted = 0;
        var skipped = 0;
        var now = _clock.UtcNow;
        var holding = (await _store.GetOpenPositionsForModeAsync(TradingMode.Live, cancellationToken))
            .Where(row => row.Quantity > 0m)
            .Select(row => row.BotId)
            .ToHashSet();
        foreach (var id in requested)
        {
            var bot = await _store.GetBotAsync(id, cancellationToken);
            if (bot is null || (requiredMode is { } mode && bot.Mode != mode))
            {
                skipped++;
                continue;
            }

            if (holding.Contains(bot.Id))
            {
                bot.LastError = "Not deleted: this bot still has an open position. Close it first.";
                skipped++;
                continue;
            }

            if (bot.Status == BotStatus.Running)
            {
                bot.Status = BotStatus.Stopped;
                bot.StoppedAt = now;
            }

            bot.DeletedAt = now;
            bot.LastError = "Deleted.";
            deleted++;
            await _publisher.PublishBotAsync(bot.Id, BotStatus.Stopped.ToString(), cancellationToken);
        }

        await _store.SaveChangesAsync(cancellationToken);
        if (deleted > 0)
        {
            await _publisher.PublishOverviewAsync(cancellationToken);
        }

        _logger.LogInformation("Deleted {Deleted} bots, skipped {Skipped} (missing, other mode, or holding a position).", deleted, skipped);
        return new DeleteBotsResult(deleted, skipped);
    }

}
