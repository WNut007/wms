using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Strategies.Inbound;
using WMS.BLL.Strategies.Outbound;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Outbound.Docs;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Allocation / Picking / Putaway Strategy (Nut007 2026-12-16; putaway 2026-12-19): named records assigned per warehouse / Storer /
// channel / product or category; most specific wins; each round / rule / pick job records the strategy it ran with.
//   GET  Allocation | Picking | Putaway  page (putaway: Storer / product / category only, no channel)
//   GET  Data?kind=&tab=&q=               list (counts per card)
//   GET  Get/{id}                         pane: strategy + assignments in this warehouse + work that used it
//   GET  Options?kind=                    active strategies for the "use strategy" selects (batch dialog, pick dialog, rules)
//   POST Save                             create / update + replace this warehouse's assignments
[Authorize]
[Route("Outbound/Strategies")]
[RequirePermission("OUTBOUND.ORDERS", PermissionAction.View)]
public sealed class OutboundStrategiesController : Controller
{
    private readonly IStrategyRepositoryFactory _repo;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public OutboundStrategiesController(IStrategyRepositoryFactory repo, ITenantContext tenant, ICurrentUser user)
    {
        _repo = repo; _tenant = tenant; _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private Guid Wh => _user.WarehouseId ?? Guid.Empty;

    [HttpGet("Allocation")] public Task<IActionResult> Allocation(CancellationToken ct) => Page("alloc", ct);
    [HttpGet("Picking")] public Task<IActionResult> Picking(CancellationToken ct) => Page("pick", ct);
    [HttpGet("Putaway")] public Task<IActionResult> Putaway(CancellationToken ct) => Page("put", ct);

    private static string K(string? kind) => kind is "pick" or "put" ? kind : "alloc";

    private async Task<IActionResult> Page(string kind, CancellationToken ct)
    {
        ViewBag.Kind = kind;
        ViewBag.WarehouseCode = User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value;
        ViewBag.Lookups = await _repo.For(TenantId).GetLookupsAsync(ct);
        return View("~/Views/Outbound/Strategies.cshtml");
    }

    private static object Settings(string kind, string json) => kind switch
    {
        "alloc" => StrategyJson.Read<AllocStrategySettings>(json),
        "put" => StrategyJson.Read<PutStrategySettings>(json),
        _ => StrategyJson.Read<PickStrategySettings>(json),
    };

    private static object Row(StrategyRow s) => new
    {
        id = s.Id, code = s.Code, name = s.Name, active = s.IsActive, isDefault = s.IsDefault, note = s.Note ?? "", version = s.Version,
        v = Settings(s.Kind, s.SettingsJson), uses = s.Uses,
        useText = s.IsDefault ? "ค่าเริ่มต้นของคลัง" : s.Uses == 0 ? "ยังไม่ได้ผูก" : s.UseText,
        updatedAt = s.UpdatedAt ?? s.CreatedAt, updatedBy = s.UpdatedByName ?? "",
    };

    [HttpGet("Data")]
    public async Task<IActionResult> Data(string kind, string? q, string? tab, CancellationToken ct)
    {
        if (Wh == Guid.Empty) return BadRequest(new { error = "เลือกคลังก่อน" });
        kind = K(kind);
        var all = await _repo.For(TenantId).ListAsync(kind, Wh, null, ct);
        IEnumerable<StrategyRow> x = all;
        x = tab switch
        {
            "on" => x.Where(s => s.IsActive), "off" => x.Where(s => !s.IsActive), "def" => x.Where(s => s.IsDefault),
            "free" => x.Where(s => s.Uses == 0 && !s.IsDefault), _ => x,
        };
        if (!string.IsNullOrWhiteSpace(q)) x = x.Where(s => s.Code.Contains(q, StringComparison.OrdinalIgnoreCase) || s.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
        var items = x.ToList();
        var counts = new[]
        {
            new { status = "all", count = all.Count }, new { status = "on", count = all.Count(s => s.IsActive) },
            new { status = "def", count = all.Count(s => s.IsDefault) }, new { status = "free", count = all.Count(s => s.Uses == 0 && !s.IsDefault) },
            new { status = "off", count = all.Count(s => !s.IsActive) },
        };
        return Json(new { items = items.Select(Row), total = items.Count, page = 1, pageSize = Math.Max(1, items.Count), totalPages = 1, counts });
    }

    [HttpGet("Get/{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var repo = _repo.For(TenantId);
        var s = await repo.GetAsync(id, Wh, ct);
        if (s is null) return NotFound(new { error = "ไม่พบกลยุทธ์" });
        var use = (await repo.GetAssignmentsAsync(id, Wh, ct)).Where(a => !a.IsWarehouseDefault).Select(a => new
        {
            wh = a.WarehouseCode, ownerId = a.OwnerId, channelId = a.ChannelId,
            pkind = a.ProductId is not null ? "product" : a.CategoryId is not null ? "category" : "",
            code = a.ProductCode ?? a.CategoryCode ?? "",
        });
        var jobs = (await repo.GetJobsAsync(id, s.Kind, 20, ct)).Select(j => new
        {
            kind = j.Kind, id = j.Id, no = j.No, name = j.Name, at = j.At,
            result = j.Kind switch
            {
                "rule" => j.Status == "on" ? "ผูกไว้ · ใช้ทุกครั้งที่รอบนี้รัน" : "ผูกไว้ · ปิดอยู่",
                "round" => $"ครบ {j.A} · บางส่วน {j.B} · ไม่สำเร็จ {j.C}",
                "put" => $"{j.A:#,0} ชิ้น · " + (j.Status == "over" ? "ไม่ตรงช่องแนะนำ" : "ตามช่องแนะนำ"),
                _ => $"{j.A} ออเดอร์ · {j.B} ชิ้น · " + (j.Status switch
                {
                    "Pending" => "รอหยิบ", "InProgress" => "กำลังหยิบ", "PartiallyPicked" => "หยิบไม่ครบ", "Picked" => "หยิบครบ", _ => "ยกเลิก",
                }),
            },
        });
        return Json(new { id = s.Id, head = Row(s), use, jobs });
    }

    [HttpGet("Options")]
    public async Task<IActionResult> Options(string kind, CancellationToken ct)
    {
        kind = K(kind);
        var all = await _repo.For(TenantId).ListAsync(kind, Wh, null, ct);
        return Json(all.Where(s => s.IsActive).Select(s => new { id = s.Id, code = s.Code, name = s.Name, isDefault = s.IsDefault, v = Settings(kind, s.SettingsJson) }));
    }

    public sealed record UseBody(Guid? OwnerId, Guid? ChannelId, string? Pkind, string? Code);
    public sealed record HeadBody(string? Code, string? Name, bool Active, bool IsDefault, string? Note, JsonElement V);
    public sealed record SaveBody(Guid? Id, string Kind, HeadBody Head, List<UseBody>? Use);

    [HttpPost("Save")]
    [RequirePermission("OUTBOUND.ORDERS", PermissionAction.Edit)]
    public async Task<IActionResult> Save([FromBody] SaveBody b, CancellationToken ct)
    {
        if (Wh == Guid.Empty) return BadRequest(new { error = "เลือกคลังก่อน" });
        var kind = K(b.Kind);
        var repo = _repo.For(TenantId);
        var code = (b.Head.Code ?? "").Trim().ToUpperInvariant();
        var name = (b.Head.Name ?? "").Trim();
        if (code.Length == 0 || name.Length == 0) return BadRequest(new { error = "กรอกรหัสและชื่อกลยุทธ์" });
        if (code.Length > 20) return BadRequest(new { error = "รหัสยาวได้ไม่เกิน 20 ตัว" });
        if (b.Id is null && await repo.CodeExistsAsync(kind, code, null, ct)) return BadRequest(new { error = $"มีรหัส {code} อยู่แล้ว" });

        // Settings: round-trip through the typed class so only known options are stored.
        var raw = b.Head.V.ValueKind == JsonValueKind.Object ? b.Head.V.GetRawText() : "{}";
        var json = kind switch
        {
            "alloc" => StrategyJson.Write(StrategyJson.Read<AllocStrategySettings>(raw)),
            "put" => StrategyJson.Write(Clean(StrategyJson.Read<PutStrategySettings>(raw))),
            _ => StrategyJson.Write(StrategyJson.Read<PickStrategySettings>(raw)),
        };
        if (kind == "put" && StrategyJson.Read<PutStrategySettings>(json).Steps.Count == 0) return BadRequest(new { error = "เปิดใช้อย่างน้อย 1 แบบช่อง" });

        var use = new List<StrategyAssignmentRow>();
        foreach (var u in b.Use ?? new())
        {
            var a = new StrategyAssignmentRow { OwnerId = u.OwnerId, ChannelId = u.ChannelId };
            var c = (u.Code ?? "").Trim();
            if (u.Pkind == "product" && c.Length > 0)
            {
                a.ProductId = await repo.FindProductAsync(c, ct);
                if (a.ProductId is null) return BadRequest(new { error = $"ไม่พบสินค้า {c}" });
            }
            else if (u.Pkind == "category" && c.Length > 0)
            {
                a.CategoryId = await repo.FindCategoryAsync(c, ct);
                if (a.CategoryId is null) return BadRequest(new { error = $"ไม่พบหมวด {c}" });
            }
            if (kind == "put" && a.ChannelId is not null)
                return BadRequest(new { error = "กลยุทธ์จัดเก็บผูกได้ระดับ Storer / สินค้า / หมวด (ของเข้าคลังไม่มีช่องทางขาย)" });
            if (kind == "pick" && (a.ProductId is not null || a.CategoryId is not null))
                return BadRequest(new { error = "กลยุทธ์การหยิบผูกได้ระดับ Storer / ช่องทาง (งานหยิบเป็นทั้งออเดอร์)" });
            if (a.IsWarehouseDefault) return BadRequest(new { error = "เงื่อนไขว่างทั้งแถว ถ้าต้องการใช้กับทั้งคลังให้ติ๊ก “ใช้เป็นค่าเริ่มต้นของคลังนี้”" });
            use.Add(a);
        }
        if (b.Head.IsDefault) use.Add(new StrategyAssignmentRow());
        var dup = use.GroupBy(a => (a.OwnerId, a.ChannelId, a.ProductId, a.CategoryId)).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null) return BadRequest(new { error = "มีเงื่อนไขซ้ำกัน" });

        // One strategy per exact scope in a warehouse: tell which strategy already holds it (the default moves over).
        var taken = await repo.GetBindingsAsync(kind, Wh, ct);
        foreach (var a in use.Where(a => !a.IsWarehouseDefault))
        {
            var other = taken.FirstOrDefault(t => t.StrategyId != b.Id && t.OwnerId == a.OwnerId && t.ChannelId == a.ChannelId
                && t.ProductId == a.ProductId && t.CategoryId == a.CategoryId);
            if (other is not null) return BadRequest(new { error = $"เงื่อนไขนี้ผูกกับ {other.Code} อยู่แล้ว เอาออกจากกลยุทธ์นั้นก่อน" });
        }
        try
        {
            var id = await repo.SaveAsync(new StrategyRow
            {
                Id = b.Id ?? Guid.Empty, Kind = kind, Code = code, Name = name, Note = string.IsNullOrWhiteSpace(b.Head.Note) ? null : b.Head.Note.Trim(),
                IsActive = b.Head.Active, SettingsJson = json,
            }, Wh, use, _user.UserId, ct, moveDefault: b.Head.IsDefault);
            return Json(new { id });
        }
        catch (InvalidOperationException e) { return BadRequest(new { error = e.Message }); }
    }

    // Putaway settings: only known bin kinds, in order, no duplicates; numbers in range.
    private static PutStrategySettings Clean(PutStrategySettings v)
    {
        v.Steps = (v.Steps ?? new()).Where(k => k is "same" or "empty" or "mixed").Distinct().ToList();
        v.Pickface = v.Pickface is "first" or "never" ? v.Pickface : "last";
        v.Tie = v.Tie is "sequence" or "code" ? v.Tie : "rank";
        v.LateHours = Math.Clamp(v.LateHours, 1, 168);
        v.Alts = Math.Clamp(v.Alts, 0, 5);
        return v;
    }
}
