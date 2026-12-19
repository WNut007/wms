using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.DAL.Repositories.Outbound.PackStation;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Settings (pack proof per tenant / owner), box master + per-owner allow list, and print pages.
public sealed partial class PackStationController
{
    [HttpGet("Settings")]
    [RequirePermission("OUTBOUND.PACK_SETTINGS", PermissionAction.View)]
    public async Task<IActionResult> Settings(Guid? owner, CancellationToken ct)
    {
        ViewData["WmsNav"] = "pack-settings";
        using var repo = _repos.For(TenantId);
        ViewBag.Owners = await repo.GetOwnersAsync(ct);
        ViewBag.Owner = owner;
        ViewBag.Default = await repo.GetSettingsAsync(null, ct);
        var s = await repo.GetSettingsAsync(owner, ct);
        if (owner is not null && !s.IsOverride) s.OwnerId = owner;
        return View(s);
    }

    [HttpPost("Settings")]
    [RequirePermission("OUTBOUND.PACK_SETTINGS", PermissionAction.Edit)]
    public async Task<IActionResult> Settings(PackSettingsRow form, bool useDefault, CancellationToken ct)
    {
        if (form.ProofMode is not ("None" or "Photo" or "Video")) form.ProofMode = "None";
        form.RetentionDays = Math.Clamp(form.RetentionDays, 1, 365);
        if (form.ProofMode == "None") form.ProofRequired = false;
        using var repo = _repos.For(TenantId);
        if (form.OwnerId is { } o && useDefault) await repo.DeleteOwnerSettingsAsync(o, ct);
        else await repo.SaveSettingsAsync(form, _user.UserId, ct);
        TempData["PackMsg"] = "บันทึกการตั้งค่าแล้ว";
        return RedirectToAction(nameof(Settings), new { owner = form.OwnerId });
    }

    [HttpGet("Stations")]
    [RequirePermission("OUTBOUND.PACK_SETTINGS", PermissionAction.View)]
    public async Task<IActionResult> Stations(CancellationToken ct)
    {
        ViewData["WmsNav"] = "stations";
        if (_user.WarehouseId is null) return RedirectToAction("SelectWarehouse", "Auth");
        using var repo = _repos.For(TenantId);
        return View(await repo.GetStationSetupAsync(_user.WarehouseId.Value, ct));
    }

    // One save for the page: every station row of the current warehouse (new / edited / turned off).
    [HttpPost("Stations")]
    [RequirePermission("OUTBOUND.PACK_SETTINGS", PermissionAction.Edit)]
    public async Task<IActionResult> SaveStations([FromBody] List<StationSetupRow> rows, CancellationToken ct)
    {
        if (_user.WarehouseId is not { } wh) return BadRequest(new { errors = new[] { "ยังไม่ได้เลือกคลัง" } });
        var errors = new List<string>();
        foreach (var r in rows)
        {
            r.Code = (r.Code ?? "").Trim().ToUpperInvariant();
            r.Name = r.Name?.Trim();
            if (r.Code.Length is 0 or > 20) errors.Add("รหัสโต๊ะต้องมี 1-20 ตัวอักษร");
            if (r.Name?.Length > 100) errors.Add($"{r.Code}: ชื่อยาวเกิน 100 ตัวอักษร");
            foreach (var d in new[] { r.LabelPrinter, r.ManifestPrinter, r.ScaleDevice, r.CameraDevice })
                if (d?.Length > 100) errors.Add($"{r.Code}: ชื่ออุปกรณ์ยาวเกิน 100 ตัวอักษร");
            r.HasPrinter = !string.IsNullOrWhiteSpace(r.LabelPrinter) || !string.IsNullOrWhiteSpace(r.ManifestPrinter);
        }
        errors.AddRange(rows.GroupBy(r => r.Code).Where(g => g.Count() > 1).Select(g => $"รหัสโต๊ะ {g.Key} ซ้ำกัน"));
        if (errors.Count > 0) return BadRequest(new { errors = errors.Distinct() });

        using var repo = _repos.For(TenantId);
        try
        {
            await repo.BeginAsync(ct);
            foreach (var r in rows) await repo.UpsertStationAsync(wh, r, _user.UserId, ct);
            await repo.CommitAsync();
        }
        catch (Exception ex) when (ex.Message.Contains("UX_PackStations") || ex.Message.Contains("duplicate"))
        {
            return BadRequest(new { errors = new[] { "รหัสโต๊ะซ้ำกับโต๊ะที่มีอยู่ในคลังนี้" } });
        }
        return Json(new { ok = true, message = "บันทึกโต๊ะแพ็กแล้ว" });
    }

    [HttpGet("Boxes")]
    [RequirePermission("OUTBOUND.PACK_SETTINGS", PermissionAction.View)]
    public async Task<IActionResult> Boxes(Guid? owner, CancellationToken ct)
    {
        ViewData["WmsNav"] = "boxes";
        using var repo = _repos.For(TenantId);
        var owners = await repo.GetOwnersAsync(ct);
        var current = owner ?? owners.FirstOrDefault()?.Id;
        ViewBag.Owners = owners;
        ViewBag.Owner = current;
        var boxes = current is { } c ? await repo.GetBoxesForOwnerAsync(c, allowedOnly: false, ct) : Array.Empty<BoxOptionRow>();
        return View(boxes);
    }

    public sealed record OwnerBoxesBody(Guid Owner, List<BoxOptionRow> Boxes);

    // One save for the page: box master rows (new / edited) + the owner's allow list (order, hotkey, charge).
    [HttpPost("Boxes")]
    [RequirePermission("OUTBOUND.PACK_SETTINGS", PermissionAction.Edit)]
    public async Task<IActionResult> SaveBoxes([FromBody] OwnerBoxesBody body, CancellationToken ct)
    {
        var errors = new List<string>();
        foreach (var b in body.Boxes)
        {
            b.Code = (b.Code ?? "").Trim().ToUpperInvariant();
            b.Name = (b.Name ?? "").Trim();
            if (b.Code.Length is 0 or > 20) errors.Add("รหัสกล่องต้องมี 1-20 ตัวอักษร");
            if (b.Name.Length is 0 or > 50) errors.Add($"{b.Code}: ต้องมีชื่อกล่อง");
            if (b.Hotkey is < 1 or > 9) b.Hotkey = null;
            if (!b.IsShared) b.OwnerId = body.Owner;
        }
        var dupKeys = body.Boxes.Where(b => b.Allowed && b.Hotkey is not null).GroupBy(b => b.Hotkey).Where(g => g.Count() > 1).Select(g => g.Key);
        errors.AddRange(dupKeys.Select(k => $"ปุ่มลัด {k} ซ้ำกัน"));
        errors.AddRange(body.Boxes.GroupBy(b => b.Code).Where(g => g.Count() > 1).Select(g => $"รหัสกล่อง {g.Key} ซ้ำกัน"));
        if (errors.Count > 0) return BadRequest(new { errors = errors.Distinct() });

        using var repo = _repos.For(TenantId);
        try
        {
            await repo.BeginAsync(ct);
            foreach (var b in body.Boxes) b.Id = await repo.UpsertBoxTypeAsync(b, _user.UserId, ct);
            var allowed = body.Boxes.Where(b => b.Allowed).Select((b, i) => { b.SortOrder = i + 1; return b; }).ToList();
            await repo.SaveOwnerBoxesAsync(body.Owner, allowed, _user.UserId, ct);
            await repo.CommitAsync();
        }
        catch (Exception ex) when (ex.Message.Contains("UX_BoxTypes_Barcode") || ex.Message.Contains("UNIQUE") || ex.Message.Contains("duplicate"))
        {
            return BadRequest(new { errors = new[] { "รหัสหรือบาร์โค้ดกล่องซ้ำกับกล่องที่มีอยู่" } });
        }
        return Json(new { ok = true, message = "บันทึกกล่องแล้ว" });
    }

    [HttpGet("Print/{what}/{cartonId:guid}")]
    public async Task<IActionResult> Print(string what, Guid cartonId, string? paper, string? density,
        [FromServices] WMS.Web.Services.Printing.PrintDocService print, CancellationToken ct)
    {
        // Printed through a hidden same-origin iframe on the pack screen; the global DENY would block it.
        Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
        Response.Headers["Content-Security-Policy"] =
            "default-src 'self'; style-src 'self' 'unsafe-inline' https://fonts.googleapis.com https://cdn.jsdelivr.net; font-src 'self' https://fonts.gstatic.com https://cdn.jsdelivr.net data:; " +
            "script-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'self'";
        using var repo = _repos.For(TenantId);
        var carton = await repo.GetCartonAsync(cartonId, ct);
        if (carton is null) return NotFound();
        var order = await repo.GetOrderHeaderAsync(carton.PackTaskId, ct);
        var totals = await repo.GetCartonTotalsAsync(carton.PackTaskId, ct);
        ViewBag.Order = order;
        var items = await repo.GetCartonItemsAsync(cartonId, ct);
        var forced = WMS.Web.Services.Wms.ProductNames.Pick(Request.Query["lang"]);
        foreach (var it in items) it.ProductName = WMS.Web.Services.Wms.ProductNames.Doc(it.ProductName, it.ProductNameEn, forced ?? it.DocLanguage);
        ViewBag.Items = items;
        ViewBag.Total = totals.Count;
        ViewBag.Auto = Request.Query["auto"] == "1";
        if (what.Equals("casemark", StringComparison.OrdinalIgnoreCase)) return View("PrintCaseMark", carton);
        // Packing list on the shared print template; per-Storer form when the Storer has one.
        var form = await print.FormAsync(WMS.Web.Services.Printing.PrintForms.PackList, order?.OwnerId ?? carton.OwnerId,
            WMS.Web.Services.Printing.PrintDocService.FromQuery(paper, density), ct);
        var head = await print.HeaderAsync(order?.WarehouseId ?? _user.WarehouseId, null, forced, false, (bool)ViewBag.Auto, ct);
        return View("~/Views/Print/PackList.cshtml", new WMS.Web.Services.Printing.PackListPrintModel(form, head, carton, order, items, totals.Count));
    }
}
