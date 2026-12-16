using Microsoft.Extensions.Options;
using WMS.Api.Data;
using WMS.Api.Infrastructure;
using WMS.Contracts.V1;
using WMS.Integration.Keys;

namespace WMS.Api.Endpoints;

public static class WmsV1Endpoints
{
    public const string Version = "v1";

    public static void MapWmsV1(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/wms/v1").WithTags("WMS v1");

        g.MapGet("/ping", (HttpContext ctx) =>
        {
            var p = ctx.Principal();
            return Results.Ok(new PingResponse(p.Client.Name, p.Client.Code, p.Environment,
                p.Client.Owners.Select(o => new OwnerRef(o.Code, o.Name)).ToList(), p.Client.Scopes, DateTime.UtcNow, Version));
        }).WithSummary("ตรวจ key: ผู้เชื่อมต่อ, ระบบ (live/test), Storer และสิทธิ์").Produces<PingResponse>();

        g.MapGet("/warehouses", async (HttpContext ctx, ApiReadRepository repo, CancellationToken ct) =>
            Results.Ok(await repo.WarehousesAsync(ctx.Principal().TenantId, ct)))
            .WithSummary("รายการคลังสินค้า").Produces<IReadOnlyList<WarehouseDto>>();

        g.MapGet("/uoms", async (HttpContext ctx, ApiReadRepository repo, CancellationToken ct) =>
            Results.Ok(await repo.UomsAsync(ctx.Principal().TenantId, ct)))
            .WithSummary("หน่วยนับ").Produces<IReadOnlyList<UomDto>>();

        g.MapGet("/carriers", async (HttpContext ctx, ApiReadRepository repo, CancellationToken ct) =>
            Results.Ok(await repo.CarriersAsync(ctx.Principal().TenantId, ct)))
            .WithSummary("ขนส่ง").Produces<IReadOnlyList<CarrierDto>>();

        g.MapGet("/products/{sku}", async (HttpContext ctx, string sku, string? owner, ApiReadRepository repo, CancellationToken ct) =>
        {
            var (o, err) = ctx.ResolveOwner(owner);
            if (err is not null) return err;
            var dto = await repo.ProductAsync(ctx.Principal().TenantId, o!.Id, sku, ct);
            return dto is null ? Problem.Of(ctx, 404, ErrorCodes.NotFound, $"ไม่พบ sku {sku} ของ Storer {o.Code}") : Results.Ok(dto);
        }).RequireScope(ApiScopes.ProductsRead).WithSummary("ดูสินค้า 1 รายการ").Produces<ProductDto>();

        g.MapGet("/products", async (HttpContext ctx, string? owner, DateTime? updatedSince, string? cursor, int? limit,
            ApiReadRepository repo, CancellationToken ct) =>
        {
            var (o, err) = ctx.ResolveOwner(owner);
            if (err is not null) return err;
            DateTime? afterAt = null; Guid? afterId = null;
            if (!string.IsNullOrEmpty(cursor))
            {
                if (!Cursor.TryKeyset(cursor, out var at, out var id))
                    return Problem.Of(ctx, 400, ErrorCodes.InvalidCursor, "cursor ไม่ถูกต้อง ใช้ค่า nextCursor จากหน้าก่อน");
                afterAt = at; afterId = id;
            }
            var since = updatedSince?.ToUniversalTime();
            var (items, next) = await repo.ProductsAsync(ctx.Principal().TenantId, o!.Id, since, afterAt, afterId,
                Math.Clamp(limit ?? 100, 1, 200), ct);
            ctx.SetItemCount(items.Count);
            return Results.Ok(new Page<ProductDto>(items, next));
        }).RequireScope(ApiScopes.ProductsRead)
          .WithSummary("รายการสินค้า (ซิงก์ด้วย updatedSince + cursor, สูงสุด 200 ต่อหน้า)").Produces<Page<ProductDto>>();

        g.MapPut("/products", async (HttpContext ctx, ProductUpsertRequest body, ProductUpsertService svc,
            IOptions<ApiOptions> opt, CancellationToken ct) =>
        {
            if (body.Items is null || body.Items.Count == 0)
                return Problem.Of(ctx, 422, ErrorCodes.Validation, "items ว่าง");
            if (body.Items.Count > opt.Value.MaxBatchItems)
                return Problem.Of(ctx, 413, ErrorCodes.TooManyItems, $"ส่งได้ครั้งละไม่เกิน {opt.Value.MaxBatchItems} รายการ");
            var (o, err) = ctx.ResolveOwner(body.Owner);
            if (err is not null) return err;
            ctx.SetItemCount(body.Items.Count);
            var result = await svc.UpsertAsync(ctx.Principal().TenantId, o!.Id, body.Items, ct);
            if (result.Failed > 0) ctx.Items[ApiContext.ErrorCodeKey] = result.Succeeded == 0 ? "all_rejected" : "partial";
            return Results.Ok(result);
        }).RequireScope(ApiScopes.ProductsWrite)
          .WithSummary("เพิ่ม / แก้สินค้าเป็นชุด (สูงสุด 500) ผลแยกรายการ").Produces<BatchResult>();

        g.MapGet("/inventory/balances", async (HttpContext ctx, string? owner, string? sku, string? warehouse, bool? byLot,
            string? cursor, int? limit, ApiReadRepository repo, CancellationToken ct) =>
        {
            var (o, err) = ctx.ResolveOwner(owner);
            if (err is not null) return err;
            var skip = 0;
            if (!string.IsNullOrEmpty(cursor) && !Cursor.TryOffset(cursor, out skip))
                return Problem.Of(ctx, 400, ErrorCodes.InvalidCursor, "cursor ไม่ถูกต้อง ใช้ค่า nextCursor จากหน้าก่อน");
            var (items, next) = await repo.BalancesAsync(ctx.Principal().TenantId, o!.Id, Blank(sku), Blank(warehouse),
                byLot ?? false, skip, Math.Clamp(limit ?? 200, 1, 1000), ct);
            ctx.SetItemCount(items.Count);
            return Results.Ok(new Page<BalanceDto>(items, next));
        }).RequireScope(ApiScopes.InventoryRead)
          .WithSummary("ยอดสต็อก (หน่วยฐาน) ต่อ SKU / คลัง / ล็อต").Produces<Page<BalanceDto>>();
    }

    private static string? Blank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
}
