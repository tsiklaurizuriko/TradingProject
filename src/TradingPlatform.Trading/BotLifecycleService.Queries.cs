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
    internal static BotDto Map(Bot bot) =>
        new(
            bot.Id,
            bot.Name,
            bot.Status.ToString(),
            bot.Mode.ToString(),
            bot.Symbol,
            UsdtSpotUniverse.DisplayNameOf(bot.Symbol),
            0,
            bot.Timeframe.ToBinanceInterval(),
            bot.StrategyVersion.Strategy.Name,
            bot.StrategyVersion.VersionNumber,
            bot.RiskProfile.Name,
            bot.LastError,
            bot.StartedAt,
            bot.StrategyVersion.StrategyId,
            bot.RiskProfileId,
            bot.CreatedAt,
            bot.IsNotActive);

    public async Task<PriceActionArmDto> GetPriceActionArmAsync(CancellationToken cancellationToken = default)
    {
        await ReloadPriceActionArmAsync(cancellationToken);
        return MapArm(await _store.ListStrategiesAsync(cancellationToken));
    }

    public async Task<PriceActionArmDto> SetPriceActionArmAsync(
        SetPriceActionArmRequest request,
        CancellationToken cancellationToken = default)
    {
        await ReloadPriceActionArmAsync(cancellationToken);
        var block = PriceActionArm.RejectLive(_options.EntriesEnabled, request.LiveEnabled);
        if (block is not null)
        {
            throw new DomainException(ErrorCodes.LiveTradingDisabled, block);
        }

        var price = _options.PriceAction;
        if (request.Enabled is bool enabled)
        {
            price.Enabled = enabled;
            await SaveArmAsync(PriceActionArm.EnabledKey, enabled, "Operator Price Action master. Default off. Does not start bots.", cancellationToken);
        }

        if (request.PaperEnabled is bool paper)
        {
            price.PaperEnabled = paper;
            await SaveArmAsync(PriceActionArm.PaperKey, paper, "Operator Price Action paper. Default off. Does not start bots.", cancellationToken);
        }

        if (request.LiveEnabled is bool live)
        {
            price.LiveEnabled = live;
            await SaveArmAsync(PriceActionArm.LiveKey, live, "Operator Price Action LIVE. Default off. Does not start bots.", cancellationToken);
        }

        var strategies = await _store.ListStrategiesAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(request.TemplateKey))
        {
            var key = StrategyTemplateKeys.Normalize(request.TemplateKey);
            if (!StrategyTemplateKeys.IsNearMiss(key))
            {
                throw new DomainException(ErrorCodes.ValidationFailed, "Only a near-miss strategy can be armed here.");
            }

            var on = request.CandidateEnabled == true;
            price.Candidates ??= new Dictionary<string, NearMissCandidateOptions>(StringComparer.OrdinalIgnoreCase);
            price.Candidates[key] = new NearMissCandidateOptions { Enabled = on };
            if (on && !price.Enabled)
            {
                price.Enabled = true;
                await SaveArmAsync(PriceActionArm.EnabledKey, true, "Operator Price Action master. Default off. Does not start bots.", cancellationToken);
            }

            await SaveArmAsync(
                PriceActionArm.CandidateKey(key),
                on,
                "Operator near-miss candidate. Default off. Does not start a bot.",
                cancellationToken);
            var strategy = strategies.FirstOrDefault(row =>
                string.Equals(row.TemplateKey, key, StringComparison.OrdinalIgnoreCase));
            if (strategy is not null)
            {
                strategy.IsEnabled = on;
            }
        }

        await _store.SaveChangesAsync(cancellationToken);
        return MapArm(strategies);
    }

    private async Task ReloadPriceActionArmAsync(CancellationToken cancellationToken)
    {
        var settings = await _store.GetSettingsAsync("Trading.PriceAction.", cancellationToken);
        PriceActionArm.Apply(_options.PriceAction, settings);
    }

    private Task SaveArmAsync(string key, bool value, string description, CancellationToken cancellationToken) =>
        _store.SetSettingAsync(key, value ? "true" : "false", description, cancellationToken);

    private PriceActionArmDto MapArm(IReadOnlyList<Strategy> strategies)
    {
        var price = _options.PriceAction;
        var candidates = StrategyTemplateKeys.NearMiss.Select(key =>
        {
            var hypothesis = StrategyTemplateKeys.NearMissHypothesisId(key);
            var failure = NearMissAudit.SelectedRows
                .Where(row => string.Equals(row.HypothesisId, hypothesis, StringComparison.Ordinal))
                .Select(NearMissAudit.StrictFailure)
                .FirstOrDefault() ?? "";
            var strategy = strategies.FirstOrDefault(row =>
                string.Equals(row.TemplateKey, key, StringComparison.OrdinalIgnoreCase));
            return new PriceActionCandidateArmDto(
                key,
                StrategyTemplates.DisplayName(key),
                hypothesis,
                failure,
                NearMissGate.CandidateEnabled(price, key),
                strategy?.IsEnabled ?? false,
                strategy?.Id);
        }).ToArray();

        return new PriceActionArmDto(
            price.Enabled,
            price.PaperEnabled,
            price.LiveEnabled,
            _options.EntriesEnabled,
            candidates);
    }

}
