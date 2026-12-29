using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TradingPlatform.News;

/// <summary>
/// A coin whose next funding is at least 1% away from zero is entered a few seconds before settlement, on the side
/// that receives the payment. One second after settlement a single market order of twice the size closes that side
/// and opens the opposite one, which rides the post-settlement move for a few minutes behind a stop.
/// All times are on the Binance server clock.
/// </summary>
public sealed class FundingTakeOptions
{
    public const string SectionName = "FundingTake";

    public bool Enabled { get; set; } = true;

    /// <summary>0.01 means 1%. Binance reports the rate as a fraction.</summary>
    public decimal MinAbsFundingRate { get; set; } = 0.01m;

    public int PollSeconds { get; set; } = 15;

    public decimal MinQuoteVolume { get; set; } = 5_000_000m;

    /// <summary>The scan checks risk, margin and leverage this many seconds before settlement, so the entry itself only sends one order.</summary>
    public int ArmSecondsBefore { get; set; } = 60;

    /// <summary>The entry order is sent this many seconds before settlement.</summary>
    public int EntrySecondsBefore { get; set; } = 5;

    /// <summary>If the entry cannot go out at least this many seconds before settlement, it is skipped. A later fill can miss the payment.</summary>
    public int LatestEntrySecondsBefore { get; set; } = 2;

    /// <summary>The flip order is sent this many seconds after settlement. Before settlement the position would not be paid.</summary>
    public int FlipSecondsAfter { get; set; } = 1;

    /// <summary>A flip that could not go out within this many seconds of its time is dropped, and the receiving side is closed instead.</summary>
    public int FlipGraceSeconds { get; set; } = 10;

    /// <summary>The opposite side opened by the flip is closed at the market after this many seconds.</summary>
    public int ShortHoldSeconds { get; set; } = 300;

    /// <summary>Stop on the opposite side, in percent from its entry. Last-price trigger, placed on the exchange right after the flip.</summary>
    public decimal ShortStopPercent { get; set; } = 2m;

    public decimal EntryMarginUsdt { get; set; } = 100m;

    public decimal Leverage { get; set; } = 2m;

    public int MaxOpen { get; set; } = 3;

    public decimal MaxPortfolioRiskPercent { get; set; } = 6m;
}

public static class FundingTakeSignals
{
    public const string Long = "LONG";
    public const string Short = "SHORT";
    public const string NoTrade = "NO_TRADE";
}

/// <summary>Where one Funding Take event stands. Saved with the ticket so a restart resumes at the right step.</summary>
public static class FundingTakePhases
{
    /// <summary>Risk is checked and the coin is prepared. No order yet.</summary>
    public const string Armed = "Armed";

    /// <summary>The receiving side is open and waits for settlement.</summary>
    public const string Receive = "Receive";

    /// <summary>The flip filled. The opposite side is open behind its stop.</summary>
    public const string Opposite = "Opposite";

    public const string Closed = "Closed";
}

public enum FundingTakeStep
{
    WaitForEntry,
    DropBeforeEntry,
    Flip,
    CloseReceive,
    HoldOpposite,
    CloseOpposite,
    Done
}

public sealed record FundingTakeDecision(
    string Symbol,
    string Signal,
    string Reason,
    decimal Rate,
    DateTimeOffset? FundingAt,
    decimal MarkPrice);

public static class FundingTake
{
    public const string EntrySuffix = "";
    public const string FlipSuffix = "-fl";
    public const string StopSuffix = "-sl";
    public const string TakeSuffix = "-tp";
    public const string CloseSuffix = "-cl";

    /// <summary>
    /// Negative funding: shorts pay longs, so the receiving side is long.
    /// Positive funding: longs pay shorts, so the receiving side is short.
    /// </summary>
    public static string? SideFor(decimal rate, decimal minAbs)
    {
        if (minAbs <= 0m)
        {
            return null;
        }

        if (rate <= -minAbs)
        {
            return FundingTakeSignals.Long;
        }

        if (rate >= minAbs)
        {
            return FundingTakeSignals.Short;
        }

        return null;
    }

    public static string Opposite(string side) =>
        IsLong(side) ? FundingTakeSignals.Short : FundingTakeSignals.Long;

    public static bool IsLong(string side) =>
        string.Equals(side, FundingTakeSignals.Long, StringComparison.OrdinalIgnoreCase)
        || string.Equals(side, "Long", StringComparison.OrdinalIgnoreCase);

    public static DateTimeOffset EntryAt(DateTimeOffset fundingAt, FundingTakeOptions options) =>
        fundingAt.AddSeconds(-Math.Max(1, options.EntrySecondsBefore));

    public static DateTimeOffset LatestEntryAt(DateTimeOffset fundingAt, FundingTakeOptions options) =>
        fundingAt.AddSeconds(-Math.Clamp(options.LatestEntrySecondsBefore, 1, Math.Max(1, options.EntrySecondsBefore)));

    public static DateTimeOffset FlipAt(DateTimeOffset fundingAt, FundingTakeOptions options) =>
        fundingAt.AddSeconds(Math.Max(1, options.FlipSecondsAfter));

    public static DateTimeOffset LatestFlipAt(DateTimeOffset fundingAt, FundingTakeOptions options) =>
        FlipAt(fundingAt, options).AddSeconds(Math.Max(1, options.FlipGraceSeconds));

    public static DateTimeOffset OppositeExitAt(DateTimeOffset oppositeOpenedAt, FundingTakeOptions options) =>
        oppositeOpenedAt.AddSeconds(Math.Max(1, options.ShortHoldSeconds));

    /// <summary>The scan prepares a coin inside this window. It must leave enough time to finish the checks before the entry second.</summary>
    public static bool InArmWindow(DateTimeOffset now, DateTimeOffset fundingAt, FundingTakeOptions options)
    {
        var left = fundingAt - now;
        var open = TimeSpan.FromSeconds(Math.Max(options.ArmSecondsBefore, options.EntrySecondsBefore + 10));
        var close = TimeSpan.FromSeconds(Math.Max(1, options.EntrySecondsBefore) + 5);
        return left <= open && left >= close;
    }

    /// <summary>
    /// Binance settles funding on whole hours (1h, 4h and 8h coins alike), so new coins are looked for only
    /// in the last minute or so before each hour. The rest of the hour sends nothing to Binance.
    /// </summary>
    public static bool InScanWindow(DateTimeOffset serverNow, FundingTakeOptions options)
    {
        var utc = serverNow.UtcDateTime;
        var nextHour = new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero).AddHours(1);
        var left = nextHour - serverNow;
        var open = TimeSpan.FromSeconds(Math.Max(options.ArmSecondsBefore, options.EntrySecondsBefore + 10) + Math.Max(5, options.PollSeconds));
        var close = TimeSpan.FromSeconds(Math.Max(1, options.EntrySecondsBefore) + 5);
        return left <= open && left >= close;
    }

    public static FundingTakeDecision Decide(
        string symbol,
        decimal rate,
        DateTimeOffset? fundingAt,
        decimal markPrice,
        DateTimeOffset now,
        FundingTakeOptions options)
    {
        if (markPrice <= 0m)
        {
            return new FundingTakeDecision(symbol, FundingTakeSignals.NoTrade, "No mark price. No order.", rate, fundingAt, markPrice);
        }

        if (fundingAt is not { } at)
        {
            return new FundingTakeDecision(symbol, FundingTakeSignals.NoTrade, "Next funding time is missing. No order.", rate, fundingAt, markPrice);
        }

        var side = SideFor(rate, options.MinAbsFundingRate);
        if (side is null)
        {
            return new FundingTakeDecision(
                symbol,
                FundingTakeSignals.NoTrade,
                "Funding is inside ±" + Percent(options.MinAbsFundingRate) + ". No order.",
                rate,
                at,
                markPrice);
        }

        if (at <= now)
        {
            return new FundingTakeDecision(symbol, FundingTakeSignals.NoTrade, "This funding time has already passed. No order.", rate, at, markPrice);
        }

        if (!InArmWindow(now, at, options))
        {
            var reason = at - now > TimeSpan.FromSeconds(options.ArmSecondsBefore)
                ? "Waiting until " + options.ArmSecondsBefore.ToString(CultureInfo.InvariantCulture) + " seconds before funding."
                : "Too close to funding to prepare the order.";
            return new FundingTakeDecision(symbol, FundingTakeSignals.NoTrade, reason, rate, at, markPrice);
        }

        var pay = IsLong(side) ? "Negative funding pays the long." : "Positive funding pays the short.";
        return new FundingTakeDecision(
            symbol,
            side,
            pay + " Opens " + options.EntrySecondsBefore.ToString(CultureInfo.InvariantCulture)
                + "s before settlement and flips " + options.FlipSecondsAfter.ToString(CultureInfo.InvariantCulture) + "s after.",
            rate,
            at,
            markPrice);
    }

    /// <summary>What a ticket in <paramref name="phase"/> must do at server time <paramref name="serverNow"/>.</summary>
    public static FundingTakeStep NextStep(
        string? phase,
        DateTimeOffset fundingAt,
        DateTimeOffset? oppositeOpenedAt,
        DateTimeOffset serverNow,
        FundingTakeOptions options)
    {
        switch (phase)
        {
            case FundingTakePhases.Armed:
                return serverNow <= LatestEntryAt(fundingAt, options) ? FundingTakeStep.WaitForEntry : FundingTakeStep.DropBeforeEntry;
            case FundingTakePhases.Opposite:
                return oppositeOpenedAt is { } opened && serverNow < OppositeExitAt(opened, options)
                    ? FundingTakeStep.HoldOpposite
                    : FundingTakeStep.CloseOpposite;
            case FundingTakePhases.Closed:
                return FundingTakeStep.Done;
            default:
                return serverNow <= LatestFlipAt(fundingAt, options) ? FundingTakeStep.Flip : FundingTakeStep.CloseReceive;
        }
    }

    /// <summary>
    /// One order of twice the receiving size: the first half closes the receiving side, the rest opens the opposite side.
    /// Returns what is left on each side after <paramref name="filled"/> of that order executed.
    /// </summary>
    public static (decimal ReceiveLeft, decimal OppositeOpen) AfterFlip(decimal receiveQuantity, decimal filled)
    {
        if (receiveQuantity <= 0m)
        {
            return (0m, 0m);
        }

        var done = Math.Clamp(filled, 0m, receiveQuantity * 2m);
        return done <= receiveQuantity ? (receiveQuantity - done, 0m) : (0m, done - receiveQuantity);
    }

    /// <summary>Stop for <paramref name="side"/>, rounded to the tick away from the entry so the distance is never under the percent.</summary>
    public static decimal StopPrice(string side, decimal entry, decimal stopPercent, decimal tickSize = 0m)
    {
        if (entry <= 0m)
        {
            return 0m;
        }

        var distance = Math.Max(0.1m, stopPercent) / 100m;
        var raw = IsLong(side) ? entry * (1m - distance) : entry * (1m + distance);
        if (tickSize <= 0m)
        {
            return raw;
        }

        var steps = raw / tickSize;
        var rounded = (IsLong(side) ? Math.Floor(steps) : Math.Ceiling(steps)) * tickSize;
        return rounded > 0m ? rounded : tickSize;
    }

    public static bool StopHit(string side, decimal entry, decimal price, decimal stopPercent)
    {
        if (entry <= 0m || price <= 0m || stopPercent <= 0m)
        {
            return false;
        }

        var move = IsLong(side) ? (entry - price) / entry : (price - entry) / entry;
        return move >= stopPercent / 100m;
    }

    public static decimal PricePnl(string side, decimal entry, decimal mark, decimal quantity)
    {
        if (entry <= 0m || mark <= 0m || quantity <= 0m)
        {
            return 0m;
        }

        var diff = IsLong(side) ? mark - entry : entry - mark;
        return diff * quantity;
    }

    /// <summary>USDT the position receives at settlement. Negative means this side pays.</summary>
    public static decimal FundingCash(string side, decimal rate, decimal quantity, decimal price)
    {
        if (quantity <= 0m || price <= 0m)
        {
            return 0m;
        }

        var notional = quantity * price;
        return IsLong(side) ? -rate * notional : rate * notional;
    }

    /// <summary>
    /// The predicted rate changed sign, so holding into settlement would pay instead of receive.
    /// </summary>
    public static bool FundingFlipped(string side, decimal currentRate) =>
        IsLong(side) ? currentRate > 0m : currentRate < 0m;

    /// <summary>Local-to-Binance clock offset from one round trip: the server stamp is taken as the midpoint.</summary>
    public static TimeSpan ClockOffset(DateTimeOffset sentLocal, DateTimeOffset receivedLocal, DateTimeOffset server) =>
        server - (sentLocal + (receivedLocal - sentLocal) / 2);

    public static string ClientOrderId(string symbol, DateTimeOffset fundingAt)
    {
        var key = "fund|" + symbol.ToUpperInvariant() + "|" + fundingAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return "fund-" + Convert.ToHexString(hash)[..20].ToLowerInvariant();
    }

    public static string Percent(decimal rate) =>
        (rate * 100m).ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture) + "%";
}
