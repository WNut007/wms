using WMS.Contracts.V1;
using WMS.Integration.Auth;
using WMS.Integration.Data;

namespace WMS.Api.Infrastructure;

public static class ApiContext
{
    public const string PrincipalKey = "api.principal";
    public const string ErrorCodeKey = "api.error";
    public const string ItemCountKey = "api.items";

    public static ApiPrincipal Principal(this HttpContext ctx) =>
        (ApiPrincipal)(ctx.Items[PrincipalKey] ?? throw new InvalidOperationException("No API principal"));

    public static ApiPrincipal? PrincipalOrNull(this HttpContext ctx) => ctx.Items[PrincipalKey] as ApiPrincipal;

    public static void SetItemCount(this HttpContext ctx, int n) => ctx.Items[ItemCountKey] = n;

    // owner code -> one of the client's Storers. Left out = the client's only Storer.
    public static (ApiOwner? Owner, IResult? Error) ResolveOwner(this HttpContext ctx, string? code)
    {
        var owners = ctx.Principal().Client.Owners;
        if (string.IsNullOrWhiteSpace(code))
        {
            if (owners.Count == 1) return (owners[0], null);
            return (null, Problem.Of(ctx, 400, ErrorCodes.OwnerRequired,
                "ผู้เชื่อมต่อนี้มีหลาย Storer กรุณาระบุ owner: " + string.Join(", ", owners.Select(o => o.Code))));
        }
        var o = owners.FirstOrDefault(x => string.Equals(x.Code, code.Trim(), StringComparison.OrdinalIgnoreCase));
        return o is null
            ? (null, Problem.Of(ctx, 403, ErrorCodes.OwnerNotAllowed, $"key นี้ไม่มีสิทธิ์ใน Storer {code}"))
            : (o, null);
    }
}

// .RequireScope("wms:products:read") on an endpoint.
public static class ScopeFilter
{
    public static RouteHandlerBuilder RequireScope(this RouteHandlerBuilder b, string scope) =>
        b.AddEndpointFilter(async (ic, next) =>
        {
            var p = ic.HttpContext.Principal();
            if (!p.HasScope(scope))
                return Problem.Of(ic.HttpContext, 403, ErrorCodes.ScopeMissing, $"key นี้ไม่มีสิทธิ์ {scope}");
            return await next(ic);
        }).WithMetadata(new RequiredScopeAttribute(scope));
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class RequiredScopeAttribute : Attribute
{
    public RequiredScopeAttribute(string scope) => Scope = scope;
    public string Scope { get; }
}
