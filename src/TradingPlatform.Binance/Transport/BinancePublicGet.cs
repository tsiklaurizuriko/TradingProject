using System.Net;
using System.Text.Json;

namespace TradingPlatform.Binance;

/// <summary>
/// Research and CLI public GET. Live market data keeps its own skip-on-weight policy;
/// this helper keeps the historical 5-retry / pause semantics used by offline readers.
/// </summary>
public static class BinancePublicGet
{
    public static async Task<JsonDocument?> GetDocumentAsync(
        HttpClient http,
        string url,
        CancellationToken cancellationToken,
        int retries = 5,
        TimeSpan? pause = null,
        bool emptyOnBadRequest = false)
    {
        var wait = pause ?? TimeSpan.FromMilliseconds(80);
        Exception? last = null;
        var attempts = Math.Max(1, retries);
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var response = await BinanceHttpTransport.PublicGetAsync(http, url, cancellationToken);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    await Task.Delay(wait * attempt, cancellationToken);
                    continue;
                }

                if (emptyOnBadRequest && response.StatusCode == HttpStatusCode.BadRequest)
                {
                    return null;
                }

                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            }
            catch (HttpRequestException ex)
            {
                last = ex;
                await Task.Delay(wait * attempt, cancellationToken);
            }
        }

        throw last ?? new HttpRequestException($"Binance request failed: {url}");
    }

    public static async Task<string> GetStringAsync(
        HttpClient http,
        string url,
        CancellationToken cancellationToken,
        int retries = 5,
        TimeSpan? pause = null)
    {
        using var doc = await GetDocumentAsync(http, url, cancellationToken, retries, pause)
            ?? throw new HttpRequestException($"Binance request returned empty: {url}");
        return doc.RootElement.GetRawText();
    }
}
