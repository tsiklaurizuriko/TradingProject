using System.Collections.Concurrent;

namespace TradingPlatform.Application.Trading;

/// <summary>
/// One entry at a time per coin across strategy bots, News, Pump Shorts, and Funding Take in this process. The caller
/// holds the coin from its last "is it free" read until its order is settled, so two of them cannot both see it free.
/// </summary>
public static class CoinEntryGate
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Coins = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<IDisposable> HoldAsync(string symbol, CancellationToken cancellationToken)
    {
        var gate = Coins.GetOrAdd(symbol.Trim(), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new Hold(gate);
    }

    private sealed class Hold(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }
}
