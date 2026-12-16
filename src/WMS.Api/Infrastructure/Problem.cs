using WMS.Contracts.V1;

namespace WMS.Api.Infrastructure;

// RFC 9457 problem+json with a stable machine code and the request id clients quote to support.
public static class Problem
{
    public static IResult Of(HttpContext ctx, int status, string code, string detail, IReadOnlyList<ItemError>? errors = null)
    {
        ctx.Items[ApiContext.ErrorCodeKey] = code;
        var body = new Dictionary<string, object?>
        {
            ["type"] = $"https://api.shipcodehub.com/docs/errors#{code}",
            ["title"] = Title(status),
            ["status"] = status,
            ["code"] = code,
            ["detail"] = detail,
            ["requestId"] = ctx.TraceIdentifier,
        };
        if (errors is { Count: > 0 }) body["errors"] = errors;
        return Results.Json(body, statusCode: status, contentType: "application/problem+json");
    }

    public static Task Write(HttpContext ctx, int status, string code, string detail) =>
        Of(ctx, status, code, detail).ExecuteAsync(ctx);

    private static string Title(int status) => status switch
    {
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        409 => "Conflict",
        413 => "Payload Too Large",
        422 => "Unprocessable Content",
        429 => "Too Many Requests",
        _ => "Error",
    };
}
