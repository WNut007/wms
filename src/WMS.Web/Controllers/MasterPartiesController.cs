using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Audit;
using WMS.DAL.Repositories.Master;
using WMS.DAL.Repositories.Master.Parties;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Trading parties (approved mockups 101-103, migration 080):
//   /Master/Storers     เจ้าของสินค้า  = master.Owners Self / Customer3PL / VMI  (+ OwnerContacts, oms.OwnerSettings, billing rate card)
//   /Master/Consignees  ผู้รับ         = master.Customers (+ CustomerShipTos)
//   /Master/Suppliers   ผู้ขาย         = master.Owners Supplier / VMI, ParentOwnerId = Storer (+ SupplierProducts)
[Authorize]
[Route("Master")]
[AutoValidateAntiforgeryToken]
public sealed class MasterPartiesController : Controller
{
    private readonly IPartyRepositoryFactory _parties;
    private readonly IChangeLogRepositoryFactory _audit;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;
    private readonly ILotAttributeRepositoryFactory _lots;
    private readonly IInventoryPolicyRepositoryFactory _policies;

    public MasterPartiesController(IPartyRepositoryFactory parties, IChangeLogRepositoryFactory audit, ITenantContext tenant, ICurrentUser user,
        ILotAttributeRepositoryFactory lots, IInventoryPolicyRepositoryFactory policies)
    {
        _lots = lots;
        _policies = policies;
        _parties = parties;
        _audit = audit;
        _tenant = tenant;
        _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private IPartyRepository Repo => _parties.For(TenantId);

    private async Task<IActionResult> Page(string view, CancellationToken ct)
    {
        var owners = await Repo.GetStorerPicksAsync(ct);
        ViewBag.OwnersJson = JsonSerializer.Serialize(owners.Select(o => new[] { o.Code, o.Name, o.Id.ToString() }));
        return View(view);
    }

    private async Task<Guid?> OwnerIdAsync(string? code, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(code) ? null : (await Repo.GetStorerPicksAsync(ct)).FirstOrDefault(o => o.Code == code)?.Id ?? Guid.Empty;

    private async Task<IActionResult> SaveAs(Func<Task<Guid>> save)
    {
        try { return Json(new { id = await save() }); }
        catch (SerialLegacyConfirmException ex) { return Conflict(new { confirm = "serialLegacy", qty = ex.Qty }); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return BadRequest(new { error = ex.Message }); }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number is 2627 or 2601) { return BadRequest(new { error = "รหัสนี้มีอยู่แล้ว" }); }
    }

    private FileContentResult Xlsx<T>(string sheet, string[] head, IEnumerable<T> rows, Func<T, object?[]> cells)
    {
        using var wb = new ClosedXML.Excel.XLWorkbook();
        var ws = wb.Worksheets.Add(sheet);
        for (var i = 0; i < head.Length; i++) ws.Cell(1, i + 1).Value = head[i];
        ws.Row(1).Style.Font.Bold = true;
        var r = 2;
        foreach (var x in rows)
        {
            var c = cells(x);
            for (var i = 0; i < c.Length; i++) ws.Cell(r, i + 1).Value = ClosedXML.Excel.XLCellValue.FromObject(c[i]);
            r++;
        }
        ws.Columns().AdjustToContents();
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"{sheet.ToLowerInvariant()}-{DateTime.UtcNow:yyyyMMdd-HHmm}.xlsx");
    }

    // ---------------- Storers ----------------
    [HttpGet("Storers"), RequirePermission("MASTER.OWNERS", PermissionAction.View)]
    public Task<IActionResult> Storers(CancellationToken ct) => Page("~/Views/Master/Storers.cshtml", ct);

    [HttpGet("Storers/Data"), RequirePermission("MASTER.OWNERS", PermissionAction.View)]
    public async Task<IActionResult> StorersData(string? tab, string? q, int page = 1, int size = 50, CancellationToken ct = default) =>
        Json(await Repo.GetStorersAsync(new PartyFilter(tab, q, null, page, size), ct));

    [HttpGet("Storers/Get/{id:guid}"), RequirePermission("MASTER.OWNERS", PermissionAction.View)]
    public async Task<IActionResult> StorersGet(Guid id, CancellationToken ct)
    {
        if (await Repo.GetStorerAsync(id, ct) is not { } d) return NotFound(new { error = "ไม่พบเจ้าของสินค้า" });
        d.Head.LotTpl = await _lots.For(TenantId).GetOwnerDefaultAsync(id, ct);
        var pol = _policies.For(TenantId);
        var sr = await pol.GetScopeAsync(id, null, ct);
        d.Head.SerialIn = sr?.SerialInbound ?? "";
        d.Head.SerialOut = sr?.SerialOutbound ?? "";
        d.Head.SerialCheck = sr?.SerialCheck ?? "";
        d.Head.SerialCheckLoc = sr?.SerialCheckLocation ?? false;
        d.Head.SerialCheckLot = sr?.SerialCheckLot ?? false;
        d.Head.SerialSkus = await pol.ListSerialSkusAsync(id, ct);
        return Json(d);
    }

    // Active lot attribute templates for the Storer pane select (shared ones + each Storer's own; the page filters by owner).
    [HttpGet("Storers/LotTpls"), RequirePermission("MASTER.OWNERS", PermissionAction.View)]
    public async Task<IActionResult> StorersLotTpls(CancellationToken ct) =>
        Json((await _lots.For(TenantId).ListTemplatesAsync(ct)).Where(t => t.IsActive)
            .Select(t => new { t.Id, t.Code, t.Name, t.OwnerId, Required = t.Fields.Count(f => f.Mode == "Required") }));

    [HttpGet("Storers/History/{id:guid}"), RequirePermission("MASTER.OWNERS", PermissionAction.View)]
    public async Task<IActionResult> StorersHistory(Guid id, CancellationToken ct) =>
        Json(await _audit.For(TenantId).SearchAsync(new ChangeLogFilter(EntityType: "master.Owners", EntityId: id.ToString().ToUpperInvariant(), IncludeChildren: true, PageSize: 100), ct));

    [HttpPost("Storers/Save"), RequirePermission("MASTER.OWNERS", PermissionAction.Edit)]
    public Task<IActionResult> StorersSave([FromBody] StorerDetail body, CancellationToken ct) => SaveAs(async () =>
    {
        var lots = _lots.For(TenantId);
        if (body.Head.LotTpl is { } tpl && (await lots.GetTemplateAsync(tpl, ct) is not { } t || (t.OwnerId is { } o && o != body.Id)))
            throw new InvalidOperationException("แม่แบบข้อมูล Lot นี้เป็นของ Storer อื่น หรือไม่มีแล้ว");
        var h = body.Head;
        string? Pick(string? v, params string[] ok) => string.IsNullOrEmpty(v) ? null : ok.Contains(v) ? v : throw new ArgumentException("ค่า Serial ไม่ถูกต้อง");
        var sIn = Pick(h.SerialIn, "None", "Optional", "Required");
        var sOut = Pick(h.SerialOut, "None", "Pick", "Pack", "PickPack");
        var sChk = Pick(h.SerialCheck, "None", "Warn", "Strict");
        bool inOn = sIn is "Optional" or "Required", outOn = sOut is not (null or "None");
        h.Serial = inOn && outOn ? "both" : inOn ? "in" : outOn ? "out" : "none";
        var sLeg = Pick(h.SerialLegacy, "Scan", "Exempt");
        var pol = _policies.For(TenantId);
        var cur = body.Id is { } oid ? await pol.GetScopeAsync(oid, null, ct) : null;
        var dflt = await pol.GetScopeAsync(null, null, ct);
        string Eff(string? own, string? def) => own ?? def ?? "None";
        var tightened = (Eff(sIn, dflt?.SerialInbound) == "Required" && Eff(cur?.SerialInbound, dflt?.SerialInbound) != "Required")
                     || (Eff(sChk, dflt?.SerialCheck) == "Strict" && Eff(cur?.SerialCheck, dflt?.SerialCheck) != "Strict");
        if (tightened && sLeg is null && body.Id is { } sid && await pol.OwnerStockQtyAsync(sid, ct) is > 0 and var q)
            throw new SerialLegacyConfirmException(q);
        sLeg ??= cur?.SerialLegacy;
        var strictOn = Eff(sIn, dflt?.SerialInbound) == "Required" || Eff(sChk, dflt?.SerialCheck) == "Strict";
        var id = await Repo.SaveStorerAsync(body, _user.UserId, ct);
        if (await lots.GetOwnerDefaultAsync(id, ct) != body.Head.LotTpl)
            await lots.SetOwnerDefaultAsync(id, body.Head.LotTpl, _user.UserId, ct);
        var want = new InventoryPolicyRow
        {
            SerialInbound = sIn, SerialOutbound = sOut, SerialCheck = sChk,
            SerialCheckLocation = sChk == "Strict" || sChk == "Warn" ? h.SerialCheckLoc : null,
            SerialCheckLot = sChk == "Strict" || sChk == "Warn" ? h.SerialCheckLot : null,
            SerialLegacy = strictOn ? sLeg : null,
        };
        if (cur is null ? (sIn ?? sOut ?? sChk ?? want.SerialLegacy) is not null
            : cur.SerialInbound != want.SerialInbound || cur.SerialOutbound != want.SerialOutbound || cur.SerialCheck != want.SerialCheck
              || cur.SerialCheckLocation != want.SerialCheckLocation || cur.SerialCheckLot != want.SerialCheckLot
              || cur.SerialLegacy != want.SerialLegacy)
        {
            want.SerialPerLevel = cur?.SerialPerLevel; want.SerialPattern = cur?.SerialPattern; want.SerialMinLen = cur?.SerialMinLen;
            want.SerialMaxLen = cur?.SerialMaxLen; want.SerialNormalize = cur?.SerialNormalize; want.SerialAllowPaste = cur?.SerialAllowPaste;
            await pol.SaveSerialAsync(id, null, want, _user.UserId, ct);
        }
        return id;
    });

    [HttpGet("Storers/Export"), RequirePermission("MASTER.OWNERS", PermissionAction.Export)]
    public async Task<IActionResult> StorersExport(string? tab, string? q, CancellationToken ct) =>
        Xlsx("Storers", new[] { "รหัส", "ชื่อ", "สถานะ", "SKU", "สต็อก (ชิ้น)", "พาเลท", "ออเดอร์ค้าง", "รับเข้าค้าง", "ร้าน OMS", "หมุนเวียน", "สัญญาถึง" },
            (await Repo.GetStorersAsync(new PartyFilter(tab, q, null, 1, 500), ct)).Items,
            x => new object?[] { x.Code, x.Name, x.Status, x.Skus, x.Qty, x.Pallets, x.OpenSo, x.OpenIn, x.Shops, x.Rotation, x.ContractEnd });

    // ---------------- Consignees ----------------
    [HttpGet("Consignees"), RequirePermission("MASTER.CUSTOMERS", PermissionAction.View)]
    public Task<IActionResult> Consignees(CancellationToken ct) => Page("~/Views/Master/Consignees.cshtml", ct);

    [HttpGet("Consignees/Data"), RequirePermission("MASTER.CUSTOMERS", PermissionAction.View)]
    public async Task<IActionResult> ConsigneesData(string? tab, string? q, string? owner, int page = 1, int size = 50, CancellationToken ct = default) =>
        Json(await Repo.GetConsigneesAsync(new PartyFilter(tab, q, await OwnerIdAsync(owner, ct), page, size), ct));

    [HttpGet("Consignees/Get/{id:guid}"), RequirePermission("MASTER.CUSTOMERS", PermissionAction.View)]
    public async Task<IActionResult> ConsigneesGet(Guid id, CancellationToken ct) =>
        await Repo.GetConsigneeAsync(id, ct) is { } d ? Json(d) : NotFound(new { error = "ไม่พบผู้รับ" });

    [HttpGet("Consignees/History/{id:guid}"), RequirePermission("MASTER.CUSTOMERS", PermissionAction.View)]
    public async Task<IActionResult> ConsigneesHistory(Guid id, CancellationToken ct) =>
        Json(await _audit.For(TenantId).SearchAsync(new ChangeLogFilter(EntityType: "master.Customers", EntityId: id.ToString().ToUpperInvariant(), IncludeChildren: true, PageSize: 100), ct));

    [HttpPost("Consignees/Save"), RequirePermission("MASTER.CUSTOMERS", PermissionAction.Edit)]
    public Task<IActionResult> ConsigneesSave([FromBody] ConsigneeDetail body, CancellationToken ct) => SaveAs(() => Repo.SaveConsigneeAsync(body, _user.UserId, ct));

    [HttpGet("Consignees/Export"), RequirePermission("MASTER.CUSTOMERS", PermissionAction.Export)]
    public async Task<IActionResult> ConsigneesExport(string? tab, string? q, string? owner, CancellationToken ct) =>
        Xlsx("Consignees", new[] { "รหัส", "ชื่อ", "Storer", "ประเภท", "สาขา", "จังหวัด", "รับของ", "นัดส่ง", "ASN", "ออเดอร์ 30 วัน", "ส่งล่าสุด" },
            (await Repo.GetConsigneesAsync(new PartyFilter(tab, q, await OwnerIdAsync(owner, ct), 1, 500), ct)).Items,
            x => new object?[] { x.Code, x.Name, x.Owner, x.Type, x.ShipTos, x.Province, x.Window, x.Appt ? "ใช่" : "", x.Asn ? "ใช่" : "", x.Orders30, x.Last });

    // ---------------- Suppliers ----------------
    [HttpGet("Suppliers"), RequirePermission("MASTER.OWNERS", PermissionAction.View)]
    public Task<IActionResult> Suppliers(CancellationToken ct) => Page("~/Views/Master/Suppliers.cshtml", ct);

    [HttpGet("Suppliers/Data"), RequirePermission("MASTER.OWNERS", PermissionAction.View)]
    public async Task<IActionResult> SuppliersData(string? tab, string? q, string? owner, int page = 1, int size = 50, CancellationToken ct = default) =>
        Json(await Repo.GetSuppliersAsync(new PartyFilter(tab, q, await OwnerIdAsync(owner, ct), page, size), ct));

    [HttpGet("Suppliers/Get/{id:guid}"), RequirePermission("MASTER.OWNERS", PermissionAction.View)]
    public async Task<IActionResult> SuppliersGet(Guid id, CancellationToken ct) =>
        await Repo.GetSupplierAsync(id, ct) is { } d ? Json(d) : NotFound(new { error = "ไม่พบผู้ขาย" });

    [HttpGet("Suppliers/History/{id:guid}"), RequirePermission("MASTER.OWNERS", PermissionAction.View)]
    public async Task<IActionResult> SuppliersHistory(Guid id, CancellationToken ct) =>
        Json(await _audit.For(TenantId).SearchAsync(new ChangeLogFilter(EntityType: "master.Owners", EntityId: id.ToString().ToUpperInvariant(), IncludeChildren: true, PageSize: 100), ct));

    [HttpPost("Suppliers/Save"), RequirePermission("MASTER.OWNERS", PermissionAction.Edit)]
    public Task<IActionResult> SuppliersSave([FromBody] SupplierDetail body, CancellationToken ct) => SaveAs(() => Repo.SaveSupplierAsync(body, _user.UserId, ct));

    [HttpGet("Suppliers/Export"), RequirePermission("MASTER.OWNERS", PermissionAction.Export)]
    public async Task<IActionResult> SuppliersExport(string? tab, string? q, string? owner, CancellationToken ct) =>
        Xlsx("Suppliers", new[] { "รหัส", "ชื่อ", "Storer", "ประเทศ", "สถานะ", "Lead (วัน)", "ASN", "รับเกิน %", "QC", "PO ค้าง", "ส่งตรงเวลา %", "รับล่าสุด" },
            (await Repo.GetSuppliersAsync(new PartyFilter(tab, q, await OwnerIdAsync(owner, ct), 1, 500), ct)).Items,
            x => new object?[] { x.Code, x.Name, x.Owner, x.Country, x.Status, x.Lead, x.Asn ? "ใช่" : "", x.Tol, x.Qc, x.OpenPo, x.OnTime, x.Last });
}
