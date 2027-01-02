using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TradingPlatform.Domain.Market;

namespace TradingPlatform.News;

public static class UnexplainedPumpSignals
{
    public const string Short = "SHORT";
    public const string NoTrade = "NO_TRADE";
}

public sealed record PumpMove(
    decimal OneDayRise,
    decimal TwoDayRise,
    decimal Rise,
    int DaySpan,
    decimal PumpHigh);

public sealed record PumpHeadline(string Title, string Body, string Source, DateTimeOffset PublishedAt);

public sealed record PumpNewsBundle(bool InternetOk, IReadOnlyList<PumpHeadline> Headlines, string Failure)
{
    public static PumpNewsBundle Failed(string reason) => new(false, [], reason);

    public static PumpNewsBundle Ready(IReadOnlyList<PumpHeadline> headlines) => new(true, headlines, string.Empty);
}

public sealed record PumpNewsVerdict(bool Searched, bool CatalystFound, string Reason, string? Headline = null)
{
    public static PumpNewsVerdict Incomplete(string reason) => new(false, false, reason);

    public static PumpNewsVerdict Clear(string reason) => new(true, false, reason);

    public static PumpNewsVerdict Catalyst(string headline) => new(true, true, "Catalyst: " + headline, headline);
}

public sealed record UnexplainedPumpDecision(
    string Signal,
    string Symbol,
    string Reason,
    decimal Rise,
    int DaySpan,
    decimal PumpHigh,
    decimal EntryPrice,
    decimal BreakHigh = 0m);

/// <summary>
/// The reversal is confirmed when the high's 15-minute bar has closed and price has settled
/// between 30% and 60% under that high. The protective buy is 6.5% above the fill, not the break bar.
/// </summary>
public readonly record struct DumpBreak(bool Confirmed, decimal BreakHigh, string Reason)
{
    public static DumpBreak Ready(decimal breakHigh) => new(true, breakHigh, string.Empty);

    public static DumpBreak Wait(string reason) => new(false, 0m, reason);
}

/// <summary>
/// 150% in the last 24 hours and no public catalyst. The short opens once price and a closed 15-minute bar
/// are 30% to 60% off that high; nearer the high most pumps print a new high first. The follow stop then uses the low
/// of the last closed 15-minute bar until the drop is 20% under the entry, and the last closed 5-minute bar after that.
/// Profit is taken when price turns up through that trail, and the short is closed after 48 hours either way.
/// At 25% under the entry the short is sold once more at half its first size, and the stop moves to the first entry.
/// After a win the coin waits until that 24-hour rise falls back under the pump line. After a loss the same pump may be
/// shorted again <see cref="MaxLossReentries"/> more times, as soon as the setup is back. A stop in the first 15 minutes,
/// before price has gone in favor, leaves the high open for one more short.
/// </summary>
public static class UnexplainedPumpShort
{
    public static bool TryOneDayRise(decimal high24h, decimal lastPrice, decimal priceChangePercent, out decimal rise)
    {
        rise = 0m;
        if (lastPrice <= 0m || high24h <= 0m || priceChangePercent <= -99.9m)
        {
            return false;
        }

        var base24 = lastPrice / (1m + priceChangePercent / 100m);
        if (base24 <= 0m)
        {
            return false;
        }

        rise = high24h / base24 - 1m;
        return true;
    }

    public static PumpMove? Measure(
        decimal high24h,
        decimal lastPrice,
        decimal priceChangePercent,
        decimal minRise)
    {
        if (minRise <= 0m || !TryOneDayRise(high24h, lastPrice, priceChangePercent, out var oneDay) || oneDay < minRise)
        {
            return null;
        }

        return new PumpMove(oneDay, 0m, oneDay, 1, high24h);
    }

    /// <summary>The 24-hour rise has printed back under the pump line. A missing price is not a cool-down.</summary>
    public static bool RiseHasEnded(decimal high24h, decimal lastPrice, decimal priceChangePercent, decimal minRise) =>
        minRise > 0m && TryOneDayRise(high24h, lastPrice, priceChangePercent, out var rise) && rise < minRise;

    /// <summary>
    /// When this pump stops being a short. The coin is valid at <paramref name="now"/>, and it stays valid
    /// while the rolling 24-hour high is still at least <paramref name="minRise"/> above the price from 24 hours earlier.
    /// A dip back under the line does not end it if a later bar qualifies again. A new high after
    /// <paramref name="now"/> is not assumed, so one can keep the coin valid longer than this.
    /// Null when the bars do not cover the window.
    /// </summary>
    public static DateTimeOffset? ValidUntil(
        IReadOnlyList<MarketCandle> bars,
        decimal pumpHigh,
        decimal minRise,
        DateTimeOffset now)
    {
        if (pumpHigh <= 0m || minRise <= 0m || bars is null || bars.Count == 0)
        {
            return null;
        }

        var ordered = bars
            .Where(bar => bar.Open > 0m && bar.High > 0m && bar.OpenTime > DateTimeOffset.MinValue)
            .OrderBy(bar => bar.OpenTime)
            .ToList();
        if (ordered.Count == 0)
        {
            return null;
        }

        var day = TimeSpan.FromHours(24);
        // A short history cannot see the price that is about to roll into the window.
        if (now - ordered[0].OpenTime < TimeSpan.FromHours(23))
        {
            return null;
        }
        var peak = ordered[0];
        for (var i = 1; i < ordered.Count; i++)
        {
            if (ordered[i].High >= peak.High)
            {
                peak = ordered[i];
            }
        }

        // A high still printing is not on a closed bar yet, so it leaves the window 24 hours from now.
        var highPrint = peak.High >= pumpHigh ? peak.OpenTime : now;
        DateTimeOffset? expires = null;
        DateTimeOffset? lastSample = null;
        foreach (var bar in ordered)
        {
            var at = bar.OpenTime + day;
            if (at <= now || at > now + day)
            {
                continue;
            }

            lastSample = at;
            var high = RollingHigh(ordered, bar.OpenTime, now, pumpHigh, highPrint);
            if (high <= 0m)
            {
                continue;
            }

            if (high / bar.Open - 1m >= minRise)
            {
                expires = null;
            }
            else if (expires is null)
            {
                expires = at;
            }
        }

        return expires ?? lastSample;
    }

    /// <summary>The high still inside the 24-hour window that opens at <paramref name="windowStart"/>.</summary>
    private static decimal RollingHigh(
        List<MarketCandle> ordered,
        DateTimeOffset windowStart,
        DateTimeOffset now,
        decimal pumpHigh,
        DateTimeOffset highPrint)
    {
        var high = highPrint > windowStart ? pumpHigh : 0m;
        foreach (var bar in ordered)
        {
            if (bar.OpenTime <= windowStart || bar.OpenTime > now)
            {
                continue;
            }

            if (bar.High > high)
            {
                high = bar.High;
            }
        }

        return high;
    }

    /// <summary>
    /// The turn has started when the high's 15-minute bar is closed and both the last price and that bar's
    /// close sit between <paramref name="minDrop"/> and <paramref name="maxDrop"/> under the high.
    /// Closer than the minimum is still the pump. Farther than the maximum is a drop that already ran.
    /// </summary>
    public static DumpBreak Reversal(
        decimal pumpHigh,
        decimal lastPrice,
        IReadOnlyList<MarketCandle> closedBars,
        decimal minDrop,
        decimal maxDrop)
    {
        if (pumpHigh <= 0m || lastPrice <= 0m || minDrop <= 0m || maxDrop <= minDrop || closedBars.Count == 0)
        {
            return DumpBreak.Wait("There is no closed bar to confirm the turn.");
        }

        var ordered = closedBars.Where(bar => bar.High > 0m && bar.Close > 0m).OrderBy(bar => bar.OpenTime).ToList();
        if (ordered.Count == 0)
        {
            return DumpBreak.Wait("There is no closed bar to confirm the turn.");
        }

        var spike = ordered[0];
        for (var i = 1; i < ordered.Count; i++)
        {
            if (ordered[i].High >= spike.High)
            {
                spike = ordered[i];
            }
        }

        if (pumpHigh > spike.High * 1.0005m)
        {
            return DumpBreak.Wait("The high bar is still open.");
        }

        var drop = (pumpHigh - lastPrice) / pumpHigh;
        if (drop < minDrop)
        {
            return DumpBreak.Wait("Price is still within " + Percent(minDrop) + " of the high.");
        }

        if (drop > maxDrop)
        {
            return DumpBreak.Wait("Price is already " + Percent(drop) + " under the high. The drop has run.");
        }

        var closedDrop = (pumpHigh - ordered[^1].Close) / pumpHigh;
        if (closedDrop < minDrop)
        {
            return DumpBreak.Wait("The last closed bar has not confirmed the turn.");
        }

        if (closedDrop > maxDrop)
        {
            return DumpBreak.Wait("The last closed bar is already " + Percent(closedDrop) + " under the high.");
        }

        return DumpBreak.Ready(0m);
    }

    /// <summary>A fresh price is still between <paramref name="minDrop"/> and <paramref name="maxDrop"/> under the high.</summary>
    public static bool InEntryZone(decimal pumpHigh, decimal price, decimal minDrop, decimal maxDrop)
    {
        if (pumpHigh <= 0m || price <= 0m)
        {
            return false;
        }

        var drop = (pumpHigh - price) / pumpHigh;
        return drop >= minDrop && drop <= maxDrop;
    }

    /// <summary>
    /// Where the protective buy sits. <see cref="PumpFollow.Following"/> is true once the stop has moved
    /// under the original disaster stop. A shallow dip leaves that disaster stop in place.
    /// </summary>
    public readonly record struct PumpFollow(decimal Stop, bool Following);

    /// <summary>Shown when the trail is hit. The drop gave back a real bounce off its low.</summary>
    public const string TurnedUp = "The drop turned up. Profit taken.";

    /// <summary>Shown when the exchange refused the stop because the last price was already through it.</summary>
    public const string StopPassed = "Price was already through the stop. Closed at the market.";

    /// <summary>
    /// The short follows the lowest mark and the stop only moves down. Until the trail sits under the
    /// disaster stop, that disaster stop stays, so a bounce back toward the entry does not take the profit.
    /// A drop of <paramref name="tightenAfterPercent"/> or more switches to the tight trail, which is how
    /// far price may rise off the low before the drop counts as over.
    /// </summary>
    public static PumpFollow Follow(
        decimal entry,
        decimal bestMark,
        decimal disasterStop,
        decimal widePercent,
        decimal tightPercent,
        decimal tightenAfterPercent)
    {
        if (entry <= 0m || bestMark <= 0m || widePercent <= 0m)
        {
            return new PumpFollow(disasterStop, false);
        }

        var drop = (entry - bestMark) / entry * 100m;
        var trail = tightPercent > 0m && drop >= tightenAfterPercent ? tightPercent : widePercent;
        var line = bestMark * (1m + trail / 100m);
        if (disasterStop > 0m && line >= disasterStop)
        {
            return new PumpFollow(disasterStop, false);
        }

        return new PumpFollow(line, true);
    }

    /// <summary>The drop has turned up when the mark trades through a live follow stop.</summary>
    public static string? BounceExit(PumpFollow follow, decimal mark)
    {
        if (!follow.Following || follow.Stop <= 0m || mark < follow.Stop)
        {
            return null;
        }

        return TurnedUp;
    }

    /// <summary>The hold clock retires once the low is this far under the entry. A working dump is not closed on time.</summary>
    public static bool DumpHasStarted(decimal entry, decimal bestMark, decimal startedPercent)
    {
        if (entry <= 0m || bestMark <= 0m || startedPercent <= 0m)
        {
            return false;
        }

        return bestMark <= entry * (1m - startedPercent / 100m);
    }

    /// <summary>Fast follow clock, used once the drop from entry has reached <see cref="UnexplainedPumpOptions.FastTrailAfterPercent"/>.</summary>
    public static readonly TimeSpan TrailBar = TimeSpan.FromMinutes(5);

    /// <summary>Slow follow clock. A shallow dip keeps the disaster stop until this bar closes.</summary>
    public static readonly TimeSpan SlowTrailBar = TimeSpan.FromMinutes(15);

    /// <summary>
    /// A dip that is still under <paramref name="fastAfterPercent"/> is confirmed on the 15-minute bar.
    /// A deeper drop is confirmed on the 5-minute bar, so the turn up is locked inside a few minutes.
    /// </summary>
    public static TimeSpan TrailBarFor(decimal entry, decimal bestMark, decimal fastAfterPercent)
    {
        if (entry <= 0m || bestMark <= 0m || bestMark >= entry || fastAfterPercent <= 0m)
        {
            return SlowTrailBar;
        }

        var drop = (entry - bestMark) / entry * 100m;
        return drop >= fastAfterPercent ? TrailBar : SlowTrailBar;
    }

    /// <summary>The bar that printed <paramref name="lowAt"/> has finished, so the follow stop may move.</summary>
    public static bool BarHasClosed(DateTimeOffset lowAt, DateTimeOffset now, TimeSpan bar) =>
        BarOpen(now, bar) > BarOpen(lowAt, bar);

    public static DateTimeOffset BarOpen(DateTimeOffset time, TimeSpan bar)
    {
        var utc = time.ToUniversalTime();
        var minutes = (int)bar.TotalMinutes;
        if (minutes <= 0)
        {
            minutes = TrailBar.Minutes;
        }

        var minute = utc.Minute - (utc.Minute % minutes);
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, minute, 0, TimeSpan.Zero);
    }

    /// <summary>
    /// The trail low is the best mark whose bar has closed. A shallow low waits for the 15-minute bar.
    /// Once the drop is deep enough, it waits for the 5-minute bar. A lower print in the bar that is
    /// still open does not replace it, so the stop from the previous bar stays up and can lock the turn.
    /// </summary>
    public static bool PromoteClosedLow(
        decimal entry,
        decimal bestMark,
        DateTimeOffset bestAt,
        decimal closedMark,
        DateTimeOffset now,
        decimal fastAfterPercent,
        out decimal trailMark)
    {
        trailMark = closedMark;
        if (bestMark <= 0m || bestAt == default || !BarHasClosed(bestAt, now, TrailBarFor(entry, bestMark, fastAfterPercent)))
        {
            return false;
        }

        if (closedMark > 0m && bestMark >= closedMark)
        {
            return false;
        }

        trailMark = bestMark;
        return true;
    }

    /// <summary>
    /// Price is already through the confirmed trail, and the resting stop is still higher.
    /// The position is closed at the market instead of waiting for that older stop.
    /// </summary>
    public static bool TrailOverrun(PumpFollow follow, decimal mark, decimal restingStop)
    {
        if (!follow.Following || follow.Stop <= 0m || mark < follow.Stop)
        {
            return false;
        }

        return restingStop <= 0m || follow.Stop < restingStop;
    }

    public static UnexplainedPumpDecision Decide(
        string symbol,
        PumpMove? move,
        bool stalled,
        PumpNewsVerdict news,
        decimal lastPrice,
        decimal quoteVolume,
        UnexplainedPumpOptions options) =>
        Decide(
            symbol,
            move,
            stalled
                ? DumpBreak.Ready(0m)
                : DumpBreak.Wait("The high is still being printed, so there is no short yet."),
            news,
            lastPrice,
            quoteVolume,
            options);

    public static UnexplainedPumpDecision Decide(
        string symbol,
        PumpMove? move,
        DumpBreak dump,
        PumpNewsVerdict news,
        decimal lastPrice,
        decimal quoteVolume,
        UnexplainedPumpOptions options)
    {
        if (move is null)
        {
            return None(symbol, "Rise is below " + Percent(options.MinRise) + " in the last 24 hours.");
        }

        if (quoteVolume < options.MinQuoteVolume)
        {
            return None(symbol, "24h turnover " + quoteVolume.ToString("0", CultureInfo.InvariantCulture) + " is below " + options.MinQuoteVolume.ToString("0", CultureInfo.InvariantCulture) + ".", move, lastPrice);
        }

        if (!news.Searched)
        {
            return None(symbol, news.Reason, move, lastPrice);
        }

        if (news.CatalystFound)
        {
            return None(symbol, news.Reason, move, lastPrice);
        }

        if (!dump.Confirmed)
        {
            return None(symbol, news.Reason + " " + dump.Reason, move, lastPrice);
        }

        var riseText = (move.Rise * 100m).ToString("0", CultureInfo.InvariantCulture);
        var broke = "The turn off the high has closed. ";
        return new UnexplainedPumpDecision(
            UnexplainedPumpSignals.Short,
            symbol,
            riseText + "% in the last 24 hours. " + news.Reason + " " + broke + "SHORT.",
            move.Rise,
            move.DaySpan,
            move.PumpHigh,
            lastPrice,
            dump.BreakHigh);
    }

    public static string ClientOrderId(string symbol, DateTimeOffset day, int retry = 0)
    {
        var key = "pump|" + symbol.ToUpperInvariant() + "|" + day.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (retry > 0)
        {
            key += "|r" + retry.ToString(CultureInfo.InvariantCulture);
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return "pump-" + Convert.ToHexString(hash)[..20].ToLowerInvariant();
    }

    /// <summary>
    /// Null when the coin is old enough to short. <paramref name="listedAt"/> is its first futures bar; null means it could
    /// not be read, and the coin waits rather than risk a fresh listing.
    /// </summary>
    public static string? ListingBlock(DateTimeOffset? listedAt, DateTimeOffset now, int minListedDays)
    {
        if (minListedDays <= 0)
        {
            return null;
        }

        if (listedAt is null)
        {
            return "The listing date could not be read. No short.";
        }

        var age = now - listedAt.Value;
        if (age >= TimeSpan.FromDays(minListedDays))
        {
            return null;
        }

        return "Listed " + Math.Max(0, (int)age.TotalDays).ToString(CultureInfo.InvariantCulture) + " days ago. Pump shorts wait "
            + minListedDays.ToString(CultureInfo.InvariantCulture) + " days after a listing.";
    }

    /// <summary>A later pump is a new trade only when its high clears the last shorted high by this much.</summary>
    public const decimal NewPumpHighPercent = 10m;

    /// <summary>
    /// After a loss, the same pump may be shorted this many more times before the 24-hour rise cools.
    /// Shorting again after a win lost money, so a win still waits for the cool-down.
    /// Over 2025 and 2026, one re-entry earned about the same as three with 39 fewer losing shorts (184 against 223).
    /// None at all earned a third less.
    /// </summary>
    public const int MaxLossReentries = 1;

    /// <summary>A stop this soon, with less than this much favorable movement, never started the drop.</summary>
    public const decimal WickFavorablePercent = 1m;

    public static readonly TimeSpan WickWindow = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The first short on a coin is allowed. The same high, or a high only a little above it, is finished
    /// after one attempt. An open short blocks a second order.
    /// </summary>
    public static bool MayShortThisHigh(bool positionOpen, decimal pumpHigh, decimal? previousHigh)
    {
        if (positionOpen || pumpHigh <= 0m)
        {
            return false;
        }

        if (previousHigh is null || previousHigh <= 0m)
        {
            return true;
        }

        return pumpHigh >= previousHigh.Value * (1m + NewPumpHighPercent / 100m);
    }

    /// <summary>
    /// True when the short was stopped before the drop started. <paramref name="bestMark"/> of zero means no lower price was seen.
    /// </summary>
    public static bool WickStop(decimal entry, decimal bestMark, TimeSpan held)
    {
        if (entry <= 0m || held < TimeSpan.Zero || held > WickWindow)
        {
            return false;
        }

        if (bestMark <= 0m)
        {
            return true;
        }

        return (entry - bestMark) / entry * 100m < WickFavorablePercent;
    }

    /// <summary>
    /// A losing short may be followed in the same pump, before the rise cools, until
    /// <see cref="MaxLossReentries"/> such shorts have been taken.
    /// </summary>
    public static bool LossReentry(bool cooled, bool wickRetryOpen, bool lost, int lossReentries) =>
        !wickRetryOpen && !cooled && lost && lossReentries < MaxLossReentries;

    /// <summary>
    /// Null when a new short may open. A won short blocks the coin until the 24-hour rise has ended,
    /// and the next high then has to clear it by <see cref="NewPumpHighPercent"/>. After a loss the pump can be
    /// shorted again right away, <see cref="MaxLossReentries"/> times. A wick leaves
    /// <paramref name="wickRetryOpen"/> set, and that high is tried once more.
    /// <paramref name="consumedHigh"/> is the last high that was actually traded, not the wick.
    /// <paramref name="lossReentries"/> counts the shorts already taken after a loss in this pump.
    /// </summary>
    public static string? ReentryBlock(
        bool positionOpen,
        decimal pumpHigh,
        decimal? consumedHigh,
        bool cooled,
        bool wickRetryOpen,
        bool lost = false,
        int lossReentries = 0)
    {
        if (positionOpen)
        {
            return "This coin already has an open pump short.";
        }

        if (wickRetryOpen || consumedHigh is not > 0m)
        {
            return null;
        }

        if (!cooled)
        {
            if (LossReentry(cooled, wickRetryOpen, lost, lossReentries))
            {
                return null;
            }

            return lost
                ? "This pump already lost " + (lossReentries + 1).ToString(CultureInfo.InvariantCulture) + " shorts. It waits for the rise to cool."
                : "This pump is still running.";
        }

        return MayShortThisHigh(false, pumpHigh, consumedHigh)
            ? null
            : "This pump was already shorted.";
    }

    /// <summary>
    /// 9x Isolated leaves about 8.9% to liquidation at a 2% maintenance rate, so a 6.5% stop still fills before liquidation
    /// after about 2% slippage. Small pump coins often carry 2–2.5% maintenance; 10x left only about 7.5%.
    /// </summary>
    public const decimal MaxStopPercent = 6.5m;
    public const decimal OrderLeverage = 9m;
    /// <summary>
    /// Entry margin as a share of futures equity, so the size grows and shrinks with the account.
    /// The cap keeps the order from growing without bound on thin pump coins.
    /// </summary>
    public const decimal EntryMarginPercent = 10m;
    public const decimal MaxEntryMarginUsdt = 500m;
    public const decimal RiskPerTradePercent = 8m;
    public const decimal MaxPortfolioRiskPercent = 40m;

    public static decimal EntryMargin(decimal equity) =>
        equity <= 0m ? 0m : Math.Min(MaxEntryMarginUsdt, Math.Round(equity * EntryMarginPercent / 100m, 2, MidpointRounding.ToZero));

    public static decimal StopPercent(decimal entry, decimal pumpHigh, decimal buffer)
    {
        if (entry <= 0m || pumpHigh <= 0m)
        {
            return 0m;
        }

        var distance = (pumpHigh * (1m + buffer) / entry - 1m) * 100m;
        return distance <= 0m ? 0m : Math.Round(distance, 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>Exchange stop. The 50% band above the high stays the software exit. This cap is what 9x can hold.</summary>
    public static decimal OrderStopPercent(decimal entry, decimal pumpHigh, decimal buffer)
    {
        var distance = StopPercent(entry, pumpHigh, buffer);
        return distance <= 0m ? 0m : Math.Min(distance, MaxStopPercent);
    }

    /// <summary>Room kept between the stop plus buffer and liquidation after a top-up, in percent of entry.</summary>
    public const decimal TopUpCushionPercent = 0.5m;

    /// <summary>Distance from entry to the Isolated short liquidation, in percent, with <paramref name="extraMargin"/> added to the position.</summary>
    public static decimal ShortLiquidationPercent(
        decimal leverage,
        decimal maintenanceRate,
        decimal maintenanceAmount,
        decimal notional,
        decimal extraMargin = 0m)
    {
        if (leverage < 1m || notional <= 0m)
        {
            return 0m;
        }

        var mmr = Math.Clamp(maintenanceRate, 0m, 0.5m);
        var liquidation = (1m + 1m / leverage + (maintenanceAmount + Math.Max(0m, extraMargin)) / notional) / (1m + mmr);
        return (liquidation - 1m) * 100m;
    }

    /// <summary>
    /// USDT to add to the Isolated short after the fill so the 6.5% stop plus <paramref name="bufferPercent"/> fills before
    /// liquidation. Leverage and size stay as they are. A 5% maintenance rate leaves only about 5.8% at 9x and needs about
    /// a fifth of <paramref name="entryMargin"/>. Zero when the stop already fits.
    /// </summary>
    public static decimal TopUpMargin(decimal leverage, decimal maintenanceRate, decimal maintenanceAmount, decimal bufferPercent, decimal entryMargin)
    {
        if (leverage < 1m || entryMargin <= 0m)
        {
            return 0m;
        }

        var notional = entryMargin * leverage;
        var needed = MaxStopPercent + bufferPercent;
        if (ShortLiquidationPercent(leverage, maintenanceRate, maintenanceAmount, notional) > needed)
        {
            return 0m;
        }

        var mmr = Math.Clamp(maintenanceRate, 0m, 0.5m);
        var target = (needed + TopUpCushionPercent) / 100m;
        var wallet = notional * ((1m + target) * (1m + mmr) - 1m) - maintenanceAmount;
        var extra = wallet - notional / leverage;
        return extra <= 0m ? 0m : Math.Ceiling(extra * 100m) / 100m;
    }

    /// <summary>
    /// USDT to add to an open Isolated short so the exchange liquidation stays <paramref name="bufferPercent"/> above
    /// <paramref name="stopPrice"/>. Funding paid and a higher bracket both pull liquidation down while the short is open.
    /// Adding margin raises a short's liquidation by one unit per Q·(1 + MMR) USDT. Zero when it is already far enough.
    /// </summary>
    public static decimal MarginToHoldStop(
        decimal liquidationPrice,
        decimal stopPrice,
        decimal quantity,
        decimal maintenanceRate,
        decimal bufferPercent)
    {
        if (liquidationPrice <= 0m || stopPrice <= 0m || quantity <= 0m)
        {
            return 0m;
        }

        if (liquidationPrice > stopPrice * (1m + bufferPercent / 100m))
        {
            return 0m;
        }

        var target = stopPrice * (1m + (bufferPercent + TopUpCushionPercent) / 100m);
        var extra = (target - liquidationPrice) * quantity * (1m + Math.Clamp(maintenanceRate, 0m, 0.5m));
        return extra <= 0m ? 0m : Math.Ceiling(extra * 100m) / 100m;
    }

    /// <summary>
    /// The short is far enough in profit to be sold once more. <paramref name="afterPercent"/> is measured from the first
    /// entry; zero turns the add off.
    /// </summary>
    public static bool AddDue(decimal entry, decimal price, decimal afterPercent) =>
        entry > 0m && price > 0m && afterPercent > 0m && price <= entry * (1m - afterPercent / 100m);

    /// <summary>
    /// Coins to sell in the add: <paramref name="share"/> of the first order's USDT size at the current price, rounded
    /// down to the step. Zero when that is under the exchange minimum.
    /// </summary>
    public static decimal AddQuantity(
        decimal entry,
        decimal quantity,
        decimal price,
        decimal share,
        decimal stepSize,
        decimal minQuantity,
        decimal minNotional)
    {
        if (entry <= 0m || quantity <= 0m || price <= 0m || share <= 0m)
        {
            return 0m;
        }

        var raw = entry * quantity * share / price;
        var rounded = stepSize > 0m ? Math.Floor(raw / stepSize) * stepSize : raw;
        return rounded <= 0m || rounded < minQuantity || rounded * price < minNotional ? 0m : rounded;
    }

    public static decimal AverageEntry(decimal entry, decimal quantity, decimal addPrice, decimal addQuantity)
    {
        var total = quantity + addQuantity;
        return total <= 0m ? 0m : (entry * quantity + addPrice * addQuantity) / total;
    }

    /// <summary>
    /// Isolated liquidation once <paramref name="addQuantity"/> more is sold at <paramref name="addPrice"/>. The add brings
    /// its own margin, but its lower price pulls the whole short's liquidation down to about the first entry.
    /// Zero when the current liquidation is not known.
    /// </summary>
    public static decimal LiquidationAfterAdd(
        decimal liquidationPrice,
        decimal quantity,
        decimal addPrice,
        decimal addQuantity,
        decimal leverage,
        decimal maintenanceRate)
    {
        if (liquidationPrice <= 0m || quantity <= 0m || addPrice <= 0m || addQuantity <= 0m || leverage < 1m)
        {
            return 0m;
        }

        var hold = 1m + Math.Clamp(maintenanceRate, 0m, 0.5m);
        return (liquidationPrice * quantity * hold + addQuantity * addPrice * (1m + 1m / leverage)) / ((quantity + addQuantity) * hold);
    }

    /// <summary>
    /// When the top-up was not accepted, the stop moves inside liquidation so the exchange stop still fills first.
    /// Never wider than <see cref="MaxStopPercent"/>.
    /// </summary>
    public static decimal FallbackStopPercent(decimal liquidationPercent, decimal bufferPercent)
    {
        var inside = liquidationPercent - bufferPercent;
        return inside <= 0m ? 0m : Math.Min(MaxStopPercent, Math.Round(inside, 2, MidpointRounding.ToZero));
    }

    public static decimal StopPrice(decimal fill, decimal stopPercent) =>
        fill <= 0m || stopPercent <= 0m ? 0m : fill * (1m + stopPercent / 100m);

    /// <summary>Buy stop 6.5% above the fill. Measured from the fill so a fast print cannot open the short through its stop.</summary>
    public static decimal DisasterStopPrice(decimal fill) =>
        fill <= 0m ? 0m : fill * (1m + MaxStopPercent / 100m);

    private static UnexplainedPumpDecision None(string symbol, string reason, PumpMove? move = null, decimal entry = 0m) =>
        new(UnexplainedPumpSignals.NoTrade, symbol, reason, move?.Rise ?? 0m, move?.DaySpan ?? 0, move?.PumpHigh ?? 0m, entry);

    private static string Percent(decimal rise) =>
        (rise * 100m).ToString("0", CultureInfo.InvariantCulture) + "%";
}

public static class PumpCatalyst
{
    public static bool Mentions(string text, string baseAsset, string symbol)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var upper = text.ToUpperInvariant();
        if (HasToken(upper, symbol.ToUpperInvariant()))
        {
            return true;
        }

        var token = baseAsset.ToUpperInvariant();
        return token.Length >= 3 && HasToken(upper, token);
    }

    private static bool HasToken(string text, string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var index = 0;
        while ((index = text.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
        {
            var before = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
            var after = index + token.Length >= text.Length || !char.IsLetterOrDigit(text[index + token.Length]);
            if (before && after)
            {
                return true;
            }

            index += token.Length;
        }

        return false;
    }
}
