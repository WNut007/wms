using System.Security.Claims;
using WMS.Common.Auditing;

namespace WMS.Web.Auth;

// Builds the audit actor for the current request (or job). Order:
//   1. AuditScope.Begin(...) — explicit actor (jobs, API clients, impersonation)
//   2. HttpContext — signed-in user, client IP, device header/cookie, TraceIdentifier
//   3. nothing — background code without a scope is recorded as Source = Job
// AuditScope.WithReason(...) adds a reason on top of whichever actor wins.
internal sealed class HttpAuditContextProvider : IAuditContextProvider
{
    private readonly IHttpContextAccessor _http;

    public HttpAuditContextProvider(IHttpContextAccessor http) => _http = http;

    public AuditActor? Current
    {
        get
        {
            var reason = AuditScope.Reason;
            var scoped = AuditScope.Actor;
            if (scoped is not null)
                return reason is null ? scoped : scoped with { Reason = reason };

            var ctx = _http.HttpContext;
            if (ctx is null)
                return new AuditActor(null, null, "Job", Reason: reason);

            var user = ctx.User;
            Guid? userId = Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var g) ? g : null;
            var name = user.FindFirstValue(ClaimTypes.Name) ?? user.FindFirstValue(ClaimTypes.Email);
            var device = ctx.Request.Headers["X-Device-Id"].FirstOrDefault()
                         ?? ctx.Request.Cookies["wms.device"];
            var source = ctx.Request.Headers["X-Wms-Source"].FirstOrDefault()
                         ?? (ctx.Request.Path.StartsWithSegments("/api") ? "Api" : "Web");

            return new AuditActor(
                userId, name, source,
                CorrelationId: ctx.TraceIdentifier,
                ClientIp: ctx.Connection.RemoteIpAddress?.ToString(),
                DeviceId: device,
                Reason: reason);
        }
    }
}
