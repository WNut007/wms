using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Strategies.Outbound;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Audit;
using WMS.DAL.Repositories.Master;
using WMS.DAL.Repositories.Master.Policies;
using WMS.DAL.Repositories.Outbound.Docs;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// Stock policy overview (menu นโยบายสต็อก): every master.InventoryPolicies scope in one list
// (company default -> Storer -> SKU), each value shown with the value that really applies and where it comes from.
// Rotation + min shelf life are only a fallback: an Allocation Strategy bound in the warehouse wins (shown beside them).
// Row key: "d" = company default, "o~{owner}", "p~{product}", "op~{owner}~{product}".
[Authorize]
[Route("Master/StockPolicy")]
[RequirePermission("MASTER.PRODUCTS", PermissionAction.View)]
[AutoValidateAntiforgeryToken]
public sealed class MasterStockPolicyController : Controller
{
    private readonly IPolicyDeskRepositoryFactory _desk;
    private readonly IInventoryPolicyRepositoryFactory _pol;
    private readonly ILotAttributeRepositoryFactory _lots;
    private readonly IStrategyRepositoryFactory _strat;
    private readonly IChangeLogRepositoryFactory _audit;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public MasterStockPolicyController(IPolicyDeskRepositoryFactory desk, IInventoryPolicyRepositoryFactory pol, ILotAttributeRepositoryFactory lots,
        IStrategyRepositoryFactory strat, IChangeLogRepositoryFactory audit, ITenantContext tenant, ICurrentUser user)
    {
        _desk = desk; _pol = pol; _lots = lots; _strat = strat; _audit = audit; _tenant = tenant; _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var t = await _lots.For(TenantId).ListTemplatesAsync(ct);
        ViewBag.Templates = t.Where(x => x.IsActive).Select(x => new { id = x.Id, code = x.Code, name = x.Name, ownerId = x.OwnerId }).ToList();
        ViewBag.WarehouseCode = User.FindFirst(WmsClaimTypes.WarehouseCode)?.Value;
        return View("~/Views/Master/StockPolicy.cshtml");
    }

    private static string Key(PolicyScopeRow r) => r.Level switch
    {
        0 => "d", 1 => "o~" + r.OwnerId, 2 => "p~" + r.ProductId, _ => "op~" + r.OwnerId + "~" + r.ProductId,
    };

    // Rows that sit above r, most specific first (r itself excluded).
    private static List<InventoryPolicyRow> Parents(PolicyScopeRow r, IReadOnlyList<PolicyScopeRow> all)
    {
        var dflt = all.First(x => x.Level == 0);
        var owner = r.Level == 3 ? r.OwnerId : r.Level == 2 ? r.ProductOwnerId : null;
        var l = new List<InventoryPolicyRow>();
        if (r.Level == 3) l.AddRange(all.Where(x => x.Level == 2 && x.ProductId == r.ProductId));
        if (owner is { } o) l.AddRange(all.Where(x => x.Level == 1 && x.OwnerId == o));
        if (r.Level > 0) l.Add(dflt);
        return l;
    }

    private static string From(PolicyScopeRow r) => r.Level switch { 0 => "", 1 => "ทั้งบริษัท", 2 => "Storer " + r.ProductOwnerCode, _ => "SKU / Storer" };

    private sealed record Ctx(IReadOnlyList<PolicyScopeRow> All, IReadOnlyList<StrategyBinding> Binds, IReadOnlyDictionary<Guid, Guid?> Cats);

    private async Task<Ctx> LoadAsync(CancellationToken ct)
    {
        var all = await _desk.For(TenantId).ListAsync(ct);
        IReadOnlyList<StrategyBinding> binds = Array.Empty<StrategyBinding>();
        IReadOnlyDictionary<Guid, Guid?> cats = new Dictionary<Guid, Guid?>();
        if (_user.WarehouseId is { } wh)
        {
            var s = _strat.For(TenantId);
            binds = await s.GetBindingsAsync("alloc", wh, ct);
            var pids = all.Where(x => x.ProductId is not null).Select(x => x.ProductId!.Value).Distinct().ToList();
            if (pids.Count > 0 && binds.Any(b => b.CategoryId is not null)) cats = await s.GetProductCategoriesAsync(pids, ct);
        }
        return new Ctx(all, binds, cats);
    }

    private static ResolvedStrategy<AllocStrategySettings>? Alloc(PolicyScopeRow r, Ctx c)
    {
        var owner = r.Level == 3 ? r.OwnerId : r.Level == 2 ? r.ProductOwnerId : r.OwnerId;
        return StrategyMatcher.ToResolved<AllocStrategySettings>(StrategyMatcher.Best(c.Binds, owner, null, r.ProductId,
            r.ProductId is { } p ? c.Cats.GetValueOrDefault(p) : null));
    }

    private static object Item(PolicyScopeRow r, Ctx c)
    {
        var up = EffectiveInventoryPolicy.Merge(Parents(r, c.All));
        var eff = EffectiveInventoryPolicy.Merge(Parents(r, c.All).Prepend(r));
        var st = Alloc(r, c);
        string lotCode(Guid? id) => id is null ? "" : c.All.FirstOrDefault(x => x.LotAttributeTemplateId == id)?.LotAttributeTemplateCode ?? "";
        return new
        {
            id = Key(r), level = r.Level, has = r.Id != Guid.Empty,
            code = r.Level == 0 ? "ทั้งบริษัท" : r.Level == 1 ? r.OwnerCode : r.ProductCode,
            name = r.Level == 0 ? "ค่าตั้งต้นของทุก Storer และ SKU" : r.Level == 1 ? r.OwnerName : r.ProductName,
            owner = r.Level >= 2 ? (r.Level == 3 ? r.OwnerCode : r.ProductOwnerCode) : null,
            rot = new { v = eff.AllocationStrategy, own = r.AllocationStrategy is not null },
            shelf = new { v = eff.MinRemainingShelfLifeDays, own = r.MinRemainingShelfLifeDays is not null },
            lot = new { v = lotCode(eff.LotAttributeTemplateId), own = r.LotAttributeTemplateId is not null },
            sIn = new { v = eff.Serial.Inbound, own = r.SerialInbound is not null },
            sOut = new { v = eff.Serial.Outbound, own = r.SerialOutbound is not null },
            sChk = new { v = eff.Serial.Check, own = r.SerialCheck is not null },
            strat = st is null ? null : new { code = st.Code, rot = st.Settings.Rotation.ToUpperInvariant(), shelf = st.Settings.ShelfDays },
            from = From(r), serial = eff.Serial.Any, fefo = (st?.Settings.Rotation ?? eff.AllocationStrategy).Equals("fefo", StringComparison.OrdinalIgnoreCase),
            shelfOn = (st?.Settings.ShelfDays ?? eff.MinRemainingShelfLifeDays) > 0,
            at = r.Id == Guid.Empty ? (DateTime?)null : r.UpdatedAt, by = r.Id == Guid.Empty ? null : r.UpdatedByName,
            upLot = lotCode(up.LotAttributeTemplateId),
        };
    }

    [HttpGet("Data")]
    public async Task<IActionResult> Data(string? tab, string? q, int page = 1, int size = 50, CancellationToken ct = default)
    {
        var c = await LoadAsync(ct);
        var items = c.All.Select(r => (r, i: (dynamic)Item(r, c))).ToList();
        IEnumerable<(PolicyScopeRow r, dynamic i)> f = items;
        if (!string.IsNullOrWhiteSpace(q))
        {
            var t = q.Trim();
            bool Has(string? s) => s?.Contains(t, StringComparison.OrdinalIgnoreCase) == true;
            f = f.Where(x => Has(x.r.OwnerCode) || Has(x.r.OwnerName) || Has(x.r.ProductCode) || Has(x.r.ProductName) || Has(x.r.ProductOwnerCode));
        }
        var counts = new[]
        {
            new { status = "all", count = f.Count() },
            new { status = "storer", count = f.Count(x => x.r.Level <= 1) },
            new { status = "sku", count = f.Count(x => x.r.Level >= 2) },
            new { status = "serial", count = f.Count(x => (bool)x.i.serial) },
            new { status = "fefo", count = f.Count(x => (bool)x.i.fefo || (bool)x.i.shelfOn) },
        };
        f = tab switch
        {
            "storer" => f.Where(x => x.r.Level <= 1), "sku" => f.Where(x => x.r.Level >= 2),
            "serial" => f.Where(x => (bool)x.i.serial), "fefo" => f.Where(x => (bool)x.i.fefo || (bool)x.i.shelfOn), _ => f,
        };
        var list = f.Select(x => (object)x.i).ToList();
        size = Math.Clamp(size, 10, 200); page = Math.Max(1, page);
        return Json(new { items = list.Skip((page - 1) * size).Take(size), total = list.Count, page, pageSize = size,
            totalPages = Math.Max(1, (list.Count + size - 1) / size), counts });
    }

    private static PolicyScopeRow? Find(string key, IReadOnlyList<PolicyScopeRow> all)
    {
        var p = key.Split('~');
        Guid G(int i) => p.Length > i && Guid.TryParse(p[i], out var g) ? g : Guid.Empty;
        return p[0] switch
        {
            "d" => all.First(x => x.Level == 0),
            "o" => all.FirstOrDefault(x => x.Level == 1 && x.OwnerId == G(1)),
            "p" => all.FirstOrDefault(x => x.Level == 2 && x.ProductId == G(1)),
            "op" => all.FirstOrDefault(x => x.Level == 3 && x.OwnerId == G(1) && x.ProductId == G(2)),
            _ => null,
        };
    }

    [HttpGet("Get/{key}")]
    public async Task<IActionResult> Get(string key, CancellationToken ct)
    {
        var c = await LoadAsync(ct);
        var r = Find(key, c.All);
        if (r is null && key.StartsWith("p~") && Guid.TryParse(key[2..], out var pid) && await _desk.For(TenantId).GetProductAsync(pid, ct) is { } pr)
            r = new PolicyScopeRow { Level = 2, ProductId = pr.Id, ProductCode = pr.Code, ProductName = pr.Name, ProductOwnerId = pr.OwnerId, ProductOwnerCode = pr.OwnerCode, IsActive = true };
        if (r is null) return NotFound();
        var up = EffectiveInventoryPolicy.Merge(Parents(r, c.All));
        var st = Alloc(r, c);
        var desk = _desk.For(TenantId);
        var qty = r.Level == 1 ? await _pol.For(TenantId).OwnerStockQtyAsync(r.OwnerId!.Value, ct)
            : r.Level >= 2 ? await desk.ProductStockQtyAsync(r.ProductId, ct) : (decimal?)null;
        return Json(new
        {
            item = Item(r, c), row = r, ownerScope = r.Level == 1 ? r.OwnerId : r.Level == 2 ? r.ProductOwnerId : r.OwnerId,
            up = new
            {
                rotation = up.AllocationStrategy, shelf = up.MinRemainingShelfLifeDays, lotTpl = up.LotAttributeTemplateId,
                serial = up.Serial, from = From(r),
            },
            strat = st is null ? null : new { id = st.Id, code = st.Code, name = st.Name, rot = st.Settings.Rotation.ToUpperInvariant(), shelf = st.Settings.ShelfDays },
            stock = qty,
        });
    }

    [HttpGet("History/{key}")]
    public async Task<IActionResult> History(string key, CancellationToken ct)
    {
        var all = await _desk.For(TenantId).ListAsync(ct);
        if (Find(key, all) is not { } row || row.Id == Guid.Empty) return Json(Array.Empty<object>());
        var id = row.Id;
        return Json(await _audit.For(TenantId).SearchAsync(new ChangeLogFilter(
            EntityType: "master.InventoryPolicies", EntityId: id.ToString().ToUpperInvariant(), IncludeChildren: false, PageSize: 100), ct));
    }

    public sealed class PolicySave : InventoryPolicyRow
    {
        public string? Key { get; set; }
        public string? ProductCode { get; set; }
    }

    private static string? Pick(string? v, params string[] ok)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        if (!ok.Contains(v)) throw new ArgumentException("ค่าไม่ถูกต้อง: " + v);
        return v;
    }

    [HttpPost("Save")]
    [RequirePermission("MASTER.PRODUCTS", PermissionAction.Edit)]
    public async Task<IActionResult> Save([FromBody] PolicySave b, CancellationToken ct)
    {
        try
        {
            var desk = _desk.For(TenantId);
            var all = await desk.ListAsync(ct);
            PolicyScopeRow? r;
            if (string.IsNullOrWhiteSpace(b.Key))
            {
                if (string.IsNullOrWhiteSpace(b.ProductCode)) throw new ArgumentException("ใส่รหัส SKU");
                var prod = await desk.FindProductAsync(b.ProductCode, ct) ?? throw new ArgumentException($"ไม่พบ SKU {b.ProductCode.Trim()}");
                if (all.Any(x => x.Level == 2 && x.ProductId == prod.Id)) throw new ArgumentException($"SKU {prod.Code} มีนโยบายอยู่แล้ว · เปิดจากรายการเพื่อแก้");
                r = new PolicyScopeRow { Level = 2, ProductId = prod.Id, ProductCode = prod.Code, ProductOwnerId = prod.OwnerId, ProductOwnerCode = prod.OwnerCode, IsActive = true };
            }
            else r = Find(b.Key, all) ?? throw new ArgumentException("ไม่พบขอบเขตนี้ · โหลดรายการใหม่");

            var v = new InventoryPolicyRow
            {
                AllocationStrategy = Pick(b.AllocationStrategy, "FIFO", "FEFO"),
                MinRemainingShelfLifeDays = b.MinRemainingShelfLifeDays,
                LotAttributeTemplateId = b.LotAttributeTemplateId,
                SerialInbound = Pick(b.SerialInbound, "None", "Optional", "Required"),
                SerialOutbound = Pick(b.SerialOutbound, "None", "Pick", "Pack", "PickPack"),
                SerialCheck = Pick(b.SerialCheck, "None", "Warn", "Strict"),
                SerialPerLevel = Pick(b.SerialPerLevel, "Base", "Case"),
                SerialCheckLocation = b.SerialCheckLocation, SerialCheckLot = b.SerialCheckLot,
                SerialPattern = b.SerialPattern, SerialMinLen = b.SerialMinLen, SerialMaxLen = b.SerialMaxLen,
                SerialNormalize = b.SerialNormalize, SerialAllowPaste = b.SerialAllowPaste,
                IsActive = true,
            };
            if (v.MinRemainingShelfLifeDays is { } d && (d < 0 || d > 3650)) throw new ArgumentException("อายุคงเหลือขั้นต่ำต้องอยู่ระหว่าง 0-3650 วัน");
            if (v.SerialMinLen is { } mn && v.SerialMaxLen is { } mx && mn > mx) throw new ArgumentException("ความยาว Serial ต่ำสุดมากกว่าสูงสุด");
            if (!string.IsNullOrWhiteSpace(v.SerialPattern))
            {
                try { _ = new System.Text.RegularExpressions.Regex(v.SerialPattern); }
                catch (ArgumentException) { throw new ArgumentException("รูปแบบ Serial (regex) ไม่ถูกต้อง"); }
            }
            var owner = r.Level == 1 ? r.OwnerId : r.Level == 2 ? r.ProductOwnerId : r.OwnerId;
            if (v.LotAttributeTemplateId is { } tid)
            {
                var t = (await _lots.For(TenantId).ListTemplatesAsync(ct)).FirstOrDefault(x => x.Id == tid)
                        ?? throw new ArgumentException("ไม่พบแม่แบบ Lot");
                if (t.OwnerId is { } to && (r.Level == 0 || to != owner)) throw new ArgumentException($"แม่แบบ {t.Code} เป็นของ Storer {t.OwnerCode} ใช้กับขอบเขตนี้ไม่ได้");
            }
            if (r.Level == 0)
            {
                // the company default always has a full set: blanks fall back to the system defaults
                v.AllocationStrategy ??= "FIFO"; v.MinRemainingShelfLifeDays ??= 0;
            }

            // Turning on Required receive or Strict check while stock is on hand: ask what to do with units that have no serial yet.
            var parents = Parents(r, all);
            var was = EffectiveInventoryPolicy.Merge(parents.Prepend(r)).Serial;
            var now = EffectiveInventoryPolicy.Merge(parents.Prepend(new PolicyScopeRow
            {
                OwnerId = r.OwnerId, ProductId = r.ProductId, IsActive = true, SerialInbound = v.SerialInbound, SerialCheck = v.SerialCheck,
            })).Serial;
            var tightened = (now.Inbound == "Required" && was.Inbound != "Required") || (now.Check == "Strict" && was.Check != "Strict");
            var leg = Pick(b.SerialLegacy, "Scan", "Exempt");
            if (tightened && leg is null)
            {
                var qty = r.Level == 1 ? await _pol.For(TenantId).OwnerStockQtyAsync(r.OwnerId!.Value, ct) : await desk.ProductStockQtyAsync(r.ProductId, ct);
                if (qty > 0) return Conflict(new { confirm = "serialLegacy", qty });
            }
            v.SerialLegacy = now.Inbound == "Required" || now.Check == "Strict" ? leg ?? r.SerialLegacy : null;
            if (v.SerialCheck is not ("Warn" or "Strict")) { v.SerialCheckLocation = null; v.SerialCheckLot = null; }

            await desk.SaveAsync(r.Level is 1 or 3 ? r.OwnerId : null, r.ProductId, v, _user.UserId, ct);
            return Json(new { id = Key(r) });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return BadRequest(new { error = ex.Message });
        }
    }
}
