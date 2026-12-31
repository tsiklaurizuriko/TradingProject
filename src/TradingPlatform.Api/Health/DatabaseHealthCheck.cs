using Microsoft.Extensions.Diagnostics.HealthChecks;
using TradingPlatform.Infrastructure.Persistence;

namespace TradingPlatform.Api.Health;

/// <summary>Opens a database connection. The result is public, so it never carries the connection error.</summary>
public sealed class DatabaseHealthCheck : IHealthCheck
{
    public const string Name = "database";

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private readonly TradingDbContext _db;

    public DatabaseHealthCheck(TradingDbContext db) => _db = db;

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Limit);
        try
        {
            return await _db.Database.CanConnectAsync(timeout.Token)
                ? HealthCheckResult.Healthy("Database connection opened.")
                : HealthCheckResult.Unhealthy("Database connection failed.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return HealthCheckResult.Unhealthy("Database connection timed out.");
        }
    }
}
