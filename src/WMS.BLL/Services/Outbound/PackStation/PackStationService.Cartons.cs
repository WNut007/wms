using System.Text.Json;
using WMS.DAL.Repositories.Outbound.PackStation;

namespace WMS.BLL.Services.Outbound.PackStation;

public sealed partial class PackStationService
{
    public async Task<PackScreenState> OpenCartonAsync(PackContext ctx, Guid packTaskId, Guid? boxTypeId, CancellationToken ct = default)
    {
        using var repo = _repos.For(ctx.TenantId);
        var order = await repo.GetOrderHeaderAsync(packTaskId, ct);
        if (order is null || order.Status != "Pending")
            return new PackScreenState { Feedback = PackFeedback.Error("ออเดอร์นี้ไม่ได้รอแพ็ก") };
        return await OpenCartonCoreAsync(repo, ctx, order, boxTypeId, ct);
    }

    private async Task<PackScreenState> OpenCartonCoreAsync(IPackStationRepository repo, PackContext ctx, PackOrderHeader order, Guid? boxTypeId, CancellationToken ct)
    {
        var open = await repo.GetOpenCartonAsync(order.PackTaskId, ct);
        if (open is not null)
        {
            if (open.Pieces > 0)
                return await StateAsync(repo, order.PackTaskId, open.Id,
                    PackFeedback.Error($"กล่อง #{open.Seq} ยังเปิดอยู่ · ปิดกล่องก่อน (F9)"), ct);
            if (boxTypeId is { } b && b != open.BoxTypeId) return await ChangeBoxCoreAsync(repo, ctx, order, open, b, ct);
            return await StateAsync(repo, order.PackTaskId, open.Id, new PackFeedback(true, "ok", $"กล่อง #{open.Seq} เปิดอยู่แล้ว"), ct);
        }
        if ((await repo.GetLinesAsync(order.PackTaskId, ct)).All(l => l.Remaining <= 0))
            return await StateAsync(repo, order.PackTaskId, null, PackFeedback.Error("สินค้าครบทุกชิ้นแล้ว · ปิดออเดอร์ (F10)"), ct);
        if (boxTypeId is { } box && !(await repo.GetBoxesForOwnerAsync(order.OwnerId, true, ct)).Any(x => x.Id == box))
            return await StateAsync(repo, order.PackTaskId, null, PackFeedback.Error("กล่องนี้ไม่อยู่ในรายการที่เจ้าของสินค้าใช้ได้"), ct);

        await repo.BeginAsync(ct);
        var carton = await repo.OpenCartonAsync(order.PackTaskId, order.OwnerId, boxTypeId, ctx.StationId, ctx.SessionId, ctx.UserId, ct);
        await Audit(repo, ctx, order.PackTaskId, carton.Id, order.OwnerId, "OpenCarton", carton.BoxCode, null, null, "Ok", null, ct);
        await repo.CommitAsync();
        return await StateAsync(repo, order.PackTaskId, carton.Id,
            new PackFeedback(true, "opened", $"เปิดกล่อง #{carton.Seq}{(carton.BoxCode is null ? "" : " · " + carton.BoxCode)}"), ct);
    }

    public async Task<PackScreenState> ChangeBoxAsync(PackContext ctx, Guid cartonId, Guid boxTypeId, CancellationToken ct = default)
    {
        using var repo = _repos.For(ctx.TenantId);
        var carton = await repo.GetCartonAsync(cartonId, ct);
        var order = carton is null ? null : await repo.GetOrderHeaderAsync(carton.PackTaskId, ct);
        if (carton is null || order is null) return new PackScreenState { Feedback = PackFeedback.Error("ไม่พบกล่อง") };
        if (carton.Status != "Open")
            return await StateAsync(repo, order.PackTaskId, cartonId, PackFeedback.Error("เปลี่ยนกล่องได้เฉพาะกล่องที่เปิดอยู่ (F6 เปิดใหม่)"), ct);
        return await ChangeBoxCoreAsync(repo, ctx, order, carton, boxTypeId, ct);
    }

    private async Task<PackScreenState> ChangeBoxCoreAsync(IPackStationRepository repo, PackContext ctx, PackOrderHeader order, CartonRow carton, Guid boxTypeId, CancellationToken ct)
    {
        var box = (await repo.GetBoxesForOwnerAsync(order.OwnerId, true, ct)).FirstOrDefault(x => x.Id == boxTypeId);
        if (box is null)
            return await StateAsync(repo, order.PackTaskId, carton.Id, PackFeedback.Error("กล่องนี้ไม่อยู่ในรายการที่เจ้าของสินค้าใช้ได้"), ct);
        await repo.BeginAsync(ct);
        await repo.SetCartonBoxAsync(carton.Id, boxTypeId, ctx.UserId, ct);
        await Audit(repo, ctx, order.PackTaskId, carton.Id, order.OwnerId, "ChangeBox", box.Code, null, null, "Ok", null, ct);
        await repo.CommitAsync();
        return await StateAsync(repo, order.PackTaskId, carton.Id, new PackFeedback(true, "ok", $"กล่อง #{carton.Seq} ใช้ {box.Code} · {box.Name}"), ct);
    }

    public async Task<PackScreenState> CloseCartonAsync(PackContext ctx, Guid cartonId, decimal? weightKg, CancellationToken ct = default)
    {
        using var repo = _repos.For(ctx.TenantId);
        var carton = await repo.GetCartonAsync(cartonId, ct);
        var order = carton is null ? null : await repo.GetOrderHeaderAsync(carton.PackTaskId, ct);
        if (carton is null || order is null) return new PackScreenState { Feedback = PackFeedback.Error("ไม่พบกล่อง") };
        if (carton.Status != "Open")
            return await StateAsync(repo, order.PackTaskId, cartonId, PackFeedback.Error("กล่องนี้ปิดไปแล้ว"), ct);
        if (carton.Pieces <= 0)
        {
            await repo.BeginAsync(ct);
            await repo.VoidCartonAsync(cartonId, ctx.UserId, ct);
            await repo.CommitAsync();
            return await StateAsync(repo, order.PackTaskId, null, new PackFeedback(true, "voided", $"กล่อง #{carton.Seq} ว่าง · ยกเลิกกล่องแล้ว"), ct);
        }
        if (carton.BoxTypeId is null)
            return await StateAsync(repo, order.PackTaskId, cartonId, new PackFeedback(false, "needBox", "เลือกขนาดกล่องก่อนปิด (F2)"), ct);
        var settings = await repo.GetSettingsAsync(order.OwnerId, ct);
        if (settings.RequireWeight && weightKg is null)
            return await StateAsync(repo, order.PackTaskId, cartonId, new PackFeedback(false, "needWeight", "ต้องใส่น้ำหนักกล่อง"), ct);
        if (weightKg is < 0 or > 1000)
            return await StateAsync(repo, order.PackTaskId, cartonId, PackFeedback.Error("น้ำหนักไม่ถูกต้อง"), ct);

        await repo.BeginAsync(ct);
        await repo.CloseCartonAsync(cartonId, weightKg, ctx.UserId, ct);
        await repo.AddPackMaterialActivityAsync(cartonId, ctx.UserId, ct);
        var items = await repo.GetCartonItemsAsync(cartonId, ct);
        await repo.AddOutboxAsync("carton.closed", "Carton", cartonId, order.OwnerId, JsonSerializer.Serialize(new
        {
            carton = carton.CartonNumber, seq = carton.Seq, order = order.SoNumber, externalOrder = order.ExternalOrderNumber,
            box = carton.BoxCode, weightKg, pieces = carton.Pieces,
            items = items.Select(i => new { sku = i.ProductCode, qty = i.Quantity, serials = i.Serials?.Split(',') }),
        }), ct);
        await Audit(repo, ctx, order.PackTaskId, cartonId, order.OwnerId, "CloseCarton", carton.CartonNumber, null, carton.Pieces, "Ok", null, ct);
        await repo.CommitAsync();
        return await StateAsync(repo, order.PackTaskId, cartonId,
            new PackFeedback(true, "closed", $"ปิดกล่อง #{carton.Seq} · {carton.Pieces:0.##} ชิ้น", PrintCartonId: cartonId,
                PrintManifest: settings.AutoPrintManifest, PrintCaseMark: settings.AutoPrintCaseMark), ct);
    }

    public async Task<PackScreenState> ReopenCartonAsync(PackContext ctx, Guid cartonId, CancellationToken ct = default)
    {
        using var repo = _repos.For(ctx.TenantId);
        var carton = await repo.GetCartonAsync(cartonId, ct);
        var order = carton is null ? null : await repo.GetOrderHeaderAsync(carton.PackTaskId, ct);
        if (carton is null || order is null) return new PackScreenState { Feedback = PackFeedback.Error("ไม่พบกล่อง") };
        if (order.Status != "Pending")
            return await StateAsync(repo, order.PackTaskId, cartonId, PackFeedback.Error("ออเดอร์ปิดแล้ว แก้กล่องไม่ได้"), ct);
        if (carton.Status == "Open")
            return await StateAsync(repo, order.PackTaskId, cartonId, new PackFeedback(true, "ok", $"กล่อง #{carton.Seq} เปิดอยู่แล้ว"), ct);
        var open = await repo.GetOpenCartonAsync(order.PackTaskId, ct);
        if (open is not null && open.Pieces > 0)
            return await StateAsync(repo, order.PackTaskId, cartonId, PackFeedback.Error($"ปิดกล่อง #{open.Seq} ที่เปิดอยู่ก่อน (F9)"), ct);

        await repo.BeginAsync(ct);
        if (open is not null) await repo.VoidCartonAsync(open.Id, ctx.UserId, ct);
        await repo.ReopenCartonAsync(cartonId, ctx.UserId, ct);
        await repo.RemovePackMaterialActivityAsync(cartonId, ct);
        await Audit(repo, ctx, order.PackTaskId, cartonId, order.OwnerId, "ReopenCarton", carton.CartonNumber, null, null, "Ok", null, ct);
        await repo.CommitAsync();
        return await StateAsync(repo, order.PackTaskId, cartonId, new PackFeedback(true, "reopened", $"เปิดกล่อง #{carton.Seq} ใหม่ · แก้ไขแล้วปิดอีกครั้ง (F9)"), ct);
    }

    // Edit mode on the open carton: +1 / -1 / delete a line, or take one serial out.
    public async Task<PackScreenState> AdjustItemAsync(PackContext ctx, Guid cartonId, Guid packTaskLineId, decimal delta, Guid? serialId, CancellationToken ct = default)
    {
        using var repo = _repos.For(ctx.TenantId);
        var carton = await repo.GetCartonAsync(cartonId, ct);
        var order = carton is null ? null : await repo.GetOrderHeaderAsync(carton.PackTaskId, ct);
        if (carton is null || order is null) return new PackScreenState { Feedback = PackFeedback.Error("ไม่พบกล่อง") };
        if (carton.Status != "Open" || order.Status != "Pending")
            return await StateAsync(repo, order.PackTaskId, cartonId, PackFeedback.Error("แก้ได้เฉพาะกล่องที่เปิดอยู่ · กด F6 เปิดกล่องใหม่"), ct);
        var line = (await repo.GetLinesAsync(order.PackTaskId, ct)).FirstOrDefault(l => l.Id == packTaskLineId);
        if (line is null) return await StateAsync(repo, order.PackTaskId, cartonId, PackFeedback.Error("ไม่พบรายการ"), ct);

        if (await PackSerialPolicyAsync(ctx.TenantId, line.OwnerId, line.ProductId, line.TrackingMethod, ct) is not null
            || (delta < 0 && serialId is not null))
        {
            if (delta > 0)
                return await StateAsync(repo, order.PackTaskId, cartonId, new PackFeedback(true, "needSerial", $"{line.ProductCode} ต้องสแกน Serial", line.ProductId, line.ProductCode), ct);
            var cartonLine = (await repo.GetCartonItemsAsync(cartonId, ct)).FirstOrDefault(i => i.PackTaskLineId == packTaskLineId);
            var serials = cartonLine is null ? Array.Empty<SerialRow>() : await repo.GetCartonLineSerialsAsync(cartonLine.Id, ct);
            var toRemove = serialId is { } sid ? serials.Where(s => s.Id == sid).ToList() : serials.Take((int)Math.Min(-delta, serials.Count)).ToList();
            if (toRemove.Count == 0) return await StateAsync(repo, order.PackTaskId, cartonId, PackFeedback.Error("ไม่พบ Serial ในกล่อง"), ct);
            await repo.BeginAsync(ct);
            foreach (var s in toRemove) await UnpackSerialAsync(repo, ctx, carton, cartonLine!.Id, line, s, ct);
            await repo.CommitAsync();
            return await StateAsync(repo, order.PackTaskId, cartonId, new PackFeedback(true, "removed", $"เอาออก {line.ProductCode} {toRemove.Count} ชิ้น"), ct);
        }

        if (delta > 0 && line.Remaining < delta)
            return await StateAsync(repo, order.PackTaskId, cartonId, PackFeedback.Error($"{line.ProductCode} แพ็กครบแล้ว"), ct);
        await repo.BeginAsync(ct);
        await repo.AddToCartonAsync(cartonId, line, delta, ctx.UserId, ct);
        await Audit(repo, ctx, order.PackTaskId, cartonId, order.OwnerId, delta > 0 ? "ScanItem" : "RemoveItem", "edit", line.ProductId, Math.Abs(delta), "Ok", null, ct);
        await repo.CommitAsync();
        return await StateAsync(repo, order.PackTaskId, cartonId,
            new PackFeedback(true, delta > 0 ? "ok" : "removed", $"{line.ProductCode} {(delta > 0 ? "+" : "−")}{Math.Abs(delta):0.##}"), ct);
    }

    private async Task<PackScreenState> RemoveSerialCoreAsync(IPackStationRepository repo, PackContext ctx, PackOrderHeader order, Guid cartonId, SerialRow serial, CancellationToken ct)
    {
        var carton = await repo.GetCartonAsync(cartonId, ct);
        if (carton is null || carton.PackTaskId != order.PackTaskId || carton.Status != "Open")
            return await StateAsync(repo, order.PackTaskId, cartonId, PackFeedback.Error("Serial อยู่ในกล่องที่ปิดแล้ว · F6 เปิดกล่องใหม่ก่อน"), ct);
        var item = (await repo.GetCartonItemsAsync(cartonId, ct)).First(i => i.ProductId == serial.ProductId);
        var line = (await repo.GetLinesAsync(order.PackTaskId, ct)).First(l => l.Id == item.PackTaskLineId);
        await repo.BeginAsync(ct);
        await UnpackSerialAsync(repo, ctx, carton, item.Id, line, serial, ct);
        await repo.CommitAsync();
        return await StateAsync(repo, order.PackTaskId, cartonId, new PackFeedback(true, "removed", $"เอาออก SN {serial.SerialNo}"), ct);
    }

    private async Task UnpackSerialAsync(IPackStationRepository repo, PackContext ctx, CartonRow carton, Guid cartonLineId, PackLineRow line, SerialRow s, CancellationToken ct)
    {
        // A serial picked for this order goes back to Picked (still reserved for it), others back to InStock.
        var back = _serialRepo is not null && await _serialRepo.For(ctx.TenantId).UnmarkPickPackedAsync(s.Id, ct) > 0 ? "Picked" : "InStock";
        await repo.RemoveCartonLineSerialAsync(cartonLineId, s.Id, ct);
        await repo.SetSerialStateAsync(s.Id, back, s.CycleNo, null, ctx.UserId, ct);
        await repo.AddSerialMovementAsync(s.Id, s.CycleNo, "Unpack", "Packed", back, "Carton", carton.Id, carton.CartonNumber, ctx.UserId, ctx.DeviceId, null, ct);
        await repo.AddToCartonAsync(carton.Id, line, -1, ctx.UserId, ct);
        await Audit(repo, ctx, carton.PackTaskId, carton.Id, line.OwnerId, "RemoveItem", s.SerialNo, line.ProductId, 1, "Ok", null, ct);
    }

    public async Task<PackScreenState> CloseOrderAsync(PackContext ctx, Guid packTaskId, string? shortReason, CancellationToken ct = default)
    {
        using var repo = _repos.For(ctx.TenantId);
        var order = await repo.GetOrderHeaderAsync(packTaskId, ct);
        if (order is null) return new PackScreenState { Feedback = PackFeedback.Error("ไม่พบออเดอร์") };
        if (order.Status != "Pending") return await StateAsync(repo, packTaskId, null, PackFeedback.Error("ออเดอร์นี้ปิดไปแล้ว"), ct);
        var open = await repo.GetOpenCartonAsync(packTaskId, ct);
        if (open is { Pieces: > 0 })
            return await StateAsync(repo, packTaskId, open.Id, PackFeedback.Error($"กล่อง #{open.Seq} ยังเปิดอยู่ · ปิดกล่องก่อน (F9)"), ct);
        var lines = await repo.GetLinesAsync(packTaskId, ct);
        var packed = lines.Sum(l => l.PackedSoFar);
        if (packed <= 0) return await StateAsync(repo, packTaskId, null, PackFeedback.Error("ยังไม่มีสินค้าในกล่อง"), ct);
        var shortLines = lines.Where(l => l.Remaining > 0).ToList();
        var isShort = shortLines.Count > 0;
        if (isShort && string.IsNullOrWhiteSpace(shortReason))
            return await StateAsync(repo, packTaskId, null, new PackFeedback(false, "short",
                $"ยังขาด {shortLines.Sum(l => l.Remaining):0.##} ชิ้น ({shortLines.Count} รายการ) · ปิดแบบขาด (Shift+F10) ต้องใส่เหตุผล"), ct);

        await repo.BeginAsync(ct);
        if (open is not null) await repo.VoidCartonAsync(open.Id, ctx.UserId, ct);
        await repo.CompleteOrderAsync(packTaskId, isShort ? shortReason!.Trim() : null, ctx.UserId, ct);
        var cartons = await repo.GetCartonsAsync(packTaskId, null, 1000, null, ct);
        await repo.AddOutboxAsync("order.packed", "PackTask", packTaskId, order.OwnerId, JsonSerializer.Serialize(new
        {
            order = order.SoNumber, externalOrder = order.ExternalOrderNumber, channel = order.ChannelCode, owner = order.OwnerCode,
            shortClose = isShort, shortReason = isShort ? shortReason : null, pieces = packed,
            cartons = cartons.Where(c => c.Status == "Closed").OrderBy(c => c.Seq)
                .Select(c => new { number = c.CartonNumber, seq = c.Seq, box = c.BoxCode, weightKg = c.WeightKg, pieces = c.Pieces }),
        }), ct);
        await Audit(repo, ctx, packTaskId, null, order.OwnerId, isShort ? "ShortClose" : "CloseOrder", order.SoNumber, null, packed, "Ok", shortReason, ct);
        await repo.CommitAsync();
        var n = cartons.Count(c => c.Status == "Closed");
        return await StateAsync(repo, packTaskId, null,
            new PackFeedback(true, "orderClosed", $"ปิดออเดอร์ {order.SoNumber} แล้ว · {n} กล่อง {packed:0.##} ชิ้น{(isShort ? " (ขาด)" : "")}"), ct);
    }

    public async Task<PackScreenState> ReactivateSerialAsync(PackContext ctx, Guid packTaskId, Guid serialId, string kind, string reason, bool canDataFix, CancellationToken ct = default)
    {
        using var repo = _repos.For(ctx.TenantId);
        if (!SerialReactivateKinds.All.Contains(kind) || string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 3)
            return await StateAsync(repo, packTaskId, null, PackFeedback.Error("เลือกเหตุผลและพิมพ์รายละเอียดอย่างน้อย 3 ตัวอักษร"), ct);
        if (kind == SerialReactivateKinds.DataFix && !canDataFix)
            return await StateAsync(repo, packTaskId, null, PackFeedback.Error("แก้ข้อมูล Serial ต้องมีสิทธิ์ INVENTORY.SERIAL_REACTIVATE"), ct);
        var lines = await repo.GetLinesAsync(packTaskId, ct);
        var s = await repo.GetSerialByIdAsync(serialId, ct);
        if (s is null || !lines.Any(l => l.OwnerId == s.OwnerId))
            return await StateAsync(repo, packTaskId, null, PackFeedback.Error("ไม่พบ Serial ของเจ้าของสินค้านี้"), ct);
        if (s.Status != "Shipped")
            return await StateAsync(repo, packTaskId, null, PackFeedback.Error($"Serial สถานะ {s.Status} ไม่ต้องปลดล็อก"), ct);

        var to = kind == SerialReactivateKinds.RepairClaim ? "Quarantine" : "InStock";
        var cycle = s.CycleNo + 1;
        await repo.BeginAsync(ct);
        await repo.SetSerialStateAsync(s.Id, to, cycle, null, ctx.UserId, ct);
        await repo.AddSerialMovementAsync(s.Id, cycle, "Reactivate", "Shipped", to, kind, null, null, ctx.UserId, ctx.DeviceId, reason.Trim(), ct);
        await Audit(repo, ctx, packTaskId, null, s.OwnerId, "ScanItem", s.SerialNo, s.ProductId, null, "Ok", $"ปลดล็อก Serial ({kind}): {reason.Trim()}", ct);
        await repo.CommitAsync();
        var msg = to == "Quarantine"
            ? $"Serial {s.SerialNo} เข้ารอบที่ {cycle} · กักตรวจ (Quarantine) แพ็กไม่ได้จนกว่าจะปล่อย"
            : $"Serial {s.SerialNo} เข้ารอบที่ {cycle} · สแกนอีกครั้งเพื่อแพ็ก";
        return await StateAsync(repo, packTaskId, null, new PackFeedback(to == "InStock", "reactivated", msg, s.ProductId, s.ProductCode), ct);
    }

    public async Task MarkPrintedAsync(PackContext ctx, Guid cartonId, string what, CancellationToken ct = default)
    {
        using var repo = _repos.For(ctx.TenantId);
        var carton = await repo.GetCartonAsync(cartonId, ct);
        if (carton is null) return;
        await repo.BeginAsync(ct);
        await repo.IncrementPrintCountAsync(cartonId, ct);
        if (carton.PrintCount > 0)
            await Audit(repo, ctx, carton.PackTaskId, cartonId, carton.OwnerId, "Reprint", what, null, null, "Ok", null, ct);
        await repo.CommitAsync();
    }

    public async Task<IReadOnlyList<CartonRow>> GetCartonsAsync(Guid tenantId, Guid packTaskId, int? beforeSeq, string? search, CancellationToken ct = default)
    {
        using var repo = _repos.For(tenantId);
        return await repo.GetCartonsAsync(packTaskId, beforeSeq, 50, search, ct);
    }

    public async Task<(SerialRow? Serial, IReadOnlyList<SerialMovementRow> History, IReadOnlyList<SerialRow> Others)> GetSerialHistoryAsync(Guid tenantId, string serialNo, CancellationToken ct = default)
    {
        using var repo = _repos.For(tenantId);
        var all = await repo.FindSerialsAnyOwnerAsync(serialNo.Trim(), ct);
        var first = all.FirstOrDefault();
        var history = first is null ? Array.Empty<SerialMovementRow>() : await repo.GetSerialHistoryAsync(first.Id, ct);
        return (first, history, all.Skip(1).ToList());
    }
}
