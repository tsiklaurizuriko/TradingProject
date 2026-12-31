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
    private async Task AnalyzeNewsAsync(NewsOptions options, NewsAssetCatalog catalog, IReadOnlyList<NewsEvent> events, IServiceProvider services, NewsDatabase database, CancellationToken cancellationToken)
    {
        var errors = options.Ai.Validate();
        if (errors.Count > 0 || !options.Ai.HasKey())
        {
            var reason = errors.Count > 0 ? string.Join(" ", errors) : "News AI is enabled but News:Ai:ApiKey is empty.";
            foreach (var item in events)
            {
                if (!NewsAssetCatalog.NamesListedCoin(item))
                {
                    MarkNotACoin(item);
                    LogNews(item, string.Empty, "NO_TRADE", NewsRejection.UnknownAsset, "NewsNotACoin");
                    continue;
                }

                DeepNewsAnalyzer.MarkFailed(item, "Failed", reason, DateTimeOffset.UtcNow, options.Ai.Provider, options.Ai.FastModel, options.Ai.PromptVersion);
                LogNews(item, item.PrimaryAsset ?? string.Empty, "NO_TRADE", reason, "NewsAiFailed");
            }

            return;
        }

        var analyzer = new DeepNewsAnalyzer(options, services.GetRequiredService<INewsLanguageModel>(), _logger);
        var keys = events.Select(item => item.EventId).Where(key => !string.IsNullOrWhiteSpace(key)).Distinct(StringComparer.Ordinal).ToList();
        var completed = await database.CompletedAnalysisRawAsync(keys, cancellationToken);
        var clock = DateTimeOffset.UtcNow;
        foreach (var item in events)
        {
            if (await database.HasFinalSignalAsync(item.EventId, cancellationToken))
            {
                continue;
            }

            if (!NewsAssetCatalog.NamesListedCoin(item))
            {
                MarkNotACoin(item);
                LogNews(item, string.Empty, "NO_TRADE", NewsRejection.UnknownAsset, "NewsNotACoin");
                continue;
            }

            if (!NewsAiGate.ShouldAnalyze(item.PublishedAtUtc, clock, options.Strategy.MaxNewsAgeMinutes, alreadyAnalyzed: false))
            {
                item.AnalysisStatus = "Skipped";
                item.AnalysisError = "The story is outside the age limit. It was not sent to the model.";
                LogNews(item, item.PrimaryAsset ?? string.Empty, "NO_TRADE", NewsRejection.NewsTooOld, "NewsDeduplicated");
                continue;
            }

            if (completed.TryGetValue(item.EventId, out var raw)
                && DeepNewsAnalyzer.TryRestore(item, raw, catalog, item.ClassifiedAtUtc ?? clock, options))
            {
                continue;
            }

            LogNews(item, item.PrimaryAsset ?? string.Empty, string.Empty, null, "NewsReceived");
            try
            {
                await analyzer.AnalyzeAsync(item, catalog, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                DeepNewsAnalyzer.MarkFailed(item, "Failed", ex.Message, DateTimeOffset.UtcNow, options.Ai.Provider, options.Ai.FastModel, options.Ai.PromptVersion);
                LogNews(item, item.PrimaryAsset ?? string.Empty, "NO_TRADE", ex.Message, "NewsAiFailed");
            }
        }
    }

    private async Task<IReadOnlyDictionary<string, NewsMarketFacts>> BuildFactsAsync(
        NewsOptions options,
        IPublicMarketDataClient market,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<MarketCandle>>> books,
        IReadOnlyList<NewsEvent> events,
        DateTimeOffset decisionTime,
        CancellationToken cancellationToken)
    {
        var symbols = books.Keys.ToList();
        var tickers = new Dictionary<string, FuturesBookTicker>(StringComparer.OrdinalIgnoreCase);
        var funding = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var volume = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var row in await market.GetBookTickersAsync(cancellationToken))
            {
                tickers[row.Symbol] = row;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "News market book was unavailable.");
        }

        try
        {
            foreach (var row in await market.GetPremiumIndexAsync(cancellationToken))
            {
                funding[row.Symbol] = row.LastFundingRate;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "News funding was unavailable.");
        }

        try
        {
            foreach (var row in await market.GetUsdtUniverseAsync(cancellationToken))
            {
                volume[row.Symbol] = row.QuoteVolume;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "News liquidity was unavailable.");
        }

        var oi = new ConcurrentDictionary<string, (decimal? Previous, decimal? Latest)>(StringComparer.OrdinalIgnoreCase);
        await Parallel.ForEachAsync(symbols, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken }, async (symbol, token) =>
        {
            try
            {
                oi[symbol] = await market.GetOpenInterestPairAsync(symbol, token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Open interest was unavailable for {Symbol}", symbol);
            }
        });

        books.TryGetValue("BTCUSDT", out var btcBook);
        var btc = NewsMarketFactsBuilder.FromCandles("BTCUSDT", btcBook, decisionTime, decisionTime, options);
        var result = new Dictionary<string, NewsMarketFacts>(StringComparer.OrdinalIgnoreCase);
        foreach (var symbol in symbols)
        {
            tickers.TryGetValue(symbol, out var book);
            oi.TryGetValue(symbol, out var interest);
            var extras = new NewsMarketExtras(
                book?.Bid,
                book?.Ask,
                volume.TryGetValue(symbol, out var quote) ? quote : null,
                interest.Latest,
                interest.Previous,
                funding.TryGetValue(symbol, out var rate) ? rate : null,
                null,
                true,
                true,
                true);
            var detected = events
                .Where(item => item.AffectedAssets.Any(asset => string.Equals(asset.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                    || item.Assets.Any(asset => string.Equals(asset + "USDT", symbol, StringComparison.OrdinalIgnoreCase)))
                .Select(item => item.DetectedAtUtc)
                .DefaultIfEmpty(decisionTime)
                .Min();
            result[symbol] = NewsMarketFactsBuilder.FromCandles(symbol, books[symbol], decisionTime, detected, options, extras, btc);
            _logger.LogInformation(
                "{Stage} {EventId} {Symbol} {Decision} {Confidence} {Impact} {Latency} {Model} {Reason}",
                "MarketContextCreated",
                string.Empty,
                symbol,
                string.Empty,
                0,
                0,
                0,
                options.Ai.FastModel,
                result[symbol].MissingRequired ? "missing" : "ready");
        }

        return result;
    }

    private async Task SaveAiDecisionAsync(
        NewsDatabase database,
        NewsTradeExecution? execution,
        Dictionary<string, Guid> analyses,
        StoredNewsEvent stored,
        NewsEvent source,
        NewsMarketDecision decision,
        IReadOnlyDictionary<string, NewsMarketFacts> facts,
        string proposed,
        string direction,
        string? rejection,
        NewsRiskHandoff handoff,
        decimal price,
        decimal quantity,
        decimal fees,
        DateTimeOffset? orderRequested,
        DateTimeOffset? orderAccepted,
        DateTimeOffset? orderFilled,
        string? exchangeId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!analyses.TryGetValue(source.EventId, out var analysisId))
        {
            var classified = source.ClassifiedAtUtc ?? now;
            var analysis = new NewsAnalysis
            {
                StoredNewsEventId = stored.Id,
                EventDedupKey = source.EventId,
                Provider = source.AiProvider ?? string.Empty,
                Model = source.AiModel ?? string.Empty,
                PromptVersion = source.PromptVersion ?? string.Empty,
                Status = string.IsNullOrWhiteSpace(source.AnalysisStatus) ? "Failed" : source.AnalysisStatus,
                EventType = source.EventType.ToString(),
                VerificationStatus = source.VerificationStatus,
                SourceReliability = source.SourceReliability,
                OverallConfidence = (int)Math.Round(source.ConfidenceScore * 100),
                Impact = (int)Math.Round(source.ImpactScore * 100),
                Novelty = (int)Math.Round(source.NoveltyScore * 100),
                AlreadyPricedIn = source.AlreadyPricedIn,
                ExpectedHorizon = source.ExpectedHorizonMinutes + "m",
                MarketMechanism = source.MarketMechanism,
                AffectedAssetsJson = JsonSerializer.Serialize(source.AffectedAssets),
                RiskFlagsJson = JsonSerializer.Serialize(source.RiskFlags),
                ShouldConsiderTrading = source.ShouldConsiderTrading,
                RawJson = source.Reason,
                ArticleIds = string.Join(',', source.OriginalArticles.Select(article => article.Id)),
                PublishedAtUtc = source.PublishedAtUtc,
                DetectedAtUtc = source.DetectedAtUtc,
                ClassifiedAtUtc = classified,
                DetectionLatencyMs = NewsLatency.Milliseconds(source.PublishedAtUtc, source.DetectedAtUtc),
                ClassificationLatencyMs = NewsLatency.Milliseconds(source.DetectedAtUtc, classified)
            };
            await database.AddAnalysisAsync(analysis, cancellationToken);
            analysisId = analysis.Id;
            analyses[source.EventId] = analysisId;
        }

        facts.TryGetValue(decision.Symbol, out var fact);
        var row = new NewsTradingDecision
        {
            StoredNewsEventId = stored.Id,
            NewsAnalysisId = analysisId,
            EventDedupKey = source.EventId,
            Symbol = decision.Symbol,
            Decision = direction,
            ProposedDirection = proposed,
            RejectionReason = rejection,
            Confidence = (int)Math.Round(source.ConfidenceScore * 100),
            Impact = (int)Math.Round(source.ImpactScore * 100),
            Novelty = (int)Math.Round(source.NoveltyScore * 100),
            AlreadyPricedIn = source.AlreadyPricedIn,
            ExpectedHorizon = source.ExpectedHorizonMinutes + "m",
            MarketContextJson = JsonSerializer.Serialize(fact),
            ArticleIds = string.Join(',', source.OriginalArticles.Select(article => article.Id)),
            RiskDecision = handoff.RiskDecision,
            RiskReason = handoff.RiskReason,
            PublishedAtUtc = source.PublishedAtUtc,
            DetectedAtUtc = source.DetectedAtUtc,
            ClassifiedAtUtc = source.ClassifiedAtUtc,
            DecisionAtUtc = now
        };
        await database.AddTradingDecisionAsync(row, cancellationToken);
        await database.AddDecisionAuditAsync(new NewsDecisionAudit
        {
            EventDedupKey = source.EventId,
            Symbol = decision.Symbol,
            Decision = direction,
            RejectionReason = rejection,
            Provider = source.AiProvider ?? string.Empty,
            Model = source.AiModel ?? string.Empty,
            PromptVersion = source.PromptVersion ?? string.Empty,
            DecisionAtUtc = now,
            PayloadJson = JsonSerializer.Serialize(new
            {
                source.EventId,
                articleIds = source.OriginalArticles.Select(article => article.Id).ToArray(),
                source.PublishedAtUtc,
                source.DetectedAtUtc,
                source.ClassifiedAtUtc,
                decisionAt = now,
                orderRequested,
                orderAccepted,
                orderFilled,
                source.AiProvider,
                source.AiModel,
                source.PromptVersion,
                eventType = source.EventType.ToString(),
                source.VerificationStatus,
                source.AffectedAssets,
                proposed,
                direction,
                source.ConfidenceScore,
                source.ImpactScore,
                source.NoveltyScore,
                source.AlreadyPricedIn,
                source.ExpectedHorizonMinutes,
                market = fact,
                rejection,
                handoff.RiskDecision,
                exchangeId,
                entry = price,
                quantity,
                fees,
                newsToFillLatencyMs = orderFilled is { } filled ? NewsLatency.Milliseconds(source.PublishedAtUtc, filled) : (long?)null
            })
        }, cancellationToken);

        if (execution is not null)
        {
            // Written before the order went out. Only the links to this decision are added here.
            execution.NewsTradingDecisionId = row.Id;
            execution.FundingRate = fact?.FundingRate;
            execution.RiskReason = handoff.RiskReason;
            execution.OrderAcceptedAtUtc = orderAccepted;
            execution.NewsToFillLatencyMs = orderFilled is { } at ? NewsLatency.Milliseconds(source.PublishedAtUtc, at) : null;
            await database.SaveAsync(cancellationToken);
            return;
        }

        if (handoff.Request is null)
        {
            return;
        }

        await database.AddTradeExecutionAsync(new NewsTradeExecution
        {
            NewsTradingDecisionId = row.Id,
            EventDedupKey = source.EventId,
            Symbol = decision.Symbol,
            Side = proposed,
            ClientOrderId = handoff.Request.ClientOrderId,
            ExchangeOrderId = exchangeId,
            EntryPrice = price,
            Quantity = quantity,
            Fees = fees,
            FundingRate = fact?.FundingRate,
            StopLossPrice = handoff.StopLossPrice,
            TakeProfitPrice = handoff.TakeProfitPrice,
            RiskDecision = handoff.RiskDecision,
            RiskReason = handoff.RiskReason,
            ExpectedHorizonMinutes = source.ExpectedHorizonMinutes,
            OrderRequestedAtUtc = orderRequested,
            OrderAcceptedAtUtc = orderAccepted,
            OrderFilledAtUtc = orderFilled,
            NewsToFillLatencyMs = orderFilled is { } filledAt ? NewsLatency.Milliseconds(source.PublishedAtUtc, filledAt) : null,
            Status = handoff.OrderDecision
        }, cancellationToken);
    }

}
