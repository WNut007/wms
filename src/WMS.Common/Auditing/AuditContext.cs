namespace WMS.Common.Auditing;

// Who / where / why of a database write. TenantConnectionFactory pushes it into
// SQL Server SESSION_CONTEXT on every connection open; the generic audit triggers
// (audit.usp_EnableAudit, migration 20261215_037) copy it onto each audit.ChangeLog row.
public sealed record AuditActor(
    Guid? UserId,
    string? UserName,
    string Source,              // Web / Mobile / Job / Api
    string? CorrelationId = null,
    string? ClientIp = null,
    string? DeviceId = null,
    string? Reason = null);

// Current actor for the running code path. Web: built from HttpContext claims.
// Background jobs: AuditScope.Begin(...) (AsyncLocal) overrides it.
public interface IAuditContextProvider
{
    AuditActor? Current { get; }
}

// AsyncLocal override: jobs without HttpContext, or a web action that wants to attach
// a reason to the writes it does ("using (AuditScope.WithReason("cycle count fix")) ...").
public static class AuditScope
{
    private static readonly AsyncLocal<AuditActor?> _actor = new();
    private static readonly AsyncLocal<string?> _reason = new();

    public static AuditActor? Actor => _actor.Value;
    public static string? Reason => _reason.Value;

    public static IDisposable Begin(AuditActor actor)
    {
        var previous = _actor.Value;
        _actor.Value = actor;
        return new Restore(() => _actor.Value = previous);
    }

    // Only attaches a reason; the actor still comes from the request / job scope.
    public static IDisposable WithReason(string? reason)
    {
        var previous = _reason.Value;
        _reason.Value = string.IsNullOrWhiteSpace(reason) ? previous : reason.Trim();
        return new Restore(() => _reason.Value = previous);
    }

    private sealed class Restore : IDisposable
    {
        private Action? _undo;
        public Restore(Action undo) => _undo = undo;
        public void Dispose()
        {
            _undo?.Invoke();
            _undo = null;
        }
    }
}
