using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Inbound;
using WMS.BLL.Services.Inventory;
using WMS.Common.Auth;
using WMS.Common.Inventory;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Inbound.Docs;
using WMS.DAL.Repositories.Mobile;

namespace WMS.Web.Controllers;

// Scan app /M (real): home with live counts, Locate (any scan -> where is it), Putaway (LPN / loose stock from the
// receiving zone to a suggested storage bin, confirmed by scanning the bin). Writes use the same services as the
// desktop (IStockMoveService for LPNs, IPutawayService for loose stock) so the ledger and history read the same.
//   GET /M  /M/Locate  /M/Put                       pages
//   GET /M/Api/Home  /M/Api/Scan?code=  /M/Api/Locate?code=  /M/Api/Put  /M/Api/Put/Item?code=
//   POST /M/Api/Put/Do { lpn | stock, qty, to }
// Receive (/M/Recv) works on the same receipt drafts as /Inbound/Receipts: the page reads PO lines / units / lot
// rules from /Inbound/Receipts/PoLines, saves each scanned line into the PO's draft (/Inbound/Receipts/Save) and
// posts it with /Inbound/Receipts/Post, so lot-template + serial checks are the desktop ones. Here only:
//   GET /M/Api/Recv/Pos?q=   open POs of this warehouse     GET /M/Api/Recv/Locs   receiving-zone locations
//   GET /M/Api/Recv/Lot?product=&lot=   an existing lot (its fields are reused, not typed again)
[Authorize]
[Route("M")]
public sealed partial class MobileController : Controller
{
    private readonly IMobileScanRepositoryFactory _repo;
    private readonly IStockMoveService _moves;
    private readonly IPutawayService _put;
    private readonly IReceiptDocRepositoryFactory _rcv;
    private readonly WMS.DAL.Repositories.Outbound.Docs.IPickWaveRepositoryFactory _waves;
    private readonly WMS.BLL.Services.Outbound.IPickTaskService _picks;
    private readonly ISerialScanService _serials;
    private readonly WMS.DAL.Repositories.Counts.ICycleCountRepositoryFactory _counts;
    private readonly WMS.BLL.Services.Counts.ICountPlanService _countSvc;
    private readonly WMS.DAL.Repositories.Counts.ICountPlanRepositoryFactory _plans;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public MobileController(IMobileScanRepositoryFactory repo, IStockMoveService moves, IPutawayService put, IReceiptDocRepositoryFactory rcv,
        WMS.DAL.Repositories.Outbound.Docs.IPickWaveRepositoryFactory waves, WMS.BLL.Services.Outbound.IPickTaskService picks, ISerialScanService serials,
        WMS.DAL.Repositories.Counts.ICycleCountRepositoryFactory counts, WMS.BLL.Services.Counts.ICountPlanService countSvc, WMS.DAL.Repositories.Counts.ICountPlanRepositoryFactory plans,
        ITenantContext tenant, ICurrentUser user)
    { _repo = repo; _moves = moves; _put = put; _rcv = rcv; _waves = waves; _picks = picks; _serials = serials; _counts = counts; _countSvc = countSvc; _plans = plans; _tenant = tenant; _user = user; }
    private Guid UserId => _user.UserId ?? throw new ArgumentException("ไม่พบผู้ใช้");

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private Guid Wh => _user.WarehouseId ?? throw new ArgumentException("ยังไม่ได้เลือกคลัง");
    private IMobileScanRepository Repo => _repo.For(TenantId);
    private static string Up(string? s) => (s ?? "").Trim().ToUpperInvariant();

    [HttpGet("")] public IActionResult Index() => View("~/Views/M/Index.cshtml");
    [HttpGet("Locate")] public IActionResult Locate() => View("~/Views/M/Locate.cshtml");
    [HttpGet("Put")] public IActionResult Put() => View("~/Views/M/Put.cshtml");
    [HttpGet("Recv")] public IActionResult Recv() => View("~/Views/M/Recv.cshtml");
    // the lot wizard mockup now lives inside Recv
    [HttpGet("RecvLot")] public IActionResult RecvLot() => RedirectPermanent("/M/Recv");

    [HttpGet("Api/Recv/Pos")]
    public Task<IActionResult> RecvPos(string? q, CancellationToken ct) => Run(async () =>
        new { wh = Wh, rows = await _rcv.For(TenantId).OpenPosAsync(null, Wh, string.IsNullOrWhiteSpace(q) ? null : q.Trim(), 100, ct) });

    [HttpGet("Api/Recv/Locs")]
    public Task<IActionResult> RecvLocs(CancellationToken ct) => Run(async () =>
        (await _rcv.For(TenantId).GetLocationsAsync(Wh, ct)).Where(l => l.ZoneType is "Receiving" or "Staging").Select(l => new { id = l.Id, code = l.Code }));

    [HttpGet("Api/Recv/Lot")]
    public Task<IActionResult> RecvLot(Guid product, string? lot, CancellationToken ct) => Run(async () =>
    {
        var l = string.IsNullOrWhiteSpace(lot) ? null : await Repo.LotAsync(product, lot.Trim(), ct);
        if (l is null) return new { found = false };
        var attrs = new Dictionary<string, string?>
        {
            ["SupplierLotNumber"] = l.SupplierLotNumber, ["Attr01"] = l.Attr01, ["Attr02"] = l.Attr02, ["Attr03"] = l.Attr03, ["Attr04"] = l.Attr04,
            ["Attr05"] = l.Attr05, ["Attr06"] = l.Attr06, ["Attr07"] = l.Attr07, ["Attr08"] = l.Attr08, ["Attr09"] = l.Attr09, ["Attr10"] = l.Attr10,
        };
        return new { found = true, lot = l.LotNumber, status = l.Status, received = l.ReceivedDate.ToString("dd/MM/yy"),
            exp = l.ExpiryDate?.ToString("yyyy-MM-dd"), mfg = l.ManufactureDate?.ToString("yyyy-MM-dd"),
            attrs = attrs.Where(kv => !string.IsNullOrEmpty(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value) };
    });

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
