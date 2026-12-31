namespace TradingPlatform.Application.Trading;

/// <summary>
/// News, pump-short, and funding-take orders are not a bot's position. A bot must not adopt, protect, or close them.
/// </summary>
public static class ExternalBook
{
    public const string StandDown =
        "This coin is open from news, pump shorts, funding take, or Binance. This bot will not take it.";

    public const string PumpBook = "Pump Shorts";
    public const string NewsBook = "News";
    public const string FundingBook = "Funding Take";
    public const string ManualBook = "Binance";

    /// <summary>How far back an open coin keeps news, pump, funding, hand, and bot entry marks.</summary>
    public static readonly TimeSpan OpenMarkLookback = TimeSpan.FromDays(60);

    public static bool IsExternalSource(string? source) =>
        source is PumpBook or NewsBook or FundingBook or ManualBook;

    /// <summary>
    /// The book that opened the coin. A pump, news, or funding client id wins. A hand fill is Binance.
    /// A held coin with no id still stays out of every bot.
    /// </summary>
    public static string BookLabel(string symbol, IEnumerable<OutsideMark> marks)
    {
        var key = symbol.Trim().ToUpperInvariant();
        OutsideMark? latest = null;
        foreach (var mark in marks)
        {
            if (mark.BotEntry)
            {
                continue;
            }

            if (!string.Equals(mark.Symbol.Trim(), key, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (latest is null || mark.At >= latest.Value.At)
            {
                latest = mark;
            }
        }

        if (latest?.Manual == true)
        {
            return ManualBook;
        }

        var id = latest?.ClientOrderId ?? "";
        if (id.StartsWith("news-", StringComparison.OrdinalIgnoreCase))
        {
            return NewsBook;
        }

        if (id.StartsWith("fund-", StringComparison.OrdinalIgnoreCase))
        {
            return FundingBook;
        }

        if (id.StartsWith("pump-", StringComparison.OrdinalIgnoreCase))
        {
            return PumpBook;
        }

        return ManualBook;
    }

    /// <summary>True when the live side matches the desk that opened the coin.</summary>
    public static bool SameSide(string expected, string live)
    {
        static string Norm(string side) =>
            side is "Buy" or "BUY" or "Long" or "LONG" ? "Long"
            : side is "Sell" or "SELL" or "Short" or "SHORT" ? "Short"
            : side.Trim();

        return string.Equals(Norm(expected), Norm(live), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The desk may manage the live position only while the side matches and the size has not grown past what it opened.
    /// A smaller size is a partial close of the same ticket.
    /// </summary>
    public static bool DeskOwnsPosition(string expectedSide, decimal expectedQuantity, string liveSide, decimal liveQuantity)
    {
        if (liveQuantity <= 0m || !SameSide(expectedSide, liveSide))
        {
            return false;
        }

        return expectedQuantity <= 0m || liveQuantity <= expectedQuantity * 1.02m;
    }

    /// <summary>An order from a bot, another desk, or Binance means this desk must leave the coin alone.</summary>
    public static bool ForeignOrder(string deskPrefix, string? clientOrderId)
    {
        if (string.IsNullOrWhiteSpace(clientOrderId) || string.IsNullOrWhiteSpace(deskPrefix))
        {
            return false;
        }

        return !clientOrderId.StartsWith(deskPrefix, StringComparison.OrdinalIgnoreCase);
    }

    public static bool DeskMayManage(
        string deskPrefix,
        string expectedSide,
        decimal expectedQuantity,
        string liveSide,
        decimal liveQuantity,
        IEnumerable<string?> openClientOrderIds)
    {
        if (!DeskOwnsPosition(expectedSide, expectedQuantity, liveSide, liveQuantity))
        {
            return false;
        }

        return !openClientOrderIds.Any(id => ForeignOrder(deskPrefix, id));
    }

    /// <summary>
    /// <paramref name="Manual"/> marks a fill placed by hand in the Binance app or web. The open coin stays out of
    /// every bot book, and a bot on that coin stands down.
    /// </summary>
    public readonly record struct OutsideMark(
        string Symbol,
        DateTimeOffset At,
        bool BotEntry,
        string? ClientOrderId = null,
        string? Side = null,
        bool Manual = false);

    private static readonly string[] ManualPrefixes = ["ios_", "android_", "web_", "electron_"];

    public static bool IsNewsOrPump(string? clientOrderId) =>
        !string.IsNullOrWhiteSpace(clientOrderId)
        && (clientOrderId.StartsWith("news-", StringComparison.OrdinalIgnoreCase)
            || clientOrderId.StartsWith("pump-", StringComparison.OrdinalIgnoreCase)
            || clientOrderId.StartsWith("fund-", StringComparison.OrdinalIgnoreCase));

    public static bool IsManual(string? clientOrderId) =>
        !string.IsNullOrWhiteSpace(clientOrderId)
        && ManualPrefixes.Any(prefix => clientOrderId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>Live bot orders are <c>L</c> plus the first 11 hex digits of the bot id, then the candle time.</summary>
    public static string BotOrderPrefix(Guid botId) => $"L{botId:N}"[..12];

    public static bool IsOrderOfBot(string? clientOrderId, Guid botId) =>
        !string.IsNullOrWhiteSpace(clientOrderId)
        && clientOrderId.StartsWith(BotOrderPrefix(botId), StringComparison.OrdinalIgnoreCase);

    public static void Note(
        ICollection<OutsideMark> marks,
        string symbol,
        string? clientOrderId,
        string? type,
        string? status,
        DateTimeOffset at,
        string? side = null)
    {
        if (IsNewsOrPump(clientOrderId))
        {
            marks.Add(new OutsideMark(symbol, at, false, clientOrderId, side));
            return;
        }

        var filled = string.Equals(status, "FILLED", StringComparison.OrdinalIgnoreCase);
        var market = string.Equals(type, "MARKET", StringComparison.OrdinalIgnoreCase);
        if (filled && IsManual(clientOrderId) && (market || string.Equals(type, "LIMIT", StringComparison.OrdinalIgnoreCase)))
        {
            marks.Add(new OutsideMark(symbol, at, false, clientOrderId, side, Manual: true));
            return;
        }

        if (clientOrderId is not null
            && clientOrderId.StartsWith("L", StringComparison.Ordinal)
            && market
            && filled)
        {
            marks.Add(new OutsideMark(symbol, at, true, clientOrderId, side));
        }
    }

    /// <summary>
    /// Open coins whose latest relevant order is a news, pump, funding, or hand fill.
    /// A newer filled bot entry (client id starting with L) keeps the coin with that bot.
    /// </summary>
    public static IReadOnlySet<string> HeldSymbols(IEnumerable<string> openSymbols, IEnumerable<OutsideMark> marks)
    {
        var open = openSymbols
            .Where(symbol => !string.IsNullOrWhiteSpace(symbol))
            .Select(symbol => symbol.Trim().ToUpperInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in marks.GroupBy(mark => mark.Symbol.Trim().ToUpperInvariant()))
        {
            if (!open.Contains(group.Key))
            {
                continue;
            }

            DateTimeOffset? bot = null;
            DateTimeOffset? external = null;
            foreach (var mark in group)
            {
                if (mark.BotEntry)
                {
                    if (bot is null || mark.At > bot)
                    {
                        bot = mark.At;
                    }
                }
                else if (external is null || mark.At > external)
                {
                    external = mark.At;
                }
            }

            if (external is { } news && (bot is null || news >= bot))
            {
                held.Add(group.Key);
            }
        }

        return held;
    }

    /// <summary>
    /// A bot keeps the open coin only when it placed the entry and no later news, pump, funding, or hand fill took it.
    /// </summary>
    public static bool BotKeepsOpen(DateTimeOffset? botEntryAt, string symbol, IEnumerable<OutsideMark> marks)
    {
        if (botEntryAt is null)
        {
            return false;
        }

        return !HeldSymbols([symbol], marks).Contains(symbol.Trim().ToUpperInvariant());
    }

    /// <summary>
    /// Same question for a coin whose live side is known. A hand fill against that side only made the position
    /// smaller, so the bot that opened it still owns it. Any other later fill takes the coin out of the bot book.
    /// </summary>
    public static bool BotKeepsOpen(DateTimeOffset? botEntryAt, string symbol, string? liveSide, IEnumerable<OutsideMark> marks)
    {
        if (botEntryAt is not { } entry)
        {
            return false;
        }

        var key = symbol.Trim();
        return !marks.Any(mark =>
            !mark.BotEntry
            && mark.At >= entry
            && string.Equals(mark.Symbol.Trim(), key, StringComparison.OrdinalIgnoreCase)
            && !(mark.Manual
                && !string.IsNullOrWhiteSpace(mark.Side)
                && !string.IsNullOrWhiteSpace(liveSide)
                && !SameSide(mark.Side, liveSide)));
    }

    /// <summary>A round trip that opened with a news or pump order is not that bot's trade.</summary>
    public static bool TripBelongsOutside(DateTimeOffset openedAt, IEnumerable<OutsideMark> marks) =>
        TripBelongsOutside(openedAt, openedAt, marks);

    /// <summary>
    /// The trip stays out of the bot book when a news, pump, or manual fill falls anywhere from the open to the close.
    /// A bot entry counts only next to the open, so a later bot fill cannot adopt the pump short.
    /// </summary>
    public static bool TripBelongsOutside(DateTimeOffset openedAt, DateTimeOffset closedAt, IEnumerable<OutsideMark> marks)
    {
        if (closedAt < openedAt)
        {
            closedAt = openedAt;
        }

        var window = TimeSpan.FromMinutes(5);
        var external = false;
        var bot = false;
        foreach (var mark in marks)
        {
            if (mark.BotEntry)
            {
                if ((mark.At - openedAt).Duration() <= window)
                {
                    bot = true;
                }

                continue;
            }

            if (mark.At >= openedAt - window && mark.At <= closedAt + window)
            {
                external = true;
            }
        }

        return external && !bot;
    }

    /// <summary>
    /// The bot order that opened the trip: a filled bot market order on the entry side within 15 minutes of the open.
    /// Bot exits use the same id shape, so the side must match. Null means no bot can be proven to own the trip.
    /// </summary>
    public static string? EntryOrderId(DateTimeOffset openedAt, string entrySide, IEnumerable<OutsideMark> marks)
    {
        var window = TimeSpan.FromMinutes(15);
        return marks
            .Where(mark =>
                mark.BotEntry
                && mark.ClientOrderId is not null
                && string.Equals(mark.Side, entrySide, StringComparison.OrdinalIgnoreCase)
                && (mark.At - openedAt).Duration() <= window)
            .OrderBy(mark => (mark.At - openedAt).Duration())
            .Select(mark => mark.ClientOrderId)
            .FirstOrDefault();
    }

    /// <summary>
    /// For a realized-PnL row with no fill: the latest order on the coin at or before the close must be a bot order.
    /// </summary>
    public static string? LatestBotOrderId(DateTimeOffset closedAt, IEnumerable<OutsideMark> marks)
    {
        var latest = marks
            .Where(mark => mark.At <= closedAt + TimeSpan.FromMinutes(5))
            .OrderByDescending(mark => mark.At)
            .FirstOrDefault();
        return latest.BotEntry ? latest.ClientOrderId : null;
    }
}
