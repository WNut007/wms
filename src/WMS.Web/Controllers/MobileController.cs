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
    private readonly WMS.DAL.Repositories.Outbound.Docs.IStrategyRepositoryFactory _strat;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public MobileController(IMobileScanRepositoryFactory repo, IStockMoveService moves, IPutawayService put, IReceiptDocRepositoryFactory rcv,
        WMS.DAL.Repositories.Outbound.Docs.IPickWaveRepositoryFactory waves, WMS.BLL.Services.Outbound.IPickTaskService picks, ISerialScanService serials,
        WMS.DAL.Repositories.Counts.ICycleCountRepositoryFactory counts, WMS.BLL.Services.Counts.ICountPlanService countSvc, WMS.DAL.Repositories.Counts.ICountPlanRepositoryFactory plans,
        WMS.DAL.Repositories.Outbound.Docs.IStrategyRepositoryFactory strat, ITenantContext tenant, ICurrentUser user)
    { _strat = strat; _repo = repo; _moves = moves; _put = put; _rcv = rcv; _waves = waves; _picks = picks; _serials = serials; _counts = counts; _countSvc = countSvc; _plans = plans; _tenant = tenant; _user = user; }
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

    // Putaway queue (PutGroups, same work units as the desk): one card per LPN, per loose stock row, or per virtual kit x n
    // received on one receipt (putting the kit away moves every part to one bin; leftover parts stay as single cards).
    [HttpGet("Api/Put")]
    public Task<IActionResult> PutQueue(CancellationToken ct) => Run(async () =>
    {
        var groups = await PutGroups.LoadAsync(Repo, Wh, ct);
        return new
        {
            items = groups.Select(g =>
            {
                var f = g.F;
                return new { id = g.Id, key = g.Lpn ?? (g.IsKit ? g.KitCode : f.ProductCode), lpn = g.Lpn, lpnId = g.LpnId, stock = g.Stock,
                    kit = g.IsKit ? g.KitCode : null, kits = g.IsKit ? g.Kits : (int?)null, gr = g.Receipt,
                    sku = g.IsKit ? g.KitCode : g.Skus == 1 ? f.ProductCode : null, skus = g.Skus,
                    name = g.IsKit ? g.KitName : f.ProductName, qty = g.IsKit ? g.Kits : g.Qty, uom = g.IsKit ? "ชุด" : f.UomCode, loc = f.LocationCode, mins = g.Mins };
            }),
        };
    });

    // One putaway task: a queue group by id, or by scan (LPN, kit code / barcode, else the first loose row of that SKU), with up to 3 bins.
    [HttpGet("Api/Put/Item")]
    public Task<IActionResult> PutItem(string? id, string? code, Guid? stock, CancellationToken ct) => Run(async () =>
    {
        var repo = Repo;
        var queue = await PutGroups.LoadAsync(repo, Wh, ct);
        PutGroup? g;
        if (!string.IsNullOrEmpty(id)) g = queue.FirstOrDefault(x => x.Id == id);
        else if (stock is { } sid) g = queue.FirstOrDefault(x => x.Stock == sid);
        else
        {
            var c = Up(code);
            g = queue.FirstOrDefault(x => x.Lpn == c);
            if (g is null)
            {
                var skus = (await repo.ResolveAsync(Wh, c, ct)).Where(h => h.Kind == "sku").Select(h => h.Id).ToHashSet();
                g = queue.FirstOrDefault(x => x.IsKit && skus.Contains(x.KitProductId!.Value))
                    ?? queue.FirstOrDefault(x => x.Kind == "stock" && skus.Contains(x.F.ProductId));
            }
        }
        if (g is null) throw new ArgumentException($"{(stock is null && id is null ? code : "รายการนี้")} ไม่ได้รอจัดเก็บ (ต้องอยู่ในโซนรับเข้า)");
        var f = g.F;
        var st = (await WMS.BLL.Strategies.Inbound.PutawayStrategyResolver.LoadAsync(_strat.For(TenantId), Wh, new[] { f.ProductId }, ct)).For(f.OwnerId, f.ProductId);
        var sug = await repo.SuggestAsync(Wh, f.ProductId, f.LocationId, g.LpnId is not null, st.Settings.Take, ct, st.Settings.Rule);
        return new
        {
            id = g.Id, lpn = g.Lpn, lpnId = g.LpnId, stock = g.Stock, kit = g.IsKit ? g.KitCode : null, kitName = g.KitName, kits = g.IsKit ? g.Kits : (int?)null,
            gr = g.Receipt, from = f.LocationCode,
            rows = g.Lines.Select(l => { var r = l.Row; return new { stock = r.StockId, qty = l.Qty, loc = r.LocationCode, sku = r.ProductCode, name = r.ProductName, owner = r.OwnerCode, uom = r.UomCode,
                lot = r.LotNumber, exp = r.ExpiryDate?.ToString("dd/MM/yy"), mins = (int)(DateTime.UtcNow - r.Since).TotalMinutes }; }),
            suggest = sug.Select(s => new { id = s.LocationId, code = s.Code, zone = s.ZoneName,
                why = s.SameSku > 0 ? "SKU เดียวกันอยู่ที่นี่" : s.Empty ? "ช่องว่าง" : $"มีของอื่น {s.Items} รายการ" }),
        };
    });

    public sealed record PutBody(string? Id, Guid? Lpn, Guid? Stock, decimal? Qty, string? To);

    [HttpPost("Api/Put/Do")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> PutDo([FromBody] PutBody b, CancellationToken ct) => Run(async () =>
    {
        var repo = Repo;
        var to = (await repo.ResolveAsync(Wh, Up(b.To), ct)).FirstOrDefault(h => h.Kind == "loc") ?? throw new ArgumentException($"ไม่พบตำแหน่ง {b.To}");
        var queue = await PutGroups.LoadAsync(repo, Wh, ct);
        var res = await WMS.BLL.Strategies.Inbound.PutawayStrategyResolver.LoadAsync(_strat.For(TenantId), Wh, queue.Select(g => g.F.ProductId).Distinct().ToList(), ct);
        string Note(PutGroup g) => "จัดเก็บ (แอปสแกน)" + WMS.BLL.Strategies.Inbound.PutawayStrategyResolver.Tag(res.For(g.F.OwnerId, g.F.ProductId));
        if (b.Lpn is { } p)
        {
            var lg = queue.FirstOrDefault(g => g.LpnId == p) ?? throw new ArgumentException("LPN นี้ไม่ได้รอจัดเก็บแล้ว");
            var n = await _moves.MoveLpnAsync(TenantId, p, to.Id, Note(lg), _user.UserId, ct, "Putaway");
            return new { done = n, to = to.Code };
        }
        var grp = (b.Id is { Length: > 0 } ? queue.FirstOrDefault(g => g.Id == b.Id) : queue.FirstOrDefault(g => g.Stock == b.Stock))
            ?? throw new ArgumentException("รายการนี้ไม่ได้รอจัดเก็บแล้ว");
        if (grp.IsKit)
        {
            var n = await InventoryPutawayController.PutKitAsync(_moves, TenantId, grp, to.Id, Note(grp), _user.UserId, ct);
            return new { done = n, to = to.Code, qty = (decimal)grp.Kits };
        }
        var s = grp.F; var max = grp.Qty;
        var qty = b.Qty is > 0 ? b.Qty.Value : max;
        if (qty > max) throw new ArgumentException($"เก็บได้ไม่เกิน {max:#,0.##} {s.UomCode}");
        // same write as the desk (/Inventory/Putaway): Move + ReferenceType 'Putaway', note carries the strategy code
        await _moves.MoveAsync(TenantId, new WMS.DAL.Repositories.Inventory.MoveBalanceRequest(s.StockId, qty, to.Id), Note(grp), _user.UserId, ct, "Putaway");
        return new { done = 1, to = to.Code, qty };
    });
}
