using Dapper;
using WMS.Common.Multitenancy;
using WMS.Contracts.V1;
using WMS.DAL.Repositories.Master.PackKeys;
using WMS.DAL.Repositories.Master.Skus;

namespace WMS.Api.Data;

// PUT /wms/v1/products: one result per item, each item saved in its own transaction through the
// same SkuRepository.SaveAsync the SKU screen uses (same validation, barcode uniqueness, audit).
public sealed class ProductUpsertService
{
    private static readonly string[] Trackings = { "None", "Lot", "LotAndSerial" };
    private static readonly string[] Statuses = { "Active", "Inactive", "Discontinued", "Draft" };
    private readonly ITenantConnectionFactory _cf;
    private readonly ISkuRepositoryFactory _skus;

    public ProductUpsertService(ITenantConnectionFactory cf, ISkuRepositoryFactory skus)
    {
        _cf = cf;
        _skus = skus;
    }

    public async Task<BatchResult> UpsertAsync(Guid tenantId, Guid ownerId, IReadOnlyList<ProductUpsert> items, CancellationToken ct)
    {
        var results = new List<ItemResult>(items.Count);
        var repo = _skus.For(tenantId);
        using var db = _cf.CreateConnection(tenantId);
        Guid? defaultCategory = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < items.Count; i++)
        {
            var it = items[i];
            var sku = it.Sku?.Trim();
            var errors = new List<ItemError>();
            if (string.IsNullOrEmpty(sku)) errors.Add(new(ErrorCodes.Required, "ใส่ sku", "sku"));
            else if (!seen.Add(sku)) errors.Add(new(ErrorCodes.Validation, "sku ซ้ำในคำขอเดียวกัน", "sku"));
            if (it.TrackingMethod is { } tm && !Trackings.Contains(tm))
                errors.Add(new(ErrorCodes.Validation, "trackingMethod ต้องเป็น None | Lot | LotAndSerial", "trackingMethod"));
            if (it.Status is { } st && !Statuses.Contains(st))
                errors.Add(new(ErrorCodes.Validation, "status ต้องเป็น Active | Draft | Inactive | Discontinued", "status"));
            if (errors.Count > 0) { results.Add(new(i, sku, "rejected", errors)); continue; }

            try
            {
                var existing = await db.QuerySingleOrDefaultAsync<(Guid Id, Guid OwnerId)?>(new CommandDefinition(
                    "SELECT Id, OwnerId FROM master.Products WHERE Code = @sku;", new { sku }, cancellationToken: ct));
                if (existing is { } ex && ex.OwnerId != ownerId)
                {
                    results.Add(new(i, sku, "rejected", new[] { new ItemError(ErrorCodes.Conflict, "sku นี้เป็นของ Storer อื่น", "sku") }));
                    continue;
                }

                SkuEdit edit;
                if (existing is { } cur)
                    edit = await repo.GetAsync(cur.Id, ct) ?? throw new InvalidOperationException("ไม่พบสินค้า");
                else
                {
                    if (string.IsNullOrWhiteSpace(it.Name)) errors.Add(new(ErrorCodes.Required, "สินค้าใหม่ต้องมี name", "name"));
                    if (string.IsNullOrWhiteSpace(it.PackKey)) errors.Add(new(ErrorCodes.Required, "สินค้าใหม่ต้องมี packKey", "packKey"));
                    if (errors.Count > 0) { results.Add(new(i, sku, "rejected", errors)); continue; }
                    edit = new SkuEdit { Code = sku!, OwnerId = ownerId, Status = "Active", TrackingMethod = "None" };
                }

                if (it.Name is not null) edit.Name = it.Name;
                if (it.NameEn is not null) edit.NameEn = it.NameEn;
                if (it.Brand is not null) edit.Brand = it.Brand;
                if (it.TrackingMethod is not null) edit.TrackingMethod = it.TrackingMethod;
                if (it.ShelfLifeDays is not null) edit.ShelfLifeDays = it.ShelfLifeDays;
                if (it.Status is not null) edit.Status = it.Status;
                if (it.SellPrice is not null) edit.SellPrice = it.SellPrice;
                if (it.CostPrice is not null) edit.CostPrice = it.CostPrice;

                if (it.PackKey is not null)
                {
                    var pk = await db.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(@"
                        SELECT Id FROM master.PackKeys WHERE Code = @code AND Status = 'Active' AND (OwnerId IS NULL OR OwnerId = @ownerId);",
                        new { code = it.PackKey.Trim(), ownerId }, cancellationToken: ct));
                    if (pk is null) errors.Add(new(ErrorCodes.Unknown, $"ไม่พบ Pack Key {it.PackKey} (ของ Storer นี้หรือใช้ร่วม)", "packKey"));
                    else edit.PackKeyId = pk.Value;
                }
                if (it.Category is not null)
                {
                    var cat = await db.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
                        "SELECT Id FROM master.ProductCategories WHERE Code = @code AND IsActive = 1;",
                        new { code = it.Category.Trim() }, cancellationToken: ct));
                    if (cat is null) errors.Add(new(ErrorCodes.Unknown, $"ไม่พบหมวดสินค้า {it.Category}", "category"));
                    else edit.CategoryId = cat.Value;
                }
                else if (edit.CategoryId == Guid.Empty)
                {
                    defaultCategory ??= await db.QueryFirstOrDefaultAsync<Guid?>(new CommandDefinition(
                        "SELECT TOP (1) Id FROM master.ProductCategories WHERE IsActive = 1 ORDER BY Code;", cancellationToken: ct));
                    edit.CategoryId = defaultCategory ?? Guid.Empty;
                }
                if (errors.Count > 0) { results.Add(new(i, sku, "rejected", errors)); continue; }

                if (it.Barcodes is not null)
                {
                    // Keep row ids for codes the product already has, so history shows only real changes.
                    var byCode = edit.Barcodes.ToDictionary(b => b.Barcode, StringComparer.OrdinalIgnoreCase);
                    edit.Barcodes = it.Barcodes.Select(b => new ProductBarcodeRow
                    {
                        Id = byCode.TryGetValue(b.Code?.Trim() ?? "", out var old) ? old.Id : Guid.Empty,
                        Barcode = b.Code ?? "",
                        BarcodeType = string.IsNullOrWhiteSpace(b.Type) ? "EAN-13" : b.Type.Trim(),
                        IsPrimary = b.IsPrimary,
                        IsActive = true,
                    }).ToList();
                }

                await repo.SaveAsync(edit, userId: null, ct);
                results.Add(new(i, sku, existing is null ? "created" : "updated"));
            }
            catch (InvalidOperationException ex)
            {
                results.Add(new(i, sku, "rejected", new[] { new ItemError(ErrorCodes.Validation, ex.Message) }));
            }
        }
        var ok = results.Count(r => r.Result != "rejected");
        return new BatchResult(results.Count, ok, results.Count - ok, results);
    }
}
