using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Bots;
using TradingPlatform.Domain.News;
using TradingPlatform.Infrastructure.Persistence;
using TradingPlatform.News;

namespace TradingPlatform.Api.Controllers;

[ApiController]
[Route("api/trading/research/news")]
[Authorize]
public sealed class NewsDeskController : ControllerBase
{
    private readonly IHostEnvironment _environment;
    private readonly NewsOptions _news;
    private readonly NewsDatabase _store;

    public NewsDeskController(IHostEnvironment environment, IOptions<NewsOptions> news, NewsDatabase store)
    {
        _environment = environment;
        _news = news.Value;
        _store = store;
    }

    [HttpGet]
    public async Task<NewsTradingDeskDto> Get(CancellationToken cancellationToken)
    {
        var desk = NewsDesk.Read(_environment.ContentRootPath, _news.Enabled);
        var session = await _store.GetOrCreateSessionAsync(cancellationToken);
        var latestEvent = await _store.LatestEventAsync(cancellationToken);
        var latest = await _store.LatestSignalAsync(cancellationToken);
        return new NewsTradingDeskDto(
            desk.Enabled,
            session.Running,
            session.Mode,
            desk.UniverseCount,
            await _store.ArticleCountAsync(cancellationToken),
            await _store.EventCountAsync(cancellationToken),
            latestEvent is null ? null : latestEvent.PrimaryAsset + " " + latestEvent.Direction + " impact " + latestEvent.Impact.ToString("0.00"),
            latest is null ? null : latest.Symbol + " " + latest.Direction,
            latest?.NewsScore,
            latest?.MarketScore,
            latest?.FinalScore,
            latest?.RiskDecision,
            latest?.OrderDecision,
            latest?.EntryPrice,
            latest?.Quantity,
            latest?.StopLossPrice,
            latest?.TakeProfitPrice,
            latest is null ? session.LastStatus : NewsStop.Explain(latest),
            session.LastStatus,
            await _store.RecentFeedAsync(30, _news.Strategy, DateTimeOffset.UtcNow, cancellationToken),
            await _store.RecentActivityAsync(40, cancellationToken),
            HealthRows(_news, await _store.ProviderHealthAsync(cancellationToken), DateTimeOffset.UtcNow));
    }

    [HttpGet("orders")]
    public async Task<IReadOnlyList<NewsOrderRow>> Orders([FromServices] ILiveAccountCache account, CancellationToken cancellationToken)
    {
        var rows = await _store.OrdersAsync(200, cancellationToken);
        var positions = account.Current.OpenPositions;
        return rows.Select(row =>
        {
            if (row.FilledAt is null || row.ClosedAt is not null)
            {
                return row;
            }

            var position = positions.FirstOrDefault(item => string.Equals(item.Symbol, row.Coin, StringComparison.OrdinalIgnoreCase));
            return position is null ? row : row with { UnrealizedPnl = position.UnrealizedPnL };
        }).ToList();
    }

    [HttpGet("stats")]
    public Task<NewsStatsRow> Stats([FromQuery] int days = 7, CancellationToken cancellationToken = default) =>
        _store.StatsAsync(DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days, 1, 90)), cancellationToken);

    [HttpGet("activity")]
    public Task<IReadOnlyList<NewsActivityRow>> Activity([FromQuery] int take = 200, CancellationToken cancellationToken = default) =>
        _store.RecentActivityAsync(Math.Clamp(take, 1, 500), cancellationToken);

    [HttpPost("start")]
    public async Task<IActionResult> Start(CancellationToken cancellationToken)
    {
        var session = await _store.GetOrCreateSessionAsync(cancellationToken);
        session.Running = true;
        session.Mode = "Live";
        session.StartedAt = DateTimeOffset.UtcNow;
        session.StoppedAt = null;
        session.UniverseCount = NewsAssetCatalog.LoadUniverse(RepoRoot.Find(_environment.ContentRootPath)).Identities.Count;
        await _store.SaveAsync(cancellationToken);
        return Ok(new { running = true, mode = "Live", liveTrading = true });
    }

    [HttpPost("stop")]
    public async Task<IActionResult> Stop(CancellationToken cancellationToken)
    {
        var session = await _store.GetOrCreateSessionAsync(cancellationToken);
        session.Running = false;
        session.StoppedAt = DateTimeOffset.UtcNow;
        await _store.SaveAsync(cancellationToken);
        return Ok(new { running = false });
    }

    private static List<NewsProviderHealthRow> HealthRows(NewsOptions options, IReadOnlyList<NewsProviderHealth> stored, DateTimeOffset now)
    {
        var wanted = new List<(string Name, string? Disabled)>();
        foreach (var source in NewsProviderCatalog.ScheduledSources(options))
        {
            wanted.Add((source.Name, null));
        }

        foreach (var report in NewsProviderCatalog.DisabledCredentialReports(options, now))
        {
            if (wanted.All(item => item.Name != report.Provider))
            {
                wanted.Add((report.Provider, report.Error));
            }
        }

        wanted.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
        var rows = new List<NewsProviderHealthRow>(wanted.Count);
        foreach (var item in wanted)
        {
            var row = stored.FirstOrDefault(health => health.Provider == item.Name);
            if (row is null)
            {
                var enabled = item.Disabled is null;
                rows.Add(new NewsProviderHealthRow(Label(item.Name), enabled, enabled ? "Pending" : "Disabled", null, null, item.Disabled, null, null, 0, 0, 0, 0));
                continue;
            }

            rows.Add(new NewsProviderHealthRow(
                Label(row.Provider),
                row.Enabled,
                NewsProviderHealthRow.Describe(row, now),
                row.LastAttemptUtc,
                row.LastSuccessUtc,
                row.LastError,
                row.LastErrorUtc,
                row.NextEligibleUtc,
                row.FetchedCount,
                row.InsertedCount,
                row.DeduplicatedCount,
                row.RejectedCount));
        }

        return rows;
    }

    private static string Label(string name) => name.ToLowerInvariant() switch
    {
        "coindesk" => "CoinDesk API",
        "coingecko" => "CoinGecko",
        "cryptopanic" => "CryptoPanic",
        "fred" => "FRED",
        _ => name
    };
}

public sealed record NewsTradingDeskDto(
    bool Enabled,
    bool Running,
    string Mode,
    int UniverseCount,
    int Articles,
    int Events,
    string? LatestNews,
    string? Signal,
    double? NewsScore,
    double? MarketScore,
    double? FinalScore,
    string? Risk,
    string? Order,
    decimal? Entry,
    decimal? Quantity,
    decimal? StopLoss,
    decimal? TakeProfit,
    string? Reason,
    string? CollectionStatus,
    IReadOnlyList<NewsFeedRow> Items,
    IReadOnlyList<NewsActivityRow> Activity,
    IReadOnlyList<NewsProviderHealthRow> Providers);
