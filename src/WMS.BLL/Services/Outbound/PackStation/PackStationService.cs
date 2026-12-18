using WMS.BLL.Services.Inventory;
using WMS.DAL.Repositories.Inventory.Serials;
using WMS.DAL.Repositories.Master;
using WMS.DAL.Repositories.Outbound.PackStation;

namespace WMS.BLL.Services.Outbound.PackStation;

// Scan-to-pack: one scan box drives everything. Resolution order for a scan while an order is open:
//   pending serial -> item (owner barcode / owner SKU / product barcode / product code) -> serial (owner-scoped)
//   -> box barcode -> carton label -> another order. Item scans are the hot path, so they are tried first.
// Every scan, accepted or rejected, lands in outbound.PackScanEvents.
public sealed partial class PackStationService : IPackStationService
{
    private const int LogSize = 12;
    private readonly IPackStationRepositoryFactory _repos;
    private readonly IPackTaskService _packTasks;
    private readonly ISerialScanService? _serials;
    private readonly ISerialScanRepositoryFactory? _serialRepo;

    public PackStationService(IPackStationRepositoryFactory repos, IPackTaskService packTasks,
        ISerialScanService? serials = null, ISerialScanRepositoryFactory? serialRepo = null)
    {
        _repos = repos;
        _packTasks = packTasks;
        _serials = serials;
        _serialRepo = serialRepo;
    }

    // Serial rule for packing this product: null = no serial scan at pack. Rules come from master.InventoryPolicies
    // (SKU > Storer > default); without the serial service (tests) the old TrackingMethod flag still applies.
    private async Task<SerialPolicy?> PackSerialPolicyAsync(Guid tenantId, Guid ownerId, Guid productId, string? trackingMethod, CancellationToken ct)
    {
        if (_serials is null) return trackingMethod == "LotAndSerial" ? SerialPolicy.None with { Outbound = "Pack" } : null;
        var p = (await _serials.PoliciesAsync(tenantId, ownerId, new[] { productId }, ct))[productId];
        return p.PackScan ? p : null;
    }

    public async Task<PackScreenState> LoadAsync(PackContext ctx, Guid packTaskId, Guid? viewCartonId, PackFeedback? feedback = null, CancellationToken ct = default)
    {
        using var repo = _repos.For(ctx.TenantId);
        return await StateAsync(repo, packTaskId, viewCartonId, feedback ?? new PackFeedback(true, "idle", ""), ct);
    }

    internal static async Task<PackScreenState> StateAsync(IPackStationRepository repo, Guid packTaskId, Guid? viewCartonId, PackFeedback feedback, CancellationToken ct)
    {
        var order = await repo.GetOrderHeaderAsync(packTaskId, ct);
        if (order is null) return new PackScreenState { Feedback = feedback };
        var lines = await repo.GetLinesAsync(packTaskId, ct);
        CartonRow? carton = null;
        if (viewCartonId is { } vc)
        {
            carton = await repo.GetCartonAsync(vc, ct);
            if (carton?.PackTaskId != packTaskId || carton.Status == "Voided") carton = null;
        }
        carton ??= await repo.GetOpenCartonAsync(packTaskId, ct)
                   ?? (await repo.GetCartonsAsync(packTaskId, null, 1, null, ct)).FirstOrDefault();
        var items = carton is null ? Array.Empty<CartonItemRow>() : await repo.GetCartonItemsAsync(carton.Id, ct);
        var totals = await repo.GetCartonTotalsAsync(packTaskId, ct);
        return new PackScreenState
        {
            Order = order,
            Lines = lines,
            Carton = carton,
            Items = items,
            CartonCount = totals.Count,
            OpenCartonCount = totals.OpenCount,
            PackedPieces = lines.Sum(l => l.PackedSoFar),
            TotalPieces = lines.Sum(l => l.PickedQuantity),
            Log = await repo.GetScanLogAsync(packTaskId, LogSize, ct),
            Boxes = await repo.GetBoxesForOwnerAsync(order.OwnerId, allowedOnly: true, ct),
            Settings = await repo.GetSettingsAsync(order.OwnerId, ct),
            Feedback = feedback,
        };
    }

    public async Task<PackScreenState> ScanAsync(PackContext ctx, Guid? packTaskId, Guid? viewCartonId, string raw, Guid? serialForProductId, CancellationToken ct = default)
    {
        using var repo = _repos.For(ctx.TenantId);
        var scan = ParsedScan.Parse(raw);
        if (scan.Value.Length == 0)
            return await Reject(repo, ctx, packTaskId, viewCartonId, "ScanItem", raw, "สแกนว่าง", ct);

        PackOrderHeader? order = packTaskId is { } id ? await repo.GetOrderHeaderAsync(id, ct) : null;
        if (order is null || order.Status != "Pending")
            return await ScanOrderAsync(repo, ctx, scan.Value, ct);

        var lines = await repo.GetLinesAsync(order.PackTaskId, ct);
        var owners = lines.Select(l => l.OwnerId).Distinct().ToList();

        // 1) the next scan after "needs serial" is that product's serial
        if (serialForProductId is { } pid && lines.Any(l => l.ProductId == pid))
            return await PackSerialAsync(repo, ctx, order, lines, scan, pid, ct);

        // 2) item
        foreach (var owner in owners)
        {
            var product = await repo.ResolveProductAsync(owner, scan.Value, ct);
            if (product is null) continue;
            if (!lines.Any(l => l.ProductId == product.ProductId && l.OwnerId == owner)) continue;
            if (await PackSerialPolicyAsync(ctx.TenantId, owner, product.ProductId, product.TrackingMethod, ct) is not null)
                return await StateAsync(repo, order.PackTaskId, viewCartonId,
                    new PackFeedback(true, "needSerial", $"{product.ProductCode} ต้องสแกน Serial ต่อ", product.ProductId, product.ProductCode), ct);
            return await PackItemAsync(repo, ctx, order, lines, scan, product.ProductId, product.ProductCode, null, ct);
        }

        // 3) serial typed alone (owner-scoped)
        foreach (var owner in owners)
        {
            var serial = await repo.FindSerialAsync(owner, scan.Value, null, ct);
            if (serial is not null && lines.Any(l => l.ProductId == serial.ProductId))
                return await PackSerialAsync(repo, ctx, order, lines, scan, serial.ProductId, ct);
        }

        // 4) box barcode -> open a carton with it / change the empty open carton's box
        var box = await repo.FindBoxByBarcodeAsync(order.OwnerId, scan.Value, ct);
        if (box is not null)
        {
            var open = await repo.GetOpenCartonAsync(order.PackTaskId, ct);
            if (open is null) return await OpenCartonCoreAsync(repo, ctx, order, box.Id, ct);
            if (open.Pieces == 0) return await ChangeBoxCoreAsync(repo, ctx, order, open, box.Id, ct);
            return await Reject(repo, ctx, order.PackTaskId, viewCartonId, "ChangeBox", raw, "กล่องที่เปิดมีสินค้าแล้ว เปลี่ยนกล่องด้วย F2", ct);
        }

        // 5) carton label -> show that carton
        var carton = await repo.FindCartonByNumberAsync(scan.Value, ct);
        if (carton is not null && carton.PackTaskId == order.PackTaskId)
            return await StateAsync(repo, order.PackTaskId, carton.Id,
                new PackFeedback(true, "cartonView", $"กล่อง #{carton.Seq} · {carton.CartonNumber}"), ct);

        // 6) another order while this one is open
        var other = await repo.FindPackTaskByScanAsync(scan.Value, ctx.WarehouseId, ct);
        if (other is not null && other.PackTaskId != order.PackTaskId)
            return await Reject(repo, ctx, order.PackTaskId, viewCartonId, "ScanOrder", raw,
                $"ออเดอร์ {order.SoNumber} ยังไม่ปิด · ปิดออเดอร์ (F10) หรือพักก่อน", ct);

        // Product of another owner / not on the order: say which, never pack it.
        foreach (var owner in owners)
            if (await repo.FindSerialAsync(owner, scan.Value, null, ct) is { } s)
                return await Reject(repo, ctx, order.PackTaskId, viewCartonId, "ScanItem", raw, $"Serial นี้เป็นของ {s.ProductCode} ซึ่งไม่อยู่ในออเดอร์นี้", ct);
        var anyProduct = await repo.ResolveProductAsync(Guid.Empty, scan.Value, ct);
        var reason = anyProduct is null ? "ไม่รู้จักบาร์โค้ดนี้" : $"{anyProduct.ProductCode} ไม่อยู่ในออเดอร์นี้ (หรือเป็นสินค้าของเจ้าของอื่น)";
        return await Reject(repo, ctx, order.PackTaskId, viewCartonId, "ScanItem", raw, reason, ct);
    }

    private async Task<PackScreenState> ScanOrderAsync(IPackStationRepository repo, PackContext ctx, string value, CancellationToken ct)
    {
        var task = await repo.FindPackTaskByScanAsync(value, ctx.WarehouseId, ct);
        if (task is null || task.Status == "Cancelled")
        {
            var so = await repo.FindSalesOrderByScanAsync(value, ctx.WarehouseId, ct);
            if (so is null)
                return await Reject(repo, ctx, null, null, "ScanOrder", value, "ไม่พบออเดอร์นี้ในคลังที่เลือก", ct);
            if (so.Status is not ("Picked" or "PartiallyPicked"))
                return await Reject(repo, ctx, null, null, "ScanOrder", value, $"ออเดอร์ {so.SoNumber} ยังแพ็กไม่ได้ (สถานะ {so.Status})", ct);
            if (ctx.UserId is not { } uid)
                return await Reject(repo, ctx, null, null, "ScanOrder", value, "ต้องเข้าสู่ระบบก่อน", ct);
            var gen = await _packTasks.GenerateAsync(ctx.TenantId, so.SalesOrderId, uid, ct);
            task = new PackTaskRef { PackTaskId = gen.PackTaskId, PackNumber = gen.PackNumber, Status = "Pending", SalesOrderId = so.SalesOrderId, SoNumber = so.SoNumber };
        }
        await Audit(repo, ctx, task.PackTaskId, null, null, "ScanOrder", value, null, null, "Ok", null, ct);
        var msg = task.Status == "Packed" ? $"ออเดอร์ {task.SoNumber} แพ็กเสร็จแล้ว (ดูอย่างเดียว)" : $"เปิดออเดอร์ {task.SoNumber}";
        return await StateAsync(repo, task.PackTaskId, null, new PackFeedback(true, "order", msg), ct);
    }

    private async Task<PackScreenState> PackItemAsync(IPackStationRepository repo, PackContext ctx, PackOrderHeader order,
        IReadOnlyList<PackLineRow> lines, ParsedScan scan, Guid productId, string productCode, SerialRow? serial, CancellationToken ct)
    {
        var open = await repo.GetOpenCartonAsync(order.PackTaskId, ct);
        if (open is null)
            return await StateAsync(repo, order.PackTaskId, null,
                new PackFeedback(false, "needCarton", "ยังไม่มีกล่องเปิด · เลือกกล่องก่อน (F8 หรือสแกนบาร์โค้ดกล่อง)", productId, productCode, scan.Quantity), ct);

        var mine = lines.Where(l => l.ProductId == productId).ToList();
        if (scan.Remove)
        {
            var inCarton = (await repo.GetCartonItemsAsync(open.Id, ct)).FirstOrDefault(i => i.ProductId == productId);
            if (inCarton is null)
                return await Reject(repo, ctx, order.PackTaskId, open.Id, "RemoveItem", scan.Value, $"{productCode} ไม่อยู่ในกล่องที่เปิด", ct);
            var line = mine.First(l => l.Id == inCarton.PackTaskLineId);
            var qty = Math.Min(scan.Quantity, inCarton.Quantity);
            await repo.BeginAsync(ct);
            await repo.AddToCartonAsync(open.Id, line, -qty, ctx.UserId, ct);
            await Audit(repo, ctx, order.PackTaskId, open.Id, order.OwnerId, "RemoveItem", scan.Value, productId, qty, "Ok", null, ct);
            await repo.CommitAsync();
            return await StateAsync(repo, order.PackTaskId, open.Id,
                new PackFeedback(true, "removed", $"เอาออก {productCode} × {qty:0.##}", productId, productCode, qty), ct);
        }

        var target = mine.FirstOrDefault(l => l.Remaining >= scan.Quantity);
        if (target is null)
        {
            var left = mine.Sum(l => l.Remaining);
            var why = left <= 0 ? $"{productCode} แพ็กครบแล้ว" : $"{productCode} เหลือแพ็กได้อีก {left:0.##} เท่านั้น";
            return await Reject(repo, ctx, order.PackTaskId, open.Id, "ScanItem", scan.Value, why, ct);
        }

        try
        {
            await repo.BeginAsync(ct);
            var cartonLineId = await repo.AddToCartonAsync(open.Id, target, scan.Quantity, ctx.UserId, ct);
            if (serial is not null)
            {
                await repo.AddCartonLineSerialAsync(cartonLineId, serial.Id, serial.CycleNo, ct);
                await repo.SetSerialStateAsync(serial.Id, "Packed", serial.CycleNo, open.Id, ctx.UserId, ct);
                await repo.AddSerialMovementAsync(serial.Id, serial.CycleNo, "Pack", serial.Status, "Packed", "Carton", open.Id,
                    open.CartonNumber, ctx.UserId, ctx.DeviceId, null, ct);
            }
            await Audit(repo, ctx, order.PackTaskId, open.Id, order.OwnerId, "ScanItem", scan.Value, productId, scan.Quantity, "Ok", null, ct);
            await repo.CommitAsync();
        }
        catch (Exception ex) when (ex.Message.Contains("More than picked"))
        {
            repo.Rollback();
            return await Reject(repo, ctx, order.PackTaskId, open.Id, "ScanItem", scan.Value, $"{productCode} เกินจำนวนที่หยิบ", ct);
        }
        var text = serial is null ? $"{productCode} × {scan.Quantity:0.##}" : $"{productCode} · SN {serial.SerialNo}";
        return await StateAsync(repo, order.PackTaskId, open.Id, new PackFeedback(true, "ok", text, productId, productCode, scan.Quantity, serial), ct);
    }

    private async Task<PackScreenState> PackSerialAsync(IPackStationRepository repo, PackContext ctx, PackOrderHeader order,
        IReadOnlyList<PackLineRow> lines, ParsedScan scan, Guid productId, CancellationToken ct)
    {
        var line = lines.First(l => l.ProductId == productId);
        var pol = await PackSerialPolicyAsync(ctx.TenantId, line.OwnerId, productId, line.TrackingMethod, ct) ?? SerialPolicy.None;
        var sn = scan.Value;
        if (!scan.Remove)
        {
            var (clean, err) = pol.Clean(sn);
            if (clean is null) return await Reject(repo, ctx, order.PackTaskId, null, "ScanItem", scan.Value, err!, ct);
            sn = clean;
        }
        var serial = await repo.FindSerialAsync(line.OwnerId, sn, productId, ct);

        if (scan.Remove)
        {
            if (serial?.CurrentCartonId is not { } cid || serial.Status != "Packed")
                return await Reject(repo, ctx, order.PackTaskId, null, "RemoveItem", scan.Value, "Serial นี้ไม่ได้อยู่ในกล่อง", ct);
            return await RemoveSerialCoreAsync(repo, ctx, order, cid, serial, ct);
        }

        // Scanned at pick too (PickPack): only serials picked for this order may go in its cartons.
        var picked = false;
        if (pol.PickScan && _serialRepo is not null)
        {
            picked = serial is not null && await _serialRepo.For(ctx.TenantId).IsPickedForOrderAsync(order.SalesOrderId, serial.Id, ct);
            if (!picked && serial?.Status != "Packed")
                return await Reject(repo, ctx, order.PackTaskId, null, "ScanItem", sn, $"Serial {sn} ไม่ได้ถูกยิงตอนหยิบให้ออเดอร์ {order.SoNumber}", ct);
        }

        string? warn = null;
        if (serial is null)
        {
            if (pol.Check == "Strict" && !pol.LegacyExempt)
                return await Reject(repo, ctx, order.PackTaskId, null, "ScanItem", sn, $"ไม่พบ Serial {sn} ในของที่รับเข้า", ct);
            if (pol.Check != "None") warn = pol.Check == "Strict" ? "ของเดิมก่อนเปิด Serial · ลงทะเบียนให้แล้ว" : "ไม่เคยรับเข้า · ลงทะเบียนให้แล้ว";
            // first time we see this serial: register it for the order's owner + product (cycle 1)
            await repo.BeginAsync(ct);
            var sid = await repo.CreateSerialAsync(line.OwnerId, productId, sn, "InStock", ctx.UserId, ct);
            await repo.CommitAsync();
            serial = new SerialRow { Id = sid, OwnerId = line.OwnerId, ProductId = productId, ProductCode = line.ProductCode, SerialNo = sn, Status = "InStock", CycleNo = 1 };
        }
        switch (serial.Status)
        {
            case "InStock" or "Allocated": break;
            case "Picked" when picked: break;
            case "Picked":
                return await Reject(repo, ctx, order.PackTaskId, null, "ScanItem", sn, $"Serial {serial.SerialNo} ถูกหยิบไว้ให้ออเดอร์อื่น", ct);
            case "Packed":
                return await Reject(repo, ctx, order.PackTaskId, null, "ScanItem", scan.Value,
                    $"Serial {serial.SerialNo} อยู่ในกล่อง {serial.CurrentCartonNumber} แล้ว (ซ้ำ)", ct);
            case "Shipped":
                await Audit(repo, ctx, order.PackTaskId, null, order.OwnerId, "ScanItem", scan.Value, productId, 1, "Rejected", "Serial ส่งออกไปแล้ว รอปลดล็อก", ct);
                return await StateAsync(repo, order.PackTaskId, null,
                    new PackFeedback(false, "serialShipped", $"Serial {serial.SerialNo} เคยส่งออกไปแล้ว (รอบที่ {serial.CycleNo}) · ต้องปลดล็อกก่อนใช้ซ้ำ",
                        productId, serial.ProductCode, 1, serial), ct);
            default:
                return await Reject(repo, ctx, order.PackTaskId, null, "ScanItem", scan.Value,
                    $"Serial {serial.SerialNo} สถานะ {serial.Status} แพ็กไม่ได้", ct);
        }
        var res = await PackItemAsync(repo, ctx, order, lines, scan with { Quantity = 1, Value = sn }, productId, line.ProductCode, serial, ct);
        if (res.Feedback is { Ok: true, Kind: "ok" } fb)
        {
            if (picked) await _serialRepo!.For(ctx.TenantId).MarkPickPackedAsync(serial.Id, ct);
            if (warn is not null) res.Feedback = fb with { Message = fb.Message + " · " + warn };
        }
        return res;
    }

    private async Task<PackScreenState> Reject(IPackStationRepository repo, PackContext ctx, Guid? packTaskId, Guid? cartonId,
        string action, string raw, string reason, CancellationToken ct)
    {
        await Audit(repo, ctx, packTaskId, cartonId, null, action, raw, null, null, "Rejected", reason, ct);
        var fb = PackFeedback.Error(reason);
        return packTaskId is { } id ? await StateAsync(repo, id, cartonId, fb, ct) : new PackScreenState { Feedback = fb };
    }

    private static Task Audit(IPackStationRepository repo, PackContext ctx, Guid? packTaskId, Guid? cartonId, Guid? ownerId,
        string action, string? raw, Guid? productId, decimal? qty, string result, string? reason, CancellationToken ct) =>
        repo.AppendScanEventAsync(new ScanEventEntry(packTaskId, cartonId, ctx.SessionId, ownerId, action, raw, productId, qty,
            result, reason, ctx.UserId, ctx.DeviceId, null), ct);
}
