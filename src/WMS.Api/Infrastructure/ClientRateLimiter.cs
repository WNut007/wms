using System.Collections.Concurrent;

namespace WMS.Api.Infrastructure;

// Per-client fixed one-minute window, per API instance. Good enough for phase 1 (one instance);
// a shared Redis counter replaces it when the API runs on several nodes (ADR-022 §4).
public sealed class ClientRateLimiter
{
    private readonly ConcurrentDictionary<Guid, Window> _windows = new();
    private readonly Func<DateTime> _now;

    public ClientRateLimiter(Func<DateTime>? now = null) => _now = now ?? (() => DateTime.UtcNow);

    public (bool Allowed, int Remaining, int ResetSeconds) Hit(Guid clientId, int limitPerMinute)
    {
        var now = _now();
        var minute = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc);
        var w = _windows.AddOrUpdate(clientId, _ => new Window(minute, 1),
            (_, cur) => cur.Start == minute ? cur with { Count = cur.Count + 1 } : new Window(minute, 1));
        var reset = (int)Math.Ceiling((minute.AddMinutes(1) - now).TotalSeconds);
        return (w.Count <= limitPerMinute, Math.Max(0, limitPerMinute - w.Count), reset);
    }

    private sealed record Window(DateTime Start, int Count);
}
