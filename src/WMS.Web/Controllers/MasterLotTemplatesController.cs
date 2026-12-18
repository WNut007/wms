using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Audit;
using WMS.DAL.Repositories.Master;
using WMS.DAL.Repositories.Master.Skus;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Lot attribute templates (mockups lot-attributes 2 + 4): list -> pane with the Lot 1-10 field grid.
// A template can belong to one Storer (OwnerId) or be shared; "Storer default" = the Owner-level InventoryPolicies row.
[Authorize]
[Route("Master/LotTemplates")]
[RequirePermission("MASTER.PRODUCTS", PermissionAction.View)]
[AutoValidateAntiforgeryToken]
public sealed class MasterLotTemplatesController : Controller
{
    private readonly ILotAttributeRepositoryFactory _lots;
    private readonly ISkuRepositoryFactory _skus;
    private readonly IChangeLogRepositoryFactory _audit;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public MasterLotTemplatesController(ILotAttributeRepositoryFactory lots, ISkuRepositoryFactory skus,
        IChangeLogRepositoryFactory audit, ITenantContext tenant, ICurrentUser user)
    {
        _lots = lots; _skus = skus; _audit = audit; _tenant = tenant; _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewBag.Owners = (await _skus.For(TenantId).GetLookupsAsync(ct)).Owners;
        return View("~/Views/Master/LotTemplates.cshtml");
    }

    public sealed record TemplateListRow(Guid Id, string Code, string Name, Guid? OwnerId, string? OwnerCode, bool IsActive,
        int FieldCount, int RequiredCount, int OutboundCount, int SkuCount, int StorerDefaultCount, string FieldSummary);

    // Templates are a handful per tenant: one query, filter + page in memory.
    [HttpGet("Data")]
    public async Task<IActionResult> Data(string? q, Guid? owner, bool shared = false, string? status = null, int page = 1, int size = 50,
        CancellationToken ct = default)
    {
        var all = await _lots.For(TenantId).ListTemplatesAsync(ct);
        IEnumerable<LotAttributeTemplateRow> f = all;
        if (!string.IsNullOrWhiteSpace(q))
        {
            var t = q.Trim();
            f = f.Where(x => x.Code.Contains(t, StringComparison.OrdinalIgnoreCase) || x.Name.Contains(t, StringComparison.OrdinalIgnoreCase)
                             || x.Fields.Any(y => y.Label.Contains(t, StringComparison.OrdinalIgnoreCase)));
        }
        if (shared) f = f.Where(x => x.OwnerId is null);
        else if (owner is { } o) f = f.Where(x => x.OwnerId == o || x.OwnerId is null);
        if (status == "Active") f = f.Where(x => x.IsActive); else if (status == "Inactive") f = f.Where(x => !x.IsActive);
        var list = f.ToList();
        size = Math.Clamp(size, 10, 200); page = Math.Max(1, page);
        var items = list.Skip((page - 1) * size).Take(size).Select(x =>
        {
            var on = x.Fields.Where(y => y.Mode != "Hidden").ToList();
            return new TemplateListRow(x.Id, x.Code, x.Name, x.OwnerId, x.OwnerCode, x.IsActive, on.Count, on.Count(y => y.Mode == "Required"),
                on.Count(y => y.OutboundMode != "Hidden"), x.SkuCount, x.StorerDefaultCount, string.Join(" · ", on.Select(y => y.Label)));
        });
        return Json(new { items, total = list.Count, page, pageSize = size, totalPages = Math.Max(1, (list.Count + size - 1) / size) });
    }

    [HttpGet("Get/{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var repo = _lots.For(TenantId);
        var t = await repo.GetTemplateAsync(id, ct);
        if (t is null) return NotFound();
        var isDefault = t.OwnerId is { } o && await repo.GetOwnerDefaultAsync(o, ct) == id;
        return Json(new { template = t, isOwnerDefault = isDefault });
    }

    [HttpGet("History/{id:guid}")]
    public async Task<IActionResult> History(Guid id, CancellationToken ct) =>
        Json(await _audit.For(TenantId).SearchAsync(new ChangeLogFilter(
            EntityType: "master.LotAttributeTemplates", EntityId: id.ToString().ToUpperInvariant(), IncludeChildren: true, PageSize: 100), ct));

    public sealed class TemplateSave
    {
        public Guid? Id { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public bool IsActive { get; set; } = true;
        public Guid? OwnerId { get; set; }
        public bool OwnerDefault { get; set; }
        public List<LotAttributeFieldRow> Fields { get; set; } = new();
    }

    [HttpPost("Save")]
    [RequirePermission("MASTER.PRODUCTS", PermissionAction.Edit)]
    public async Task<IActionResult> Save([FromBody] TemplateSave body, CancellationToken ct)
    {
        try
        {
            foreach (var f in body.Fields)
            {
                if (f.FieldKey is "ExpiryDate" or "ManufactureDate") f.DataType = "Date";
                if (f.Mode == "Hidden") f.OutboundMode = "Hidden";
                if (f.DataType == "List" && string.IsNullOrWhiteSpace(f.ListValues))
                    throw new ArgumentException($"{f.Label}: ใส่ตัวเลือกของรายการ (คั่นด้วย |)");
                if (f.MaxLength is { } m && (m < 1 || m > 100)) throw new ArgumentException($"{f.Label}: ความยาวสูงสุดต้องอยู่ระหว่าง 1-100");
            }
            var repo = _lots.For(TenantId);
            var row = new LotAttributeTemplateRow
            {
                Id = body.Id ?? Guid.Empty, Code = body.Code, Name = body.Name, Description = body.Description,
                IsActive = body.IsActive, OwnerId = body.OwnerId, Fields = body.Fields,
            };
            var id = await repo.SaveTemplateAsync(row, _user.UserId, ct);
            if (body.OwnerId is { } o)
            {
                var cur = await repo.GetOwnerDefaultAsync(o, ct);
                if (body.OwnerDefault && cur != id) await repo.SetOwnerDefaultAsync(o, id, _user.UserId, ct);
                else if (!body.OwnerDefault && cur == id) await repo.SetOwnerDefaultAsync(o, null, _user.UserId, ct);
            }
            return Json(new { id });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number is 2627 or 2601)
        {
            return BadRequest(new { error = $"รหัสแม่แบบ {body.Code} มีอยู่แล้ว" });
        }
    }

    [HttpPost("Delete/{id:guid}")]
    [RequirePermission("MASTER.PRODUCTS", PermissionAction.Delete)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct) =>
        await _lots.For(TenantId).DeleteTemplateAsync(id, ct) ? Json(new { ok = true })
            : BadRequest(new { error = "แม่แบบนี้มี Storer หรือ SKU ใช้อยู่ ลบไม่ได้ ให้ระงับแทน" });
}
