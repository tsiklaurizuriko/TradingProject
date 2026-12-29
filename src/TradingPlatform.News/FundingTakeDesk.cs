using System.Text.Json;

namespace TradingPlatform.News;

public sealed class FundingTakeDeskFile
{
    public bool Enabled { get; set; }
    public DateTimeOffset? LastScanUtc { get; set; }
    public List<FundingTakePositionRow> Positions { get; set; } = [];
    public List<FundingTakeCheckRow> Decisions { get; set; } = [];
}

public sealed class FundingTakePositionRow
{
    public string Coin { get; set; } = string.Empty;
    public string Side { get; set; } = "Long";
    public decimal Entry { get; set; }
    public decimal? Mark { get; set; }
    public decimal FundingRate { get; set; }
    public DateTimeOffset FundingAt { get; set; }
    public DateTimeOffset OpenedAt { get; set; }
    public bool Open { get; set; }
    public string? CloseReason { get; set; }
    public decimal Quantity { get; set; }
    public decimal? Pnl { get; set; }
    public bool PnlKnown { get; set; }

    /// <summary>Plain step: prepared, collecting funding, opposite side open, closed.</summary>
    public string Stage { get; set; } = string.Empty;
}

public sealed class FundingTakeCheckRow
{
    public DateTimeOffset At { get; set; }
    public string Coin { get; set; } = string.Empty;
    public string Signal { get; set; } = FundingTakeSignals.NoTrade;
    public string OrderState { get; set; } = "NotSent";
    public string Reason { get; set; } = string.Empty;
    public decimal FundingRate { get; set; }
    public DateTimeOffset? FundingAt { get; set; }
    public decimal Entry { get; set; }
    public decimal? Quantity { get; set; }
}

public static class FundingTakeDeskStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string PathFor(string root) =>
        Path.Combine(root, "artifacts", "data", "funding-take", "desk.json");

    public static FundingTakeDeskFile Read(string root)
    {
        var path = PathFor(root);
        if (!File.Exists(path))
        {
            return new FundingTakeDeskFile();
        }

        try
        {
            return JsonSerializer.Deserialize<FundingTakeDeskFile>(File.ReadAllText(path), Json) ?? new FundingTakeDeskFile();
        }
        catch (JsonException)
        {
            return new FundingTakeDeskFile();
        }
    }

    public static async Task WriteAsync(string root, FundingTakeDeskFile desk, CancellationToken cancellationToken)
    {
        var path = PathFor(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(desk, Json), cancellationToken);
    }

    public static List<FundingTakeCheckRow> Merge(IEnumerable<FundingTakeCheckRow> fresh, IEnumerable<FundingTakeCheckRow> previous)
    {
        var kept = new List<FundingTakeCheckRow>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in fresh.Concat(previous).OrderByDescending(row => row.At))
        {
            if (row.OrderState is "Filled" or "Closed")
            {
                kept.Add(row);
            }
            else if (seen.Add(row.Coin))
            {
                kept.Add(row);
            }

            if (kept.Count >= 200)
            {
                break;
            }
        }

        return kept;
    }
}
