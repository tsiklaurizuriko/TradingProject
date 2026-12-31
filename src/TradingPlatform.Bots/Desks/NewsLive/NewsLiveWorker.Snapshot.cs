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

public sealed partial class NewsLiveWorker
{
    private void LogNews(NewsEvent item, string symbol, string decision, string? reason, string stage) =>
        _logger.LogInformation(
            "{Stage} {EventId} {Symbol} {Decision} {Confidence} {Impact} {Latency} {Model} {Reason} Sources={Sources} Headline={Headline} Assets={Assets} ProviderAssetIds={ProviderAssetIds} MappedTargets={MappedTargets}",
            stage,
            item.EventId,
            symbol,
            decision,
            item.ConfidenceScore,
            item.ImpactScore,
            item.ClassifiedAtUtc is { } classified ? NewsLatency.Milliseconds(item.DetectedAtUtc, classified) : 0,
            item.AiModel ?? string.Empty,
            reason ?? string.Empty,
            string.Join(',', item.OriginalArticles.Select(article => article.Provider).Distinct(StringComparer.OrdinalIgnoreCase)),
            string.Join(" | ", item.OriginalArticles.Select(article => article.Title).Where(title => !string.IsNullOrWhiteSpace(title)).Distinct(StringComparer.Ordinal).Select(title => title.Length <= 180 ? title : title[..180])),
            string.Join(',', item.Assets),
            string.Join(',', item.ProviderAssetIds),
            string.Join(',', item.AffectedAssets.Select(asset => asset.Symbol ?? asset.BaseAsset).Distinct(StringComparer.OrdinalIgnoreCase)));


    /// <summary>Daily and weekly figures are realized PnL plus open losses, matching the bot engine.</summary>
    private sealed record NewsLiveContext(
        LiveAccountSnapshot Account,
        IPublicMarketDataClient Market,
        decimal DailyRealizedPnl,
        (int ConsecutiveLosses, DateTimeOffset? LastLossAt) Streak,
        decimal WeeklyRealizedPnl = 0m,
        decimal? DrawdownPercent = null);
}
