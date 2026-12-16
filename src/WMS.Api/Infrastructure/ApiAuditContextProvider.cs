using WMS.Common.Auditing;

namespace WMS.Api.Infrastructure;

// Writes made through the API show on audit.ChangeLog as "API:<client code>" with source Api.
// CreatedBy / UpdatedBy stay NULL (CLAUDE.md: public-API writes pass null, never a fabricated user).
public sealed class ApiAuditContextProvider : IAuditContextProvider
{
    private readonly IHttpContextAccessor _http;
    public ApiAuditContextProvider(IHttpContextAccessor http) => _http = http;

    public AuditActor? Current
    {
        get
        {
            if (AuditScope.Actor is { } a) return a;
            var ctx = _http.HttpContext;
            var p = ctx?.PrincipalOrNull();
            if (ctx is null || p is null) return null;
            return new AuditActor(null, $"API:{p.Client.Code}", "Api", ctx.TraceIdentifier,
                ctx.Connection.RemoteIpAddress?.ToString(), p.KeyId, AuditScope.Reason);
        }
    }
}
