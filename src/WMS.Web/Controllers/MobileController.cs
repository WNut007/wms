using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Inbound;
using WMS.BLL.Services.Inventory;
using WMS.Common.Auth;
using WMS.Common.Inventory;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Mobile;

namespace WMS.Web.Controllers;

// Scan app /M (real): home with live counts, Locate (any scan -> where is it), Putaway (LPN / loose stock from the
// receiving zone to a suggested storage bin, confirmed by scanning the bin). Writes use the same services as the
// desktop (IStockMoveService for LPNs, IPutawayService for loose stock) so the ledger and history read the same.
//   GET /M  /M/Locate  /M/Put                       pages
//   GET /M/Api/Home  /M/Api/Scan?code=  /M/Api/Locate?code=  /M/Api/Put  /M/Api/Put/Item?code=
//   POST /M/Api/Put/Do { lpn | stock, qty, to }
[Authorize]
[Route("M")]
public sealed class MobileController : Controller
{
    private readonly IMobileScanRepositoryFactory _repo;
    private readonly IStockMoveService _moves;
    private readonly IPutawayService _put;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public MobileController(IMobileScanRepositoryFactory repo, IStockMoveService moves, IPutawayService put, ITenantContext tenant, ICurrentUser user)
    { _repo = repo; _moves = moves; _put = put; _tenant = tenant; _user = user; }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private Guid Wh => _user.WarehouseId ?? throw new ArgumentException("ยังไม่ได้เลือกคลัง");
    private IMobileScanRepository Repo => _repo.For(TenantId);
    private static string Up(string? s) => (s ?? "").Trim().ToUpperInvariant();

    [HttpGet("")] public IActionResult Index() => View("~/Views/M/Index.cshtml");
    [HttpGet("Locate")] public IActionResult Locate() => View("~/Views/M/Locate.cshtml");
    [HttpGet("Put")] public IActionResult Put() => View("~/Views/M/Put.cshtml");

    private async Task<IActionResult> Run(Func<Task<object>> f)
    {
        try { return Json(await f()); }
        catch (ArgumentException e) { return BadRequest(new { error = e.Message }); }
        catch (InvalidOperationException e) { return BadRequest(new { error = InventoryFlowController.Th(e.Message) }); }
    }

    [HttpGet("Api/Home")]
    public Task<IActionResult> Home(CancellationToken ct) => Run(async () => await Repo.HomeAsync(Wh, ct));

    [HttpGet("Api/Scan")]
    public Task<IActionResult> Scan(string? code, CancellationToken ct) => Run(async () =>
    {
        var hits = await Repo.ResolveAsync(Wh, Up(code), ct);
        return new { hits = hits.Select(h => new { kind = h.Kind, id = h.Id, code = h.Code, name = h.Name }) };
    });

    private static object Row(MStockRow r) => new
    {
        stock = r.StockId, qty = r.OnHand, alloc = r.Allocated, loc = r.LocationCode, locId = r.LocationId, zone = r.ZoneName, ztype = r.ZoneType,
        sku = r.ProductCode, skuId = r.ProductId, name = r.ProductName, owner = r.OwnerCode, uom = r.UomCode,
        lot = r.LotNumber, exp = r.ExpiryDate?.ToString("dd/MM/yy"), hold = r.LotStatus is not null and not "Active" || r.PalletStatus is not null and not "Active",
        lpn = r.PalletNumber, lpnId = r.PalletId, mins = (int)(DateTime.UtcNow - r.Since).TotalMinutes,
    };

    // Locate: what is this code, and where is the stock. SKU -> all bins (FEFO order); bin / LPN -> what is on it.
    [HttpGet("Api/Locate")]
    public Task<IActionResult> LocateData(string? code, CancellationToken ct) => Run(async () =>
    {
        var repo = Repo;
        var hits = await repo.ResolveAsync(Wh, Up(code), ct);
        if (hits.Count == 0) throw new ArgumentException($"ไม่พบ {code} ในคลังนี้ (ตำแหน่ง LPN SKU หรือบาร์โค้ด)");
        var h = hits.FirstOrDefault(x => x.Kind == "loc") ?? hits.FirstOrDefault(x => x.Kind == "lpn") ?? hits[0];
        var rows = h.Kind switch
        {
            "loc" => await repo.StockAsync(Wh, null, h.Id, null, ct),
            "lpn" => await repo.StockAsync(Wh, null, null, h.Id, ct),
            _ => (await Task.WhenAll(hits.Where(x => x.Kind == "sku").Select(x => x.Id).Distinct().Select(id => _repo.For(TenantId).StockAsync(Wh, id, null, null, ct)))).SelectMany(x => x).ToList(),
        };
        return new { kind = h.Kind, code = h.Code, name = h.Name, skus = hits.Count(x => x.Kind == "sku"), rows = rows.Select(Row) };
    });

    // Putaway queue: one card per LPN (or per loose stock row) still in a receiving / staging zone.
    [HttpGet("Api/Put")]
    public Task<IActionResult> PutQueue(CancellationToken ct) => Run(async () =>
    {
        var rows = await Repo.PutQueueAsync(Wh, ct);
        return new
        {
            items = rows.GroupBy(r => r.PalletId?.ToString() ?? r.StockId.ToString()).Select(g =>
            {
                var f = g.First();
                return new { key = f.PalletNumber ?? f.ProductCode, lpn = f.PalletNumber, lpnId = f.PalletId, stock = f.PalletId is null ? f.StockId : (Guid?)null,
                    sku = g.Select(x => x.ProductCode).Distinct().Count() == 1 ? f.ProductCode : null, skus = g.Select(x => x.ProductCode).Distinct().Count(),
                    name = f.ProductName, qty = g.Sum(x => x.OnHand), uom = f.UomCode, loc = f.LocationCode, mins = (int)(DateTime.UtcNow - g.Min(x => x.Since)).TotalMinutes };
            }),
        };
    });

    // One putaway task: an LPN (all its stock) or one loose stock row, with up to 3 suggested bins.
    [HttpGet("Api/Put/Item")]
    public Task<IActionResult> PutItem(string? code, Guid? stock, CancellationToken ct) => Run(async () =>
    {
        var repo = Repo;
        var queue = await repo.PutQueueAsync(Wh, ct);
        List<MStockRow> rows;
        if (stock is { } sid) rows = queue.Where(r => r.StockId == sid).ToList();
        else
        {
            var c = Up(code);
            rows = queue.Where(r => r.PalletNumber == c).ToList();
            if (rows.Count == 0)
            {
                var skus = (await repo.ResolveAsync(Wh, c, ct)).Where(h => h.Kind == "sku").Select(h => h.Id).ToHashSet();
                rows = queue.Where(r => r.PalletId is null && skus.Contains(r.ProductId)).Take(1).ToList();
            }
        }
        if (rows.Count == 0) throw new ArgumentException($"{(stock is null ? code : "รายการนี้")} ไม่ได้รอจัดเก็บ (ต้องอยู่ในโซนรับเข้า)");
        var f = rows[0];
        var sug = await repo.SuggestAsync(Wh, f.ProductId, f.LocationId, f.PalletId is not null, 3, ct);
        return new
        {
            lpn = f.PalletNumber, lpnId = f.PalletId, stock = f.PalletId is null ? f.StockId : (Guid?)null, from = f.LocationCode,
            rows = rows.Select(Row),
            suggest = sug.Select(s => new { id = s.LocationId, code = s.Code, zone = s.ZoneName,
                why = s.SameSku > 0 ? "SKU เดียวกันอยู่ที่นี่" : s.Empty ? "ช่องว่าง" : $"มีของอื่น {s.Items} รายการ" }),
        };
    });

    public sealed record PutBody(Guid? Lpn, Guid? Stock, decimal? Qty, string? To);

    [HttpPost("Api/Put/Do")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> PutDo([FromBody] PutBody b, CancellationToken ct) => Run(async () =>
    {
        var repo = Repo;
        var to = (await repo.ResolveAsync(Wh, Up(b.To), ct)).FirstOrDefault(h => h.Kind == "loc") ?? throw new ArgumentException($"ไม่พบตำแหน่ง {b.To}");
        var queue = await repo.PutQueueAsync(Wh, ct);
        if (b.Lpn is { } p)
        {
            if (!queue.Any(r => r.PalletId == p)) throw new ArgumentException("LPN นี้ไม่ได้รอจัดเก็บแล้ว");
            var n = await _moves.MoveLpnAsync(TenantId, p, to.Id, "จัดเก็บ (แอปสแกน)", _user.UserId, ct, "Putaway");
            return new { done = n, to = to.Code };
        }
        var s = queue.FirstOrDefault(r => r.StockId == b.Stock) ?? throw new ArgumentException("รายการนี้ไม่ได้รอจัดเก็บแล้ว");
        var qty = b.Qty is > 0 ? b.Qty.Value : s.OnHand;
        if (qty > s.OnHand) throw new ArgumentException($"เก็บได้ไม่เกิน {s.OnHand:#,0.##} {s.UomCode}");
        await _put.PutawayStockAsync(TenantId, new PutawayRequest(new StockKey(s.LocationId, s.ProductId, s.LotId, s.PalletId, s.OwnerId, s.UomId), to.Id, qty), _user.UserId, ct);
        return new { done = 1, to = to.Code, qty };
    });
}
