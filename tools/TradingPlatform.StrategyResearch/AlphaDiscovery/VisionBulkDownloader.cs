using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using TradingPlatform.Binance;

namespace TradingPlatform.StrategyResearch.AlphaDiscovery;

/// <summary>
/// Downloads Binance Vision USD-M archives for every crypto USDT perpetual Vision has published, including
/// delisted contracts: monthly 1h klines, monthly funding, and daily 5m metrics. Files already on disk are kept.
/// Keys come from the bucket listing, so no URL is guessed.
/// </summary>
public static class VisionBulkDownloader
{
    private const string Bucket = "https://s3-ap-northeast-1.amazonaws.com/data.binance.vision";
    private const string Files = "https://data.binance.vision/";

    public static readonly string[] ExcludedBases =
        ["USDC", "FDUSD", "TUSD", "BUSD", "USDP", "DAI", "USDE", "USD1", "RLUSD", "BTCDOM", "DEFI", "ALL", "FOOTBALL", "BLUEBIRD"];

    /// <summary>
    /// <paramref name="fromOverride"/> and <paramref name="toOverride"/> replace each kind's own range. Monthly kinds take
    /// yyyy-MM, daily kinds yyyy-MM-dd. "symbols" refreshes the coin list and exchangeInfo before the other kinds run.
    /// "klines-1m-daily" fills the current month, which Vision has not packed into a monthly file yet.
    /// </summary>
    public static async Task<int> RunAsync(string root, string what, int parallel, CancellationToken ct, string? fromOverride = null, string? toOverride = null)
    {
        var dir = Path.Combine(root, "artifacts", "data", "vision");
        using var http = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = parallel, AutomaticDecompression = DecompressionMethods.None })
        {
            Timeout = TimeSpan.FromSeconds(120)
        };

        var kinds = what.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (kinds.Contains("symbols", StringComparer.Ordinal))
        {
            await RefreshSymbolsAsync(http, dir, ct);
            kinds = kinds.Where(kind => kind != "symbols").ToArray();
        }

        var symbols = CryptoPerpetuals(dir);
        Console.WriteLine($"Crypto USDT perpetuals: {symbols.Count}");
        var manifest = new ConcurrentDictionary<string, object>();
        foreach (var kind in kinds)
        {
            var (prefix, local, from, to) = kind switch
            {
                "klines" => ("data/futures/um/monthly/klines/{0}/1h/", "klines-1h", "2022-01", "2026-09"),
                "klines-1m" => ("data/futures/um/monthly/klines/{0}/1m/", "2wlisistoria", "2024-11", "2026-11"),
                "klines-1m-daily" => ("data/futures/um/daily/klines/{0}/1m/{0}-1m-{1}", "2wlisistoria", "2026-12-01", "2026-12-31"),
                "funding" => ("data/futures/um/monthly/fundingRate/{0}/", "funding", "2022-01", "2026-09"),
                "metrics" => ("data/futures/um/daily/metrics/{0}/", "metrics", "2024-01-01", "2026-09-30"),
                _ => throw new ArgumentException($"Unknown kind {kind}.")
            };
            from = fromOverride ?? from;
            to = toOverride ?? to;

            var sw = Stopwatch.StartNew();
            var keys = new ConcurrentBag<(string Symbol, string Key)>();
            var shared = new string(from.Zip(to).TakeWhile(pair => pair.First == pair.Second).Select(pair => pair.First).ToArray());
            await Parallel.ForEachAsync(symbols, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(16, parallel), CancellationToken = ct }, async (symbol, token) =>
            {
                foreach (var key in await ListAsync(http, string.Format(prefix, symbol, shared), token))
                {
                    if (!key.EndsWith(".zip", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var stamp = Stamp(key);
                    if (stamp is null || string.CompareOrdinal(stamp, from) < 0 || string.CompareOrdinal(stamp, to + "~") > 0)
                    {
                        continue;
                    }

                    keys.Add((symbol, key));
                }
            });
            Console.WriteLine($"{kind}: {keys.Count} files listed in {sw.Elapsed:mm\\:ss}.");

            var done = 0;
            var fetched = 0;
            var failed = new ConcurrentBag<string>();
            await Parallel.ForEachAsync(keys, new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct }, async (item, token) =>
            {
                var path = Path.Combine(dir, local, item.Symbol, Path.GetFileName(item.Key));
                if (!File.Exists(path) || new FileInfo(path).Length < 32)
                {
                    if (await FetchAsync(http, item.Key, path, token))
                    {
                        Interlocked.Increment(ref fetched);
                    }
                    else
                    {
                        failed.Add(item.Key);
                    }
                }

                var n = Interlocked.Increment(ref done);
                if (n % 2000 == 0)
                {
                    Console.WriteLine($"  {kind} {n}/{keys.Count} ({fetched} fetched) {sw.Elapsed:hh\\:mm\\:ss}");
                }
            });

            manifest[kind] = new
            {
                prefix,
                from,
                to,
                listed = keys.Count,
                fetched,
                failed = failed.Count,
                failedKeys = failed.Take(200).ToArray(),
                symbols = keys.Select(k => k.Symbol).Distinct().Count(),
                elapsed = sw.Elapsed.ToString()
            };
            Console.WriteLine($"{kind}: done, {fetched} fetched, {failed.Count} failed, {sw.Elapsed:hh\\:mm\\:ss}.");
        }

        var manifestPath = Path.Combine(dir, $"manifest-{string.Join("-", kinds)}.json");
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(new
        {
            at = DateTimeOffset.UtcNow,
            symbols = symbols.Count,
            kinds = manifest
        }, new JsonSerializerOptions { WriteIndented = true }), ct);
        Console.WriteLine($"Wrote {manifestPath}");
        return 0;
    }

    /// <summary>
    /// Vision symbol list filtered to crypto: underlyingType COIN or PREMARKET in any saved exchangeInfo, or absent from
    /// all of them (delisted before the first snapshot, which predates the TradFi listings). ASCII names only.
    /// </summary>
    public static List<string> CryptoPerpetuals(string visionDir)
    {
        var listed = File.ReadAllLines(Path.Combine(visionDir, "symbols-usdt-perp.txt"))
            .Select(s => s.Trim())
            .Where(s => s.Length > 4 && s.All(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9'))
            .ToHashSet(StringComparer.Ordinal);
        var types = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var info in Directory.GetFiles(visionDir, "exchangeInfo-*.json"))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(info));
            foreach (var s in doc.RootElement.GetProperty("symbols").EnumerateArray())
            {
                var symbol = s.GetProperty("symbol").GetString()!;
                if (!types.TryGetValue(symbol, out var seen))
                {
                    types[symbol] = seen = new HashSet<string>(StringComparer.Ordinal);
                }

                seen.Add(s.TryGetProperty("underlyingType", out var t) ? t.GetString() ?? "" : "");
            }
        }

        // Binance reuses delisted tickers for stocks (MDTUSDT), so one crypto snapshot is enough to keep the coin's history.
        return listed
            .Where(s => !types.TryGetValue(s, out var t) || t.Contains("COIN") || t.Contains("PREMARKET"))
            .Where(s => !ExcludedBases.Contains(s[..^4], StringComparer.Ordinal))
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Adds every USDT contract Vision has a daily or monthly kline folder for to symbols-usdt-perp.txt. Names already in
    /// the file stay, so a contract that later drops out of the bucket is not lost. Today's exchangeInfo is saved beside it.
    /// </summary>
    private static async Task RefreshSymbolsAsync(HttpClient http, string dir, CancellationToken ct)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "symbols-usdt-perp.txt");
        var names = File.Exists(path) ? File.ReadAllLines(path).Select(s => s.Trim()).Where(s => s.Length > 0).ToHashSet(StringComparer.Ordinal) : [];
        var before = names.Count;
        foreach (var prefix in new[] { "data/futures/um/daily/klines/", "data/futures/um/monthly/klines/" })
        {
            foreach (var folder in await ListFoldersAsync(http, prefix, ct))
            {
                var name = folder[prefix.Length..].TrimEnd('/');
                if (name.EndsWith("USDT", StringComparison.Ordinal) && !name.Contains('_'))
                {
                    names.Add(name);
                }
            }
        }

        await File.WriteAllLinesAsync(path, names.OrderBy(s => s, StringComparer.Ordinal), ct);
        var info = await http.GetStringAsync("https://fapi.binance.com/fapi/v1/exchangeInfo", ct);
        await File.WriteAllTextAsync(Path.Combine(dir, $"exchangeInfo-{DateTime.UtcNow:yyyy-MM-dd}.json"), info, ct);
        Console.WriteLine($"Vision USDT contracts: {names.Count} ({names.Count - before} new).");
    }

    private static async Task<List<string>> ListFoldersAsync(HttpClient http, string prefix, CancellationToken ct)
    {
        var folders = new List<string>();
        var marker = "";
        for (var page = 0; page < 100; page++)
        {
            var url = $"{Bucket}?prefix={Uri.EscapeDataString(prefix)}&delimiter=/&marker={Uri.EscapeDataString(marker)}";
            var doc = XDocument.Parse(await http.GetStringAsync(url, ct));
            XNamespace ns = doc.Root!.Name.Namespace;
            var pageFolders = doc.Root.Elements(ns + "CommonPrefixes").Select(c => c.Element(ns + "Prefix")!.Value).ToList();
            folders.AddRange(pageFolders);
            var truncated = string.Equals(doc.Root.Element(ns + "IsTruncated")?.Value, "true", StringComparison.OrdinalIgnoreCase);
            if (!truncated || pageFolders.Count == 0)
            {
                break;
            }

            marker = doc.Root.Element(ns + "NextMarker")?.Value ?? pageFolders[^1];
        }

        return folders;
    }

    private static string? Stamp(string key)
    {
        var name = Path.GetFileNameWithoutExtension(key);
        var parts = name.Split('-');
        // SYMBOL-1h-YYYY-MM, SYMBOL-fundingRate-YYYY-MM, SYMBOL-metrics-YYYY-MM-DD
        return parts.Length switch
        {
            >= 5 => $"{parts[^3]}-{parts[^2]}-{parts[^1]}",
            4 => $"{parts[^2]}-{parts[^1]}",
            _ => null
        };
    }

    private static async Task<List<string>> ListAsync(HttpClient http, string prefix, CancellationToken ct)
    {
        var keys = new List<string>();
        var marker = "";
        for (var page = 0; page < 200; page++)
        {
            var url = $"{Bucket}?prefix={Uri.EscapeDataString(prefix)}&marker={Uri.EscapeDataString(marker)}";
            XDocument? doc = null;
            for (var attempt = 1; attempt <= 5 && doc is null; attempt++)
            {
                try
                {
                    doc = XDocument.Parse(await http.GetStringAsync(url, ct));
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
                {
                    await Task.Delay(500 * attempt, ct);
                }
            }

            if (doc is null)
            {
                Console.WriteLine($"  listing failed: {prefix}");
                break;
            }

            XNamespace ns = doc.Root!.Name.Namespace;
            var pageKeys = doc.Root.Elements(ns + "Contents").Select(c => c.Element(ns + "Key")!.Value).ToList();
            keys.AddRange(pageKeys);
            var truncated = string.Equals(doc.Root.Element(ns + "IsTruncated")?.Value, "true", StringComparison.OrdinalIgnoreCase);
            if (!truncated || pageKeys.Count == 0)
            {
                break;
            }

            marker = pageKeys[^1];
        }

        return keys;
    }

    private static async Task<bool> FetchAsync(HttpClient http, string key, string path, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                using var response = await BinanceHttpTransport.PublicGetAsync(http, Files + key, ct);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return false;
                }

                if (!response.IsSuccessStatusCode)
                {
                    await Task.Delay(400 * attempt, ct);
                    continue;
                }

                var bytes = await response.Content.ReadAsByteArrayAsync(ct);
                var tmp = path + ".part";
                await File.WriteAllBytesAsync(tmp, bytes, ct);
                File.Move(tmp, path, overwrite: true);
                return true;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                await Task.Delay(400 * attempt, ct);
            }
        }

        return false;
    }
}
