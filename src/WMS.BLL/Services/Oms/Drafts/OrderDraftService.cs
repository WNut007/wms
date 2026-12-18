using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using WMS.BLL.Services.Inventory;
using WMS.Common.Inventory;
using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms.Drafts;

// Order entry grid. Every keyed line is saved at once into an order draft, so the grid
// pages on the server and a closed tab loses nothing. On confirm the draft becomes one
// manual order per delivery point (lines without a point go to the order's own address).
public sealed class OrderDraftService : IOrderDraftService
{
    public const int MaxLines = 5000;
    private static readonly TimeSpan ProductTtl = TimeSpan.FromMinutes(2);

    private readonly IOmsRepositoryFactory _repos;
    private readonly IChannelOrderService _orders;
    private readonly IMemoryCache _cache;
    private readonly ILotAttributeRulesService? _lotRules;

    public OrderDraftService(IOmsRepositoryFactory repos, IChannelOrderService orders, IMemoryCache cache,
        ILotAttributeRulesService? lotRules = null)
    {
        _repos = repos;
        _orders = orders;
        _cache = cache;
        _lotRules = lotRules;
    }

    // ── Drafts ──────────────────────────────────────────────────────────

    public Task<Guid> StartAsync(Guid tenantId, Guid ownerId, string? headerJson, Guid? userId, CancellationToken ct = default) =>
        _repos.OrderDrafts(tenantId).CreateDraftAsync(ownerId, CleanHeader(headerJson), userId, ct);

    public async Task SaveHeaderAsync(Guid tenantId, Guid ownerId, Guid draftId, string? headerJson, Guid? userId, CancellationToken ct = default)
    {
        if (!await _repos.OrderDrafts(tenantId).SaveHeaderAsync(ownerId, draftId, CleanHeader(headerJson), userId, ct))
            throw new DraftClosedException();
    }

    public async Task DiscardAsync(Guid tenantId, Guid ownerId, Guid draftId, Guid? userId, CancellationToken ct = default)
    {
        if (!await _repos.OrderDrafts(tenantId).SetStatusAsync(ownerId, draftId, "Open", "Discarded", null, userId, ct))
            throw new DraftClosedException();
    }

    // Only a JSON object, at most 8 KB: the draft header is the form's own state, never trusted on confirm.
    private static string? CleanHeader(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        if (json.Length > 8000) throw new DraftInputException("ข้อมูลหัวออเดอร์ยาวเกินไป");
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new DraftInputException("ข้อมูลหัวออเดอร์ไม่ถูกต้อง");
        }
        catch (JsonException) { throw new DraftInputException("ข้อมูลหัวออเดอร์ไม่ถูกต้อง"); }
        return json;
    }

    // ── Lines ───────────────────────────────────────────────────────────

    public Task<OrderDraftLinePage> GetPageAsync(Guid tenantId, Guid ownerId, Guid draftId, string? search, bool newestFirst,
        int page, int pageSize, CancellationToken ct = default)
    {
        var size = Math.Clamp(pageSize, 10, 200);
        return _repos.OrderDrafts(tenantId).GetLinesPageAsync(ownerId, draftId, search, newestFirst, (Math.Max(1, page) - 1) * size, size, ct);
    }

    public async Task<DraftChange> AddLineAsync(Guid tenantId, Guid ownerId, Guid draftId, DraftLineInput input, long? beforeLineId,
        Guid? userId, CancellationToken ct = default)
    {
        var repo = _repos.OrderDrafts(tenantId);
        var totals = await repo.GetTotalsAsync(ownerId, draftId, ct);
        if (totals.Lines >= MaxLines) throw new DraftInputException($"ออเดอร์หนึ่งใบมีได้ไม่เกิน {MaxLines:#,0} บรรทัด");
        if (input.Quantity <= 0) throw new DraftInputException("จำนวนต้องมากกว่า 0");
        CheckMoney(input.UnitPrice, input.LineDiscount);
        await CheckPointAsync(tenantId, ownerId, input.DeliveryPointId, ct);

        NewOrderDraftLine line;
        if (input.ProductId is { } productId)
        {
            var p = await ProductAsync(tenantId, ownerId, productId, ct) ?? throw new DraftInputException("ไม่พบสินค้านี้ของเจ้าของสินค้า");
            var uom = input.UomId is { } uomId ? p.Uoms.FirstOrDefault(u => u.UomId == uomId) : p.Uoms.FirstOrDefault(u => u.IsBase) ?? p.Uoms.FirstOrDefault();
            if (uom is null) throw new DraftInputException("หน่วยนี้ใช้กับสินค้านี้ไม่ได้");
            beforeLineId = await GroupStartAsync(repo, ownerId, draftId, beforeLineId, ct);
            if (await repo.GetVirtualKitAsync(ownerId, productId, ct) is { } bom)
            {
                // Virtual kit (BOM): one Kit line (price) + its components, each in its base unit.
                if (Clean(input.Lot).Count > 0) throw new DraftInputException("ชุดเสมือนระบุ Lot ที่บรรทัดชุดไม่ได้ ระบุที่บรรทัดชิ้นส่วนแทน");
                var kitLine = new NewOrderDraftLine(productId, p.Code, p.Name, uom.UomId, uom.Code, input.Quantity,
                    input.UnitPrice ?? uom.Price, input.LineDiscount, null, input.DeliveryPointId);
                var parts = await ExplodeAsync(tenantId, ownerId, bom, input.Quantity * uom.Factor, ct);
                var kitId = await repo.AddKitAsync(ownerId, draftId, kitLine, bom.BomId, parts, beforeLineId, userId, ct) ?? throw new DraftClosedException();
                var ids = (await repo.GetLinesAsync(ownerId, draftId, null, ct)).Where(l => l.Id == kitId || l.ParentLineId == kitId).Select(l => l.Id).ToArray();
                return await ChangeAsync(repo, ownerId, draftId, ids, ct);
            }
            var lot = await CheckLotAsync(tenantId, ownerId, productId, Clean(input.Lot), ct);
            line = new NewOrderDraftLine(productId, p.Code, p.Name, uom.UomId, uom.Code, input.Quantity,
                input.UnitPrice ?? uom.Price, input.LineDiscount, uom.WeightKg, input.DeliveryPointId, LotCriteria.ToJson(lot));
        }
        else
        {
            // Pack / bundle SKU from the SKU mapping screen: resolved through its mapping on confirm.
            var code = (input.ProductCode ?? "").Trim();
            var sku = code.Length == 0 ? null : await _repos.SkuMappings(tenantId).FindSellerSkuAsync(ownerId, code, ct);
            if (sku is null) throw new DraftInputException("ไม่พบสินค้านี้ของเจ้าของสินค้า");
            if (Clean(input.Lot).Count > 0) throw new DraftInputException("ระบุ Lot ได้เฉพาะสินค้าเดี่ยว ไม่ใช่แพ็ก/ชุด");
            line = new NewOrderDraftLine(null, sku.SellerSku, sku.ItemName, null, sku.MappingType == "Bundle" ? "ชุด" : "แพ็ก",
                input.Quantity, input.UnitPrice ?? sku.Price, input.LineDiscount, null, input.DeliveryPointId);
            beforeLineId = await GroupStartAsync(repo, ownerId, draftId, beforeLineId, ct);
        }

        var id = await repo.AddLineAsync(ownerId, draftId, line, beforeLineId, userId, ct) ?? throw new DraftClosedException();
        return await ChangeAsync(repo, ownerId, draftId, new[] { id }, ct);
    }

    // One edit for one or many lines. Fields left null are kept. Unit is matched by code so a bulk
    // "change unit" works across products; lines whose product has no such unit are skipped.
    public async Task<DraftEditResult> EditAsync(Guid tenantId, Guid ownerId, Guid draftId, IReadOnlyCollection<long> ids, DraftLinePatch patch,
        Guid? userId, CancellationToken ct = default)
    {
        if (ids.Count == 0) throw new DraftInputException("ยังไม่ได้เลือกบรรทัด");
        if (patch.Quantity is <= 0) throw new DraftInputException("จำนวนต้องมากกว่า 0");
        CheckMoney(patch.UnitPrice, patch.LineDiscount ?? 0);
        if (!patch.ClearDeliveryPoint) await CheckPointAsync(tenantId, ownerId, patch.DeliveryPointId, ct);

        var repo = _repos.OrderDrafts(tenantId);
        var current = await repo.GetLinesAsync(ownerId, draftId, ids.Distinct().ToArray(), ct);
        var before = new List<OrderDraftLineValues>();
        var after = new List<OrderDraftLineValues>();
        var skipped = 0;
        foreach (var l in current)
        {
            var v = Values(l);
            var component = l.LineKind == "Component";
            if (component && (patch.Quantity is not null || patch.UomId is not null || patch.UomCode is not null || patch.UnitPrice is not null
                              || patch.LineDiscount is not null || patch.DeliveryPointId is not null || patch.ClearDeliveryPoint))
            { skipped++; continue; }   // a kit component follows its kit line: change the kit instead
            if (l.LineKind == "Kit" && patch.Lot is { Count: > 0 }) { skipped++; continue; }
            var next = v with
            {
                Quantity = patch.Quantity ?? v.Quantity,
                UnitPrice = patch.UnitPrice ?? v.UnitPrice,
                LineDiscount = patch.LineDiscount ?? v.LineDiscount,
                DeliveryPointId = patch.ClearDeliveryPoint ? null : patch.DeliveryPointId ?? v.DeliveryPointId,
            };
            if ((patch.UomId is not null || patch.UomCode is not null) && l.ProductId is { } pid)
            {
                var p = await ProductAsync(tenantId, ownerId, pid, ct);
                var uom = p?.Uoms.FirstOrDefault(u => patch.UomId is { } id ? u.UomId == id : string.Equals(u.Code, patch.UomCode, StringComparison.OrdinalIgnoreCase));
                if (uom is null) { skipped++; continue; }
                if (uom.UomId != v.UomId)
                    next = next with { UomId = uom.UomId, UomCode = uom.Code, WeightKg = uom.WeightKg, UnitPrice = patch.UnitPrice ?? uom.Price ?? v.UnitPrice };
            }
            else if (patch.UomId is not null || patch.UomCode is not null) { skipped++; continue; }
            if (patch.Lot is { Count: > 0 })
            {
                if (l.ProductId is not { } lotPid) { skipped++; continue; }
                var merged = new Dictionary<string, string?>(LotCriteria.Parse(v.LotCriteria).ToDictionary(x => x.Key, x => (string?)x.Value));
                foreach (var (k, val) in patch.Lot) merged[k] = val;
                var lot = await CheckLotAsync(tenantId, ownerId, lotPid, Clean(merged), ct);
                next = next with { LotCriteria = LotCriteria.ToJson(lot) };
            }
            if (next == v) continue;
            before.Add(v);
            after.Add(next);
        }
        await repo.SetValuesAsync(ownerId, draftId, after, userId, ct);
        var change = await ChangeAsync(repo, ownerId, draftId, after.Select(a => a.Id).ToArray(), ct);
        return new DraftEditResult(change, before, skipped);
    }

    // Undo of an edit: writes back values the server handed out, after checking units and points again.
    public async Task<DraftChange> RestoreValuesAsync(Guid tenantId, Guid ownerId, Guid draftId, IReadOnlyList<OrderDraftLineValues> values,
        Guid? userId, CancellationToken ct = default)
    {
        var repo = _repos.OrderDrafts(tenantId);
        var current = (await repo.GetLinesAsync(ownerId, draftId, values.Select(v => v.Id).ToArray(), ct)).ToDictionary(l => l.Id);
        var ok = new List<OrderDraftLineValues>();
        foreach (var v in values)
        {
            if (!current.TryGetValue(v.Id, out var l) || v.Quantity <= 0) continue;
            CheckMoney(v.UnitPrice, v.LineDiscount);
            await CheckPointAsync(tenantId, ownerId, v.DeliveryPointId, ct);
            var fixedValues = v;
            if (l.ProductId is { } pid)
            {
                var uom = (await ProductAsync(tenantId, ownerId, pid, ct))?.Uoms.FirstOrDefault(u => u.UomId == v.UomId);
                if (uom is null) continue;
                fixedValues = v with { UomCode = uom.Code, WeightKg = uom.WeightKg };
            }
            else fixedValues = v with { UomId = null, UomCode = l.UomCode, WeightKg = null };
            fixedValues = fixedValues with { LotCriteria = l.ProductId is null ? null : LotCriteria.ToJson(LotCriteria.Parse(v.LotCriteria)) };
            ok.Add(fixedValues);
        }
        await repo.SetValuesAsync(ownerId, draftId, ok, userId, ct);
        return await ChangeAsync(repo, ownerId, draftId, ok.Select(v => v.Id).ToArray(), ct);
    }

    public async Task<DraftChange> DuplicateAsync(Guid tenantId, Guid ownerId, Guid draftId, IReadOnlyCollection<long> ids, Guid? userId, CancellationToken ct = default)
    {
        var repo = _repos.OrderDrafts(tenantId);
        var totals = await repo.GetTotalsAsync(ownerId, draftId, ct);
        if (totals.Lines + ids.Count > MaxLines) throw new DraftInputException($"ออเดอร์หนึ่งใบมีได้ไม่เกิน {MaxLines:#,0} บรรทัด");
        var added = await repo.DuplicateAsync(ownerId, draftId, ids, userId, ct);
        return await ChangeAsync(repo, ownerId, draftId, added, ct);
    }

    public async Task<DraftChange> SetDeletedAsync(Guid tenantId, Guid ownerId, Guid draftId, IReadOnlyCollection<long> ids, bool deleted,
        Guid? userId, CancellationToken ct = default)
    {
        var repo = _repos.OrderDrafts(tenantId);
        if (deleted)
        {
            var set = ids.ToHashSet();
            var lines = await repo.GetLinesAsync(ownerId, draftId, ids, ct);
            if (lines.Any(l => l.LineKind == "Component" && !set.Contains(l.ParentLineId!.Value)))
                throw new DraftInputException("ลบชิ้นส่วนออกจากชุดเสมือนไม่ได้ ลบทั้งชุดที่บรรทัดหลัก (บรรทัดชุด)");
        }
        await repo.SetDeletedAsync(ownerId, draftId, ids, deleted, userId, ct);
        return await ChangeAsync(repo, ownerId, draftId, deleted ? Array.Empty<long>() : ids, ct);
    }

    public async Task<DraftChange> MoveAsync(Guid tenantId, Guid ownerId, Guid draftId, long lineId, long? beforeLineId, Guid? userId, CancellationToken ct = default)
    {
        var repo = _repos.OrderDrafts(tenantId);
        var all = await repo.GetLinesAsync(ownerId, draftId, null, ct);
        var me = all.FirstOrDefault(l => l.Id == lineId) ?? throw new DraftClosedException();
        if (me.LineKind == "Component") throw new DraftInputException("ย้ายชิ้นส่วนแยกจากชุดไม่ได้ ย้ายที่บรรทัดชุด");
        var before = beforeLineId is { } b ? all.FirstOrDefault(l => l.Id == b) : null;
        if (before?.LineKind == "Component") before = all.FirstOrDefault(l => l.Id == before.ParentLineId);
        if (before is not null && (before.Id == lineId || before.ParentLineId == lineId)) return await ChangeAsync(repo, ownerId, draftId, new[] { lineId }, ct);
        var group = new[] { me }.Concat(all.Where(l => l.ParentLineId == lineId)).ToList();
        foreach (var l in group)
            if (!await repo.MoveAsync(ownerId, draftId, l.Id, before?.Id, userId, ct)) throw new DraftClosedException();
        return await ChangeAsync(repo, ownerId, draftId, group.Select(l => l.Id).ToArray(), ct);
    }

    private static async Task<DraftChange> ChangeAsync(IOrderDraftRepository repo, Guid ownerId, Guid draftId, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var rows = ids.Count == 0 ? Array.Empty<OrderDraftLineRow>() : await repo.GetLinesAsync(ownerId, draftId, ids, ct, withKitParts: true);   // a kit's parts follow it
        return new DraftChange(rows, await repo.GetTotalsAsync(ownerId, draftId, ct));
    }

    // Insert above a kit component = insert above its kit, so a group is never split.
    private static async Task<long?> GroupStartAsync(IOrderDraftRepository repo, Guid ownerId, Guid draftId, long? beforeLineId, CancellationToken ct)
    {
        if (beforeLineId is not { } b) return null;
        var l = (await repo.GetLinesAsync(ownerId, draftId, new[] { b }, ct)).FirstOrDefault();
        return l?.LineKind == "Component" ? l.ParentLineId : beforeLineId;
    }

    // Component lines of a virtual kit for kitQtyBase kits (kit quantity in the kit's base unit). Each component
    // is ordered in its own base unit; PriceShare splits the kit price (ByCost / ByPrice / Equal / Manual, gifts 0).
    private async Task<IReadOnlyList<NewKitComponentLine>> ExplodeAsync(Guid tenantId, Guid ownerId, KitBom bom, decimal kitQtyBase, CancellationToken ct)
    {
        var shares = PriceShares(bom);
        var parts = new List<NewKitComponentLine>(bom.Lines.Count);
        for (var i = 0; i < bom.Lines.Count; i++)
        {
            var c = bom.Lines[i];
            var cp = await ProductAsync(tenantId, ownerId, c.ComponentProductId, ct) ?? throw new DraftInputException("ชิ้นส่วนของชุดนี้ใช้งานไม่ได้ ตรวจ BOM ที่หน้า SKU");
            var baseUom = cp.Uoms.FirstOrDefault(u => u.IsBase) ?? cp.Uoms[0];
            parts.Add(new NewKitComponentLine(
                new NewOrderDraftLine(c.ComponentProductId, cp.Code, cp.Name, baseUom.UomId, baseUom.Code, kitQtyBase * c.QtyBase, 0, 0, baseUom.WeightKg, null),
                c.QtyBase, shares[i]));
        }
        return parts;
    }

    public static decimal[] PriceShares(KitBom bom)
    {
        var w = bom.Lines.Select(l => l.IsGift ? 0m : bom.PriceSplit switch
        {
            "Manual" => l.PricePct ?? 0m,
            "Equal" => 1m,
            "ByPrice" => (l.SellPrice ?? 0m) * l.QtyBase,
            _ => (l.CostPrice ?? 0m) * l.QtyBase,
        }).ToArray();
        var paid = Enumerable.Range(0, w.Length).Where(i => !bom.Lines[i].IsGift).ToList();
        var tot = w.Sum();
        var r = new decimal[w.Length];
        if (paid.Count == 0) return r;
        foreach (var i in paid) r[i] = Math.Round(tot > 0 ? w[i] / tot * 100m : 100m / paid.Count, 4);
        r[paid[^1]] = 100m - paid.Take(paid.Count - 1).Sum(i => r[i]);   // rounding remainder: always adds up to 100
        return r;
    }

    private static OrderDraftLineValues Values(OrderDraftLineRow l) =>
        new(l.Id, l.UomId, l.UomCode, l.Quantity, l.UnitPrice, l.LineDiscount, l.WeightKg, l.DeliveryPointId, l.LotCriteria);

    private static IReadOnlyDictionary<string, string> Clean(IReadOnlyDictionary<string, string?>? lot)
    {
        try { return LotCriteria.Clean(lot); }
        catch (ArgumentException e) { throw new DraftInputException(e.Message); }
    }

    // Lot match values on an order line: format checks per the product's lot template (OutboundMode
    // Optional / Required). Required is checked on confirm, so a line can be keyed in any order.
    private async Task<IReadOnlyDictionary<string, string>> CheckLotAsync(Guid tenantId, Guid ownerId, Guid productId,
        IReadOnlyDictionary<string, string> lot, CancellationToken ct)
    {
        if (lot.Count == 0) return lot;
        if (_lotRules is null) throw new DraftInputException("ระบบนี้ยังระบุ Lot ตอนสั่งไม่ได้");
        var fields = await LotFieldsAsync(tenantId, ownerId, productId, ct);
        var problems = LotAttributeRulesService.ValidateCriteria(fields, lot, checkRequired: false);
        if (problems.Count > 0) throw new DraftInputException(problems[0].Message);
        return lot;
    }

    private async Task<IReadOnlyList<WMS.DAL.Repositories.Master.LotAttributeFieldRow>> LotFieldsAsync(
        Guid tenantId, Guid ownerId, Guid productId, CancellationToken ct)
    {
        if (_lotRules is null) return Array.Empty<WMS.DAL.Repositories.Master.LotAttributeFieldRow>();
        var key = $"oms:draft-lot:{tenantId:N}:{ownerId:N}:{productId:N}";
        if (_cache.TryGetValue(key, out IReadOnlyList<WMS.DAL.Repositories.Master.LotAttributeFieldRow>? hit) && hit is not null) return hit;
        var fields = await _lotRules.GetFieldsAsync(tenantId, ownerId, productId, ct);
        _cache.Set(key, fields, ProductTtl);
        return fields;
    }

    private static void CheckMoney(decimal? price, decimal discount)
    {
        if (price is < 0) throw new DraftInputException("ราคาต้องไม่ติดลบ");
        if (discount < 0) throw new DraftInputException("ส่วนลดต้องไม่ติดลบ");
    }

    private async Task CheckPointAsync(Guid tenantId, Guid ownerId, Guid? pointId, CancellationToken ct)
    {
        if (pointId is not { } id) return;
        var p = await _repos.OrderDrafts(tenantId).GetDeliveryPointAsync(ownerId, id, ct);
        if (p is null || !p.IsActive) throw new DraftInputException("ไม่พบจุดส่งนี้ หรือปิดใช้งานแล้ว");
    }

    private sealed record DraftProduct(string Code, string Name, IReadOnlyList<ProductUomOption> Uoms);

    private async Task<DraftProduct?> ProductAsync(Guid tenantId, Guid ownerId, Guid productId, CancellationToken ct)
    {
        var key = $"oms:draft-product:{tenantId:N}:{ownerId:N}:{productId:N}";
        if (_cache.TryGetValue(key, out DraftProduct? hit)) return hit;
        var uoms = await _repos.Catalog(tenantId).GetProductUomsAsync(ownerId, productId, ct);
        DraftProduct? p = null;
        if (uoms.Count > 0)
        {
            var info = await _repos.OrderDrafts(tenantId).GetProductInfoAsync(productId, ct);
            if (info is not null) p = new DraftProduct(info.Code, info.Name, uoms);
        }
        _cache.Set(key, p, ProductTtl);
        return p;
    }

    // ── Confirm ─────────────────────────────────────────────────────────

    // header carries the form (address, payment...) with no lines. Checks every order first and creates
    // nothing when any has an error. Each created group's lines are taken out of the draft at once, so
    // a retry after a failure half-way never creates an order twice.
    public async Task<DraftSubmitResult> SubmitAsync(Guid tenantId, Guid ownerId, Guid draftId, OffPlatformOrderRequest header,
        Guid? userId, CancellationToken ct = default)
    {
        var repo = _repos.OrderDrafts(tenantId);
        var draft = await repo.GetDraftAsync(ownerId, draftId, ct);
        if (draft is null || draft.Status != "Open") throw new DraftClosedException();
        var lines = await repo.GetLinesAsync(ownerId, draftId, null, ct);
        if (lines.Count == 0)
            return DraftSubmitResult.Fail(new[] { new DraftProblem("Lines", "เพิ่มสินค้าอย่างน้อย 1 รายการ", null, null) });

        var points = (await repo.GetDeliveryPointsAsync(ownerId, false, ct)).ToDictionary(p => p.Id);
        var groups = lines.GroupBy(l => l.DeliveryPointId).OrderBy(g => g.Key is null ? 0 : 1).ThenBy(g => g.Min(l => l.LineNo)).ToList();
        var requests = new List<(IReadOnlyList<OrderDraftLineRow> Lines, OffPlatformOrderRequest Request, DeliveryPointRow? Point)>();
        foreach (var g in groups)
        {
            DeliveryPointRow? point = null;
            if (g.Key is { } pid && (!points.TryGetValue(pid, out point) || !point.IsActive))
                return DraftSubmitResult.Fail(g.Select(l => new DraftProblem("DeliveryPointId", "จุดส่งนี้ถูกปิดใช้งาน เลือกจุดส่งใหม่", l.Id, l.LineNo)).ToList());
            var groupLines = g.OrderBy(l => l.LineNo).ThenBy(l => l.SubNo ?? 0).ToList();
            requests.Add((groupLines, ToRequest(header, groupLines, point), point));
        }

        // Lot match values: Required fields of each product's template (OutboundMode) must be given.
        var lotProblems = new List<DraftProblem>();
        foreach (var l in lines.Where(l => l.ProductId is not null && l.LineKind != "Kit").OrderBy(l => l.LineNo).ThenBy(l => l.SubNo ?? 0))
        {
            var fields = await LotFieldsAsync(tenantId, ownerId, l.ProductId!.Value, ct);
            foreach (var (key, message) in LotAttributeRulesService.ValidateCriteria(fields, LotCriteria.Parse(l.LotCriteria), checkRequired: true))
                lotProblems.Add(new DraftProblem("lot:" + key, message, l.Id, l.LineNo));
        }
        if (lotProblems.Count > 0) return DraftSubmitResult.Fail(lotProblems);

        var resolver = new OffPlatformOrderResolver(_repos.Catalog(tenantId), _repos.Geo(tenantId), _repos.SkuMappings(tenantId));
        var problems = new List<DraftProblem>();
        foreach (var (groupLines, request, point) in requests)
        {
            var res = await resolver.ResolveAsync(request, strictAddress: true, ct);
            foreach (var p in res.Problems.Where(p => !p.IsWarning))
                problems.Add(MapProblem(p, groupLines, point));
        }
        if (problems.Count > 0) return DraftSubmitResult.Fail(problems);

        var created = Results(draft.ResultJson);
        foreach (var (groupLines, request, point) in requests)
        {
            var r = await _orders.CreateManualAsync(tenantId, request, userId, ct);
            if (!r.Ok)
            {
                // Something changed between the check and the create (e.g. a product was closed).
                problems.AddRange(r.Problems.Where(p => !p.IsWarning).Select(p => MapProblem(p, groupLines, point)));
                await repo.AppendResultAsync(ownerId, draftId, JsonSerializer.Serialize(created), userId, ct);
                return DraftSubmitResult.Fail(problems, created);
            }
            created.Add(new DraftCreatedOrder(r.OrderId!.Value, r.OrderNumber!, point?.Name, groupLines.Count));
            await repo.SetDeletedAsync(ownerId, draftId, groupLines.Select(l => l.Id).ToArray(), true, userId, ct);
            await repo.AppendResultAsync(ownerId, draftId, JsonSerializer.Serialize(created), userId, ct);
        }
        await repo.SetStatusAsync(ownerId, draftId, "Open", "Submitted", JsonSerializer.Serialize(created), userId, ct);
        return new DraftSubmitResult(true, created, Array.Empty<DraftProblem>());
    }

    private static List<DraftCreatedOrder> Results(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return JsonSerializer.Deserialize<List<DraftCreatedOrder>>(json) ?? new(); }
        catch (JsonException) { return new(); }
    }

    private static DraftProblem MapProblem(OrderProblem p, IReadOnlyList<OrderDraftLineRow> lines, DeliveryPointRow? point)
    {
        if (p.LineIndex is { } i && i >= 0 && i < lines.Count)
            return new DraftProblem(p.Field, p.Message, lines[i].Id, lines[i].LineNo);
        // Address problems of a delivery-point order belong to the point, not the form.
        if (point is not null && p.Field is "RecipientName" or "RecipientPhone" or "PostalCode" or "SubDistrictId" or "AddressLine")
            return new DraftProblem("DeliveryPointId", $"จุดส่ง {point.Region} · {point.Name}: {p.Message} (แก้ที่หน้าจุดส่ง)", null, null);
        return new DraftProblem(p.Field, p.Message, null, null);
    }

    public static OffPlatformOrderRequest ToRequest(OffPlatformOrderRequest header, IReadOnlyList<OrderDraftLineRow> lines, DeliveryPointRow? point)
    {
        var r = new OffPlatformOrderRequest
        {
            OwnerId = header.OwnerId, ReferenceNo = header.ReferenceNo, OrderedAt = header.OrderedAt, ShipByDeadline = header.ShipByDeadline,
            RecipientName = header.RecipientName, RecipientPhone = header.RecipientPhone, PostalCode = header.PostalCode,
            SubDistrictId = header.SubDistrictId, AddressLine = header.AddressLine, DeliveryMethod = header.DeliveryMethod,
            PaymentMethod = header.PaymentMethod, ShippingFee = header.ShippingFee, OrderDiscount = header.OrderDiscount, Note = header.Note,
            Lines = lines.Select(l => new OffPlatformOrderLineRequest
            {
                ProductId = l.ProductId, ProductCode = l.ProductCode, UomId = l.UomId,
                UomCode = null,
                Quantity = l.Quantity, UnitPrice = l.UnitPrice, LineDiscount = l.LineDiscount,
                LotCriteria = l.LotCriteria,
                LineKind = l.LineKind, BomId = l.BomId, QtyPerKit = l.QtyPerKit, PriceShare = l.PriceShare,
                ParentIndex = l.ParentLineId is { } pid ? IndexOf(lines, pid) : null,
            }).ToList(),
        };
        if (point is not null)
        {
            r.RecipientName = point.RecipientName;
            r.RecipientPhone = string.IsNullOrWhiteSpace(point.RecipientPhone) ? header.RecipientPhone : point.RecipientPhone;   // blank = the order's phone
            r.PostalCode = point.PostalCode;
            r.SubDistrictId = point.SubDistrictId;
            r.AddressLine = point.AddressLine;
            var drop = $"จุดส่ง: {point.Region} · {point.Name}";
            r.Note = string.IsNullOrWhiteSpace(header.Note) ? drop : $"{drop} · {header.Note}";
        }
        return r;
    }

    private static int? IndexOf(IReadOnlyList<OrderDraftLineRow> lines, long id)
    {
        for (var i = 0; i < lines.Count; i++) if (lines[i].Id == id) return i;
        return null;
    }

    // ── Delivery points ─────────────────────────────────────────────────

    public async Task<Guid> SaveDeliveryPointAsync(Guid tenantId, Guid ownerId, DeliveryPointInput input, Guid? userId, CancellationToken ct = default)
    {
        var region = (input.Region ?? "").Trim();
        var name = (input.Name ?? "").Trim();
        var recipient = (input.RecipientName ?? "").Trim();
        var postal = new string((input.PostalCode ?? "").Where(char.IsDigit).ToArray());
        var address = (input.AddressLine ?? "").Trim();
        if (region.Length is 0 or > 60) throw new DraftInputException("ใส่ภาค (ไม่เกิน 60 ตัวอักษร)");
        if (name.Length is 0 or > 200) throw new DraftInputException("ใส่ชื่อสาขา");
        if (recipient.Length is 0 or > 200) throw new DraftInputException("ใส่ชื่อผู้รับ");
        if (postal.Length != 5) throw new DraftInputException("รหัสไปรษณีย์ต้องมี 5 หลัก");
        if (address.Length is 0 or > 500) throw new DraftInputException("ใส่ที่อยู่");
        if (input.SubDistrictId is { } sub)
        {
            if (await _repos.Geo(tenantId).GetBySubDistrictAsync(postal, sub, ct) is null) throw new DraftInputException("ตำบลไม่ตรงกับรหัสไปรษณีย์");
        }
        var phone = string.IsNullOrWhiteSpace(input.RecipientPhone) ? null : input.RecipientPhone.Trim();
        if (phone is { Length: > 20 }) throw new DraftInputException("เบอร์โทรยาวเกินไป");
        var code = string.IsNullOrWhiteSpace(input.Code) ? null : input.Code.Trim().ToUpperInvariant();
        if (code is { Length: > 30 }) throw new DraftInputException("รหัสยาวเกินไป");

        return await _repos.OrderDrafts(tenantId).SaveDeliveryPointAsync(ownerId,
                   input with { Region = region, Name = name, RecipientName = recipient, PostalCode = postal, AddressLine = address, RecipientPhone = phone, Code = code },
                   userId, ct)
               ?? throw new DraftInputException("มีจุดส่งชื่อนี้ในภาคนี้แล้ว หรือมีคนแก้ไปก่อน กรุณาโหลดใหม่");
    }
}
