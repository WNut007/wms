using System.Diagnostics;
using Microsoft.Extensions.Options;
using WMS.Contracts.V1;
using WMS.Integration.Auth;
using WMS.Integration.Data;

namespace WMS.Api.Infrastructure;

// Runs for every /{product}/v1 call: key -> client -> IP allowlist -> rate limit; then writes one
// integration.PublicApiCallLog row (live tenant DB, with the environment) whatever the outcome.
public sealed class ApiGateMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ApiGateMiddleware> _log;

    public ApiGateMiddleware(RequestDelegate next, ILogger<ApiGateMiddleware> log)
    {
        _next = next;
        _log = log;
    }

    public async Task InvokeAsync(HttpContext ctx, IApiKeyResolver resolver, ClientRateLimiter limiter,
        IApiClientRepositoryFactory clients, IOptions<ApiOptions> opt)
    {
        var sw = Stopwatch.StartNew();
        ctx.Response.Headers["X-Request-Id"] = ctx.TraceIdentifier;
        var auth = ctx.Request.Headers.Authorization.ToString();
        var bearer = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : null;

        var r = await resolver.ResolveAsync(bearer, opt.Value.Environment, ctx.RequestAborted);
        if (r.Principal is null)
        {
            ctx.Response.Headers.WWWAuthenticate = "Bearer";
            var status = r.ErrorCode is "module_not_licensed" or "client_suspended" ? 403 : 401;
            await Problem.Write(ctx, status, r.ErrorCode!, r.Message!);
            return; // unknown key: no tenant to log against
        }

        var p = r.Principal;
        ctx.Items[ApiContext.PrincipalKey] = p;
        try
        {
            if (!IpAllowlist.Allows(p.Client.IpAllowlist, ctx.Connection.RemoteIpAddress))
            {
                await Problem.Write(ctx, 403, ErrorCodes.IpNotAllowed, $"IP {ctx.Connection.RemoteIpAddress} ไม่อยู่ในรายการที่อนุญาต");
                return;
            }
            var (ok, remaining, reset) = limiter.Hit(p.Client.Id, p.Client.RateLimitPerMin);
            ctx.Response.Headers["X-RateLimit-Limit"] = p.Client.RateLimitPerMin.ToString();
            ctx.Response.Headers["X-RateLimit-Remaining"] = remaining.ToString();
            ctx.Response.Headers["X-RateLimit-Reset"] = reset.ToString();
            if (!ok)
            {
                ctx.Response.Headers.RetryAfter = reset.ToString();
                await Problem.Write(ctx, 429, ErrorCodes.RateLimited, $"เกิน {p.Client.RateLimitPerMin} ครั้งต่อนาที ลองใหม่ใน {reset} วินาที");
                return;
            }
            await _next(ctx);
        }
        catch (Exception ex) when (!ctx.Response.HasStarted)
        {
            _log.LogError(ex, "API call failed {RequestId}", ctx.TraceIdentifier);
            await Problem.Write(ctx, 500, ErrorCodes.Internal, "เกิดข้อผิดพลาดภายใน แจ้ง requestId นี้กับทีมงาน");
        }
        finally
        {
            sw.Stop();
            try
            {
                await clients.For(p.TenantId).LogCallAsync(new ApiCallRow
                {
                    ApiClientId = p.Client.Id, KeyId = p.KeyId, Environment = p.Environment,
                    Method = ctx.Request.Method, Path = ctx.Request.Path + ctx.Request.QueryString,
                    Status = ctx.Response.StatusCode, DurationMs = (int)Math.Min(int.MaxValue, sw.ElapsedMilliseconds),
                    RequestId = ctx.TraceIdentifier, ErrorCode = ctx.Items[ApiContext.ErrorCodeKey] as string,
                    ItemCount = ctx.Items[ApiContext.ItemCountKey] as int?, Ip = ctx.Connection.RemoteIpAddress?.ToString(),
                });
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Could not write API call log {RequestId}", ctx.TraceIdentifier);
            }
        }
    }
}
