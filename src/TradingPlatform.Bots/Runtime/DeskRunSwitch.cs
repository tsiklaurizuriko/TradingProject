using TradingPlatform.Application.Trading;

namespace TradingPlatform.Bots;

/// <summary>
/// Operator Start/Stop for the scan desks. A missing setting keeps the desk on, which is the old always-on behavior.
/// Config Enabled=false still wins: the desk stays off until config allows it.
/// </summary>
public static class DeskRunSwitch
{
    public const string PumpKey = "Trading.Desks.PumpShorts.Running";
    public const string FundingKey = "Trading.Desks.FundingTake.Running";

    public static async Task<bool> IsOnAsync(ITradingStore store, string key, CancellationToken cancellationToken)
    {
        try
        {
            var settings = await store.GetSettingsAsync(key, cancellationToken);
            if (!settings.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw))
            {
                return true;
            }

            return string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // An operator Stop must not turn into Start because the database did not answer. Open positions are managed either way.
            return false;
        }
    }

    public static async Task SetAsync(ITradingStore store, string key, bool on, string description, CancellationToken cancellationToken)
    {
        await store.SetSettingAsync(key, on ? "true" : "false", description, cancellationToken);
        await store.SaveChangesAsync(cancellationToken);
    }
}
