using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TradingPlatform.Domain.Errors;

namespace TradingPlatform.Binance;

/// <summary>
/// One place for Binance HTTP verbs. Signed GET/POST/PUT/DELETE keep the previous clock, weight,
/// HMAC and error mapping. Public GET is unsigned and does not apply live weight policy.
/// </summary>
public sealed class BinanceHttpTransport
{
    public const string SignedFuturesClientName = BinanceSignedRestClient.SignedFuturesClientName;
    public const string ListenKeyPath = "fapi/v1/listenKey";

    private readonly HttpClient _spot;
    private readonly HttpClient _futures;
    private readonly ILogger _logger;
    private readonly int _recvWindowMs;

    public BinanceHttpTransport(
        HttpClient spot,
        IHttpClientFactory httpFactory,
        ILogger logger,
        IConfiguration configuration)
    {
        _spot = spot;
        _futures = httpFactory.CreateClient(SignedFuturesClientName);
        _logger = logger;
        _recvWindowMs = configuration.GetValue("Binance:RecvWindowMs", 5000);
    }

    internal BinanceHttpTransport(HttpClient spot, HttpClient futures, ILogger logger, int recvWindowMs)
    {
        _spot = spot;
        _futures = futures;
        _logger = logger;
        _recvWindowMs = recvWindowMs;
    }

    public HttpClient Spot => _spot;
    public HttpClient Futures => _futures;

    public Task<JsonElement> SignedSpotAsync(
        HttpMethod method,
        string path,
        IReadOnlyDictionary<string, string> fields,
        string apiKey,
        string apiSecret,
        CancellationToken cancellationToken) =>
        SendAsync(_spot, method, path, fields, apiKey, apiSecret, cancellationToken);

    public Task<JsonElement> SignedFuturesAsync(
        HttpMethod method,
        string path,
        IReadOnlyDictionary<string, string> fields,
        string apiKey,
        string apiSecret,
        CancellationToken cancellationToken) =>
        SendAsync(_futures, method, path, fields, apiKey, apiSecret, cancellationToken);

    /// <summary>USER_STREAM endpoints take the API key header only. The secret is not sent or used.</summary>
    public async Task<JsonElement> KeyOnlyFuturesAsync(HttpMethod method, string apiKey, CancellationToken cancellationToken)
    {
        if (!await BinancePublicWeightGate.TryAcquireAsync(1, TimeSpan.FromSeconds(5), cancellationToken))
        {
            throw new DomainException(ErrorCodes.ExchangeRateLimit, "Binance IP weight budget is full. The request was not sent.");
        }

        using var request = new HttpRequestMessage(method, ListenKeyPath);
        request.Headers.TryAddWithoutValidation("X-MBX-APIKEY", apiKey);
        HttpResponseMessage response;
        try
        {
            response = await _futures.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new DomainException(ErrorCodes.ExchangeUnavailable, "Binance listen key request failed.", new Dictionary<string, object?> { ["error"] = ex.Message });
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new DomainException(ErrorCodes.ExchangeUnavailable, TrimBinanceError(body));
        }

        return string.IsNullOrWhiteSpace(body) ? default : JsonSerializer.Deserialize<JsonElement>(body);
    }

    /// <summary>Unsigned GET. Callers own weight, retry and null-on-failure policy.</summary>
    public static Task<HttpResponseMessage> PublicGetAsync(HttpClient client, string pathAndQuery, CancellationToken cancellationToken = default) =>
        client.GetAsync(pathAndQuery, cancellationToken);

    public static Task<HttpResponseMessage> PublicGetAsync(
        HttpClient client,
        string pathAndQuery,
        HttpCompletionOption completion,
        CancellationToken cancellationToken = default) =>
        client.GetAsync(pathAndQuery, completion, cancellationToken);

    private async Task<JsonElement> SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        IReadOnlyDictionary<string, string> fields,
        string apiKey,
        string apiSecret,
        CancellationToken cancellationToken)
    {
        var weight = BinancePublicWeight.ForRequest(path + (fields.ContainsKey("symbol") ? "?symbol=1" : ""));
        if (!await BinancePublicWeightGate.TryAcquireAsync(weight, WeightWait(method, path), cancellationToken))
        {
            throw new DomainException(
                ErrorCodes.ExchangeRateLimit,
                "Binance IP weight budget is full. The request was not sent.");
        }

        await EnsureClockAsync(client, force: false, cancellationToken);
        var (response, body) = await SendSignedOnceAsync(client, method, path, fields, apiKey, apiSecret, cancellationToken);
        if (!response.IsSuccessStatusCode && ReadBinanceCode(body) == -1021)
        {
            response.Dispose();
            await EnsureClockAsync(client, force: true, cancellationToken);
            (response, body) = await SendSignedOnceAsync(client, method, path, fields, apiKey, apiSecret, cancellationToken);
        }

        using var sent = response;
        if (IsFrequencyBan(response.StatusCode, body))
        {
            var pause = TimeSpan.FromMinutes(1);
            if (response.Headers.RetryAfter?.Delta is { } retry && retry > TimeSpan.Zero)
            {
                pause = retry;
            }

            BinancePublicWeightGate.CoolDown(pause);
            _logger.LogWarning("Binance asked this IP to slow down for {Seconds}s. Further requests wait.", (int)pause.TotalSeconds);
            throw new DomainException(ErrorCodes.ExchangeRateLimit, TrimBinanceError(body));
        }

        if (!response.IsSuccessStatusCode)
        {
            var code = ReadBinanceCode(body);
            var expected = code is { } binanceCode && (
                BenignCodes.Contains(binanceCode)
                || (binanceCode == -1121 && path.Contains("commissionRate", StringComparison.Ordinal)));
            var level = expected ? LogLevel.Debug : LogLevel.Warning;
            _logger.Log(level, "Binance signed {Path} failed: {Status} {Body}", path, (int)response.StatusCode, body);
            throw new DomainException(ClassifyFailure((int)response.StatusCode, body), TrimBinanceError(body));
        }

        return string.IsNullOrWhiteSpace(body)
            ? default
            : JsonSerializer.Deserialize<JsonElement>(body);
    }

    /// <summary>
    /// -4046 margin type unchanged and -4059 position side unchanged are success to callers.
    /// -2011 and -2013 (order unknown) are read by callers as confirmed absent.
    /// </summary>
    private static readonly HashSet<int> BenignCodes = [-4046, -4059, -2011, -2013];

    private async Task<(HttpResponseMessage Response, string Body)> SendSignedOnceAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        IReadOnlyDictionary<string, string> fields,
        string apiKey,
        string apiSecret,
        CancellationToken cancellationToken)
    {
        var query = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in fields)
        {
            query[kv.Key] = kv.Value;
        }
        query["timestamp"] = ServerNow(client).ToString(CultureInfo.InvariantCulture);
        query["recvWindow"] = _recvWindowMs.ToString(CultureInfo.InvariantCulture);
        var payload = string.Join("&", query.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
        var signature = BinanceHmac.Sign(apiSecret, payload);
        var url = $"{path}?{payload}&signature={signature}";

        using var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("X-MBX-APIKEY", apiKey);
        if (method == HttpMethod.Post)
        {
            request.Content = new StringContent(string.Empty, Encoding.UTF8, "application/x-www-form-urlencoded");
        }

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new DomainException(ErrorCodes.ExchangeUnavailable, "Binance signed request failed.", new Dictionary<string, object?> { ["error"] = ex.Message });
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        return (response, body);
    }

    private sealed class ClockState
    {
        public long OffsetMs;
        public DateTimeOffset SyncedAt = DateTimeOffset.MinValue;
        public readonly SemaphoreSlim Gate = new(1, 1);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ClockState> Clocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan ClockResync = TimeSpan.FromMinutes(10);

    private static ClockState ClockFor(HttpClient client) =>
        Clocks.GetOrAdd(client.BaseAddress?.ToString() ?? "", _ => new ClockState());

    private static long ServerNow(HttpClient client) =>
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + Volatile.Read(ref ClockFor(client).OffsetMs);

    /// <summary>
    /// Binance rejects a signed request whose timestamp is off its server clock by more than recvWindow (-1021).
    /// The local clock offset is measured against the server time endpoint and applied to every timestamp.
    /// </summary>
    private async Task EnsureClockAsync(HttpClient client, bool force, CancellationToken cancellationToken)
    {
        var state = ClockFor(client);
        if (!force && DateTimeOffset.UtcNow - state.SyncedAt < ClockResync)
        {
            return;
        }

        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            if (!force && DateTimeOffset.UtcNow - state.SyncedAt < ClockResync)
            {
                return;
            }

            var timePath = ReferenceEquals(client, _futures) ? "fapi/v1/time" : "api/v3/time";
            var sentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using var response = await PublicGetAsync(client, timePath, cancellationToken);
            var receivedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return;
            }

            var json = JsonSerializer.Deserialize<JsonElement>(body);
            if (json.ValueKind != JsonValueKind.Object
                || !json.TryGetProperty("serverTime", out var serverEl)
                || !serverEl.TryGetInt64(out var serverTime))
            {
                return;
            }

            var offset = serverTime - ((sentAt + receivedAt) / 2);
            Volatile.Write(ref state.OffsetMs, offset);
            if (Math.Abs(offset) > 1000)
            {
                _logger.LogWarning("Local clock is {OffsetMs} ms off Binance server time. Signed requests use the server clock.", offset);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Binance server time sync failed. The previous clock offset is kept.");
        }
        finally
        {
            state.SyncedAt = DateTimeOffset.UtcNow;
            state.Gate.Release();
        }
    }

    /// <summary>
    /// 5xx, -1006 and -1007 mean Binance may or may not have executed the request, so callers must look
    /// the order up instead of treating it as rejected.
    /// </summary>
    internal static string ClassifyFailure(int status, string body)
    {
        if (status >= 500)
        {
            return ErrorCodes.ExchangeUnavailable;
        }

        var code = ReadBinanceCode(body);
        return code is -1006 or -1007 or -1001 ? ErrorCodes.ExchangeUnavailable : ErrorCodes.OrderRejected;
    }

    /// <summary>Signed calls that change exchange state. They wait longer for weight so a stop or close is not dropped.</summary>
    internal static TimeSpan WeightWait(HttpMethod method, string path) =>
        method != HttpMethod.Get && path.Contains("order", StringComparison.OrdinalIgnoreCase)
            ? TimeSpan.FromSeconds(10)
            : TimeSpan.FromSeconds(2);

    private static int? ReadBinanceCode(string body)
    {
        try
        {
            var json = JsonSerializer.Deserialize<JsonElement>(body);
            if (json.ValueKind == JsonValueKind.Object
                && json.TryGetProperty("code", out var code)
                && code.TryGetInt32(out var value))
            {
                return value;
            }
        }
        catch
        {
            // not JSON
        }

        return null;
    }

    private static bool IsFrequencyBan(System.Net.HttpStatusCode status, string body) =>
        (int)status is 418 or 429
        || body.Contains("-1003", StringComparison.Ordinal)
        || body.Contains("too frequent", StringComparison.OrdinalIgnoreCase)
        || body.Contains("Too many requests", StringComparison.OrdinalIgnoreCase);

    /// <summary>Keeps the Binance error code in the message; callers match on codes such as -4130 and -2013.</summary>
    internal static string TrimBinanceError(string body)
    {
        try
        {
            var json = JsonSerializer.Deserialize<JsonElement>(body);
            if (json.ValueKind == JsonValueKind.Object && json.TryGetProperty("msg", out var msg))
            {
                var text = msg.GetString() ?? "Binance rejected the request.";
                return ReadBinanceCode(body) is { } code ? $"{text} (code {code})" : text;
            }
        }
        catch
        {
            // fall through
        }

        return string.IsNullOrWhiteSpace(body) ? "Binance rejected the request." : body.Trim();
    }
}
