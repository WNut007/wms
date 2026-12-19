using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;

namespace WMS.BLL.Services.Oms.Platforms;

// HTTP plumbing shared by the three adapters: pacing, timing, call log,
// failure classification. Platform-level error fields are checked by each adapter.
public abstract class PlatformAdapterBase
{
    protected static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);

    protected static async Task<(JsonDocument Json, int Status)> SendJsonAsync(
        PlatformCallContext ctx, HttpRequestMessage request, string endpoint, CancellationToken ct)
    {
        var (bytes, status, _) = await SendRawAsync(ctx, request, endpoint, ct);
        try
        {
            return (JsonDocument.Parse(bytes), status);
        }
        catch (JsonException ex)
        {
            throw new PlatformApiException(
                status >= 500 ? PlatformFailureKind.Transient : PlatformFailureKind.Permanent,
                "bad_json", $"{endpoint}: response is not JSON (HTTP {status}).", ex);
        }
    }

    protected static async Task<(byte[] Body, int Status, string? ContentType)> SendRawAsync(
        PlatformCallContext ctx, HttpRequestMessage request, string endpoint, CancellationToken ct)
    {
        await PaceAsync(ctx, ct);
        var sw = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CallTimeout);
        HttpResponseMessage response;
        try
        {
            response = await ctx.Http.SendAsync(request, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            ctx.Calls.Add(new PlatformApiCall(endpoint, null, (int)sw.ElapsedMilliseconds, "network", null));
            throw new PlatformApiException(PlatformFailureKind.Transient, "network", $"{endpoint}: {ex.GetType().Name}", ex);
        }

        using (response)
        {
            var body = await response.Content.ReadAsByteArrayAsync(ct);
            var status = (int)response.StatusCode;
            var requestId = response.Headers.TryGetValues("x-request-id", out var ids) ? ids.FirstOrDefault() : null;
            ctx.Calls.Add(new PlatformApiCall(endpoint, status, (int)sw.ElapsedMilliseconds,
                response.IsSuccessStatusCode ? null : "http_" + status, requestId));

            if (!response.IsSuccessStatusCode)
            {
                var kind = response.StatusCode switch
                {
                    HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout => PlatformFailureKind.Transient,
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => PlatformFailureKind.Auth,
                    _ when status >= 500 => PlatformFailureKind.Transient,
                    _ => PlatformFailureKind.Permanent,
                };
                // Some platforms answer errors with a JSON body on a non-2xx status;
                // the adapter's own error check gets first look when it is JSON.
                if (kind == PlatformFailureKind.Permanent && body.Length > 0 && body[0] == (byte)'{')
                    return (body, status, response.Content.Headers.ContentType?.MediaType);
                throw new PlatformApiException(kind, "http_" + status, $"{endpoint}: HTTP {status}.");
            }
            return (body, status, response.Content.Headers.ContentType?.MediaType);
        }
    }

    private static async Task PaceAsync(PlatformCallContext ctx, CancellationToken ct)
    {
        var limit = Math.Max(1, ctx.App.RateLimitPerMinute);
        var gap = TimeSpan.FromMilliseconds(60000.0 / limit);
        var wait = ctx.LastCallAt + gap - DateTime.UtcNow;
        if (wait > TimeSpan.Zero && wait < TimeSpan.FromSeconds(10)) await Task.Delay(wait, ct);
        ctx.LastCallAt = DateTime.UtcNow;
    }

    protected static string Query(IEnumerable<KeyValuePair<string, string>> parameters) =>
        string.Join("&", parameters.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));

    protected static string TrimBase(string url) => url.TrimEnd('/');

    // ---- JSON helpers (platforms are loose with types: numbers as strings and vice versa) ----

    protected static JsonElement? Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    protected static JsonElement? Path(JsonElement e, params string[] names)
    {
        JsonElement? cur = e;
        foreach (var n in names)
        {
            if (cur is null) return null;
            cur = Prop(cur.Value, n);
        }
        return cur;
    }

    protected static string? Str(JsonElement e, string name)
    {
        var v = Prop(e, name);
        if (v is null) return null;
        return v.Value.ValueKind switch
        {
            JsonValueKind.String => v.Value.GetString(),
            JsonValueKind.Number => v.Value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => v.Value.GetRawText(),
        };
    }

    protected static decimal Dec(JsonElement e, string name)
    {
        var v = Prop(e, name);
        if (v is null) return 0m;
        if (v.Value.ValueKind == JsonValueKind.Number && v.Value.TryGetDecimal(out var d)) return d;
        return decimal.TryParse(Str(e, name), NumberStyles.Number, CultureInfo.InvariantCulture, out var p) ? p : 0m;
    }

    protected static long Long(JsonElement e, string name)
    {
        var v = Prop(e, name);
        if (v is null) return 0;
        if (v.Value.ValueKind == JsonValueKind.Number && v.Value.TryGetInt64(out var l)) return l;
        return long.TryParse(Str(e, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : 0;
    }

    protected static bool Bool(JsonElement e, string name)
    {
        var v = Prop(e, name);
        return v is not null && (v.Value.ValueKind == JsonValueKind.True
            || (v.Value.ValueKind == JsonValueKind.String && bool.TryParse(v.Value.GetString(), out var b) && b));
    }

    protected static IEnumerable<JsonElement> Arr(JsonElement? e) =>
        e is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : Enumerable.Empty<JsonElement>();

    protected static DateTime? FromUnixSeconds(long s) => s > 0 ? DateTimeOffset.FromUnixTimeSeconds(s).UtcDateTime : null;
    protected static DateTime? FromUnixMillis(long ms) => ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : null;

    protected static DateTime? ParseIso(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d.UtcDateTime : null;

    protected static string? Header(IReadOnlyDictionary<string, string> headers, string name) =>
        headers.FirstOrDefault(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    // Masked buyer data (Shopee / TikTok mask after a while) is kept as-is and flagged by the ingest step.
    protected static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
