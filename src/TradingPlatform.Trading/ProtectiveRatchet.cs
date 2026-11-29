using TradingPlatform.Domain.Positions;
using TradingPlatform.Strategies.Engine;

namespace TradingPlatform.Trading;

public readonly record struct ProtectiveRatchetDecision(
    decimal StopLoss,
    decimal TakeProfit,
    bool StopMoved,
    bool TakeMoved);

/// <summary>
/// Tightens a working stop after the trade is already in profit. The stop never moves
/// back out. The take profit stays at the price the strategy configured, except Shock Fade:
/// once that trade is in profit its take walks further ahead of the move, and the stop
/// trails behind so a bounce banks the drop instead of the original target filling first.
/// </summary>
public static class ProtectiveRatchet
{
    public const decimal FeeBuffer = 0.002m;
    public const decimal MinimumStep = 0.01m;

    public static ProtectiveRatchetDecision? TryAdvance(
        string? templateKey,
        PositionSide side,
        decimal entry,
        decimal currentStop,
        decimal currentTake,
        decimal mark,
        decimal tickSize)
    {
        if (PolicyFor(templateKey) is not { } policy || entry <= 0m || mark <= 0m || currentStop <= 0m)
        {
            return null;
        }

        var shortSide = side == PositionSide.Short;
        var profit = shortSide ? (entry - mark) / entry : (mark - entry) / entry;
        var stop = currentStop;
        var take = currentTake;
        var stopMoved = false;
        var takeMoved = false;
        if (profit >= policy.Arm)
        {
            var clearance = Clearance(entry, tickSize);
            var candidate = CandidateStop(policy, shortSide, entry, mark);
            candidate = LiveProtectivePrices.RoundToTick(candidate, tickSize, down: !shortSide);
            var safe = shortSide ? candidate > mark + clearance : candidate < mark - clearance;
            var tighter = shortSide ? candidate < currentStop : candidate > currentStop;
            if (safe && tighter && Math.Abs(candidate - currentStop) >= entry * MinimumStep)
            {
                stop = candidate;
                stopMoved = true;
            }

            if (policy.Follow > 0m && currentTake > 0m)
            {
                var ahead = shortSide ? mark * (1m - policy.Follow) : mark * (1m + policy.Follow);
                ahead = LiveProtectivePrices.RoundToTick(ahead, tickSize, down: shortSide);
                var further = shortSide ? ahead < currentTake : ahead > currentTake;
                var stillAhead = shortSide ? ahead < mark - clearance : ahead > mark + clearance;
                if (further && stillAhead && Math.Abs(ahead - currentTake) >= entry * MinimumStep)
                {
                    take = ahead;
                    takeMoved = true;
                }
            }
        }

        if (!stopMoved && !takeMoved)
        {
            return null;
        }

        return new ProtectiveRatchetDecision(stop, take, stopMoved, takeMoved);
    }

    /// <summary>
    /// Moves the stop to the strategy's own trail (the Hold <c>SuggestedStop</c>) for templates whose
    /// stop is the strategy's, matching the backtest. Tighten only, and never onto the wrong side of the mark.
    /// </summary>
    public static decimal? TryTrailStrategyStop(
        string? templateKey,
        PositionSide side,
        decimal entry,
        decimal currentStop,
        decimal strategyStop,
        decimal mark,
        decimal tickSize)
    {
        if (!StrategyTemplateKeys.LocksStrategyStop(templateKey)
            || entry <= 0m || mark <= 0m || currentStop <= 0m || strategyStop <= 0m)
        {
            return null;
        }

        var shortSide = side == PositionSide.Short;
        var candidate = LiveProtectivePrices.RoundToTick(strategyStop, tickSize, down: !shortSide);
        var tighter = shortSide ? candidate < currentStop : candidate > currentStop;
        return tighter
            && SafeStop(side, mark, candidate, Clearance(entry, tickSize))
            && Math.Abs(candidate - currentStop) >= entry * MinimumStep
                ? candidate
                : null;
    }

    public static bool RestoresBookTake(string? templateKey) =>
        StrategyTemplateKeys.Normalize(templateKey) is
            StrategyTemplateKeys.ImpulseCatch or
            StrategyTemplateKeys.FAdxSma or
            StrategyTemplateKeys.TripleSupertrend;

    /// <summary>
    /// Pulls a take that was pushed out to +100% or −50% back to the configured target.
    /// When that target is already through the mark, <paramref name="alreadyReached"/> is set
    /// so the position can close instead of resting an order on the wrong side of price.
    /// </summary>
    public static bool TryRestoreBookTake(
        string? templateKey,
        PositionSide side,
        decimal mark,
        decimal bookTake,
        decimal workingTake,
        decimal tickSize,
        out decimal take,
        out bool alreadyReached)
    {
        take = workingTake;
        alreadyReached = false;
        if (!RestoresBookTake(templateKey) || mark <= 0m || bookTake <= 0m || workingTake <= 0m)
        {
            return false;
        }

        var shortSide = side == PositionSide.Short;
        var bookIsCloser = shortSide ? bookTake > workingTake : bookTake < workingTake;
        var tolerance = Math.Max(tickSize > 0m ? tickSize : 0m, mark * 0.002m);
        if (!bookIsCloser || Math.Abs(bookTake - workingTake) < tolerance)
        {
            return false;
        }

        take = bookTake;
        var clearance = Clearance(0m, tickSize);
        var stillAhead = shortSide ? bookTake < mark - clearance : bookTake > mark + clearance;
        alreadyReached = !stillAhead;
        return true;
    }

    public static decimal OpeningTake(
        string? templateKey,
        PositionSide side,
        decimal entry,
        decimal stop,
        decimal bookTake,
        decimal mark,
        decimal tickSize)
    {
        if (entry <= 0m || stop <= 0m || bookTake <= 0m)
        {
            return bookTake;
        }

        var price = mark > 0m ? mark : entry;
        return TryAdvance(templateKey, side, entry, stop, bookTake, price, tickSize) is { TakeMoved: true } moved
            ? moved.TakeProfit
            : bookTake;
    }

    public static decimal KeepTighterStop(
        PositionSide side,
        decimal mark,
        decimal profileStop,
        decimal storedStop,
        decimal tickSize)
    {
        if (mark <= 0m)
        {
            return profileStop > 0m ? profileStop : storedStop;
        }

        var clearance = Clearance(0m, tickSize);
        var best = 0m;
        foreach (var price in new[] { profileStop, storedStop })
        {
            if (!SafeStop(side, mark, price, clearance))
            {
                continue;
            }

            best = best == 0m ? price : side == PositionSide.Short ? Math.Min(best, price) : Math.Max(best, price);
        }

        return best;
    }

    public static decimal KeepFurtherTake(
        PositionSide side,
        decimal mark,
        decimal profileTake,
        decimal storedTake,
        decimal tickSize)
    {
        if (mark <= 0m)
        {
            return profileTake > 0m ? profileTake : storedTake;
        }

        var clearance = Clearance(0m, tickSize);
        var best = 0m;
        foreach (var price in new[] { profileTake, storedTake })
        {
            if (!SafeTake(side, mark, price, clearance))
            {
                continue;
            }

            best = best == 0m ? price : side == PositionSide.Short ? Math.Min(best, price) : Math.Max(best, price);
        }

        return best;
    }

    private static decimal CandidateStop(Policy policy, bool shortSide, decimal entry, decimal mark)
    {
        var breakeven = shortSide ? entry * (1m - FeeBuffer) : entry * (1m + FeeBuffer);
        if (policy.Trail <= 0m)
        {
            return breakeven;
        }

        var trailed = shortSide ? mark * (1m + policy.Trail) : mark * (1m - policy.Trail);
        return shortSide ? Math.Min(breakeven, trailed) : Math.Max(breakeven, trailed);
    }

    private static decimal Clearance(decimal entry, decimal tickSize)
    {
        var tick = tickSize > 0m ? tickSize : 0.00000001m;
        var step = entry > 0m ? entry * 0.001m : 0m;
        return Math.Max(tick, step);
    }

    private static bool SafeStop(PositionSide side, decimal mark, decimal price, decimal clearance) =>
        price > 0m && (side == PositionSide.Short ? price > mark + clearance : price < mark - clearance);

    private static bool SafeTake(PositionSide side, decimal mark, decimal price, decimal clearance) =>
        price > 0m && (side == PositionSide.Short ? price < mark - clearance : price > mark + clearance);

    private static Policy? PolicyFor(string? templateKey) => StrategyTemplateKeys.Normalize(templateKey) switch
    {
        StrategyTemplateKeys.ImpulseCatch => new Policy(0.20m, Trail: 0.30m),
        StrategyTemplateKeys.FAdxSma => new Policy(0.03m, Trail: 0m),
        StrategyTemplateKeys.TripleSupertrend => new Policy(0.10m, Trail: 0m),
        StrategyTemplateKeys.EmaRsiTrend => new Policy(0.10m, Trail: 0m),
        StrategyTemplateKeys.FlowZone => new Policy(0.08m, Trail: 0m),
        StrategyTemplateKeys.ObsShockFade => new Policy(0.04m, Trail: 0.08m, Follow: 0.08m),
        _ => null
    };

    /// <summary>
    /// <paramref name="Trail"/> is the distance under the mark, 0 for breakeven only. Impulse Catch arms at +20%
    /// and trails 30%: a tighter exchange trail stopped pump rides out in normal pullbacks (docs/PUMP_RIDE_LIVE.md).
    /// <paramref name="Follow"/> walks the take that far ahead of the mark. 0 leaves the configured take in place.
    /// </summary>
    private readonly record struct Policy(decimal Arm, decimal Trail, decimal Follow = 0m);
}
