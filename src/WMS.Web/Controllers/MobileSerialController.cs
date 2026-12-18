using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Inventory;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Inventory.Serials;

namespace WMS.Web.Controllers;

// Scan app: serial scanning on a handheld (real, not mockup). Works on the same receipt drafts and pick jobs as the
// desktop pages and posts to the same endpoints (/Inbound/Receipts/Serials/..., /Outbound/Picks/Serials/...), so
// a job can be started on one and finished on the other. Scans wait in the same localStorage outbox (wms-serial.js).
//   GET /M/Serial               work list (page)        GET Data       open receipt drafts + pick jobs with serial lines
//   GET R/{receiptId}           lines of a receipt      GET W/{waveId} lines of a pick job
//   GET Find?no=                scanned document number -> { kind, id }
[Authorize]
[Route("M/Serial")]
public sealed class MobileSerialController : Controller
{
    private readonly IMobileSerialRepositoryFactory _list;
    private readonly ISerialScanRepositoryFactory _repo;
    private readonly ISerialScanService _serials;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public MobileSerialController(IMobileSerialRepositoryFactory list, ISerialScanRepositoryFactory repo, ISerialScanService serials,
        ITenantContext tenant, ICurrentUser user)
    {
        _list = list; _repo = repo; _serials = serials; _tenant = tenant; _user = user;
    }

    private Guid TenantId => _tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant");
    private Guid Wh => _user.WarehouseId ?? Guid.Empty;

    [HttpGet("")]
    public IActionResult Index() => View("~/Views/M/Serial.cshtml");

    public sealed record Doc(string Kind, Guid Id, string No, DateTime At, string Owner, int Lines, int Need, int Have, int Open);

    // Open documents with at least one line whose SKU scans serials here (receive: SerialInbound on; pick: Pick / PickPack).
    private async Task<List<Doc>> DocsAsync(CancellationToken ct)
    {
        var lines = Wh == Guid.Empty ? new List<MobileSerialLine>() : (await _list.For(TenantId).ListOpenAsync(Wh, ct)).ToList();
        var keep = new List<MobileSerialLine>();
        foreach (var g in lines.GroupBy(l => l.OwnerId))
        {
            var pol = await _serials.PoliciesAsync(TenantId, g.Key, g.Select(l => l.ProductId).Distinct(), ct);
            keep.AddRange(g.Where(l => l.Kind == "R" ? pol[l.ProductId].InboundOn : pol[l.ProductId].PickScan));
        }
        return keep.GroupBy(l => (l.Kind, l.DocId)).Select(d => new Doc(d.Key.Kind, d.Key.DocId, d.First().DocNo, d.First().DocAt,
                string.Join(", ", d.Select(x => x.OwnerCode).Where(x => x != null).Distinct()), d.Count(),
                (int)d.Sum(x => Math.Floor(x.Qty)), d.Sum(x => x.Have), d.Count(x => x.Have < Math.Floor(x.Qty))))
            .OrderBy(d => d.Open == 0).ThenBy(d => d.Kind).ThenByDescending(d => d.At).ToList();
    }

    [HttpGet("Data")]
    public async Task<IActionResult> Data(CancellationToken ct) => Json(new
    {
        docs = (await DocsAsync(ct)).Select(d => new { kind = d.Kind, id = d.Id, no = d.No, at = d.At, owner = d.Owner, lines = d.Lines, need = d.Need, have = d.Have, open = d.Open }),
    });

    [HttpGet("Find")]
    public async Task<IActionResult> Find(string? no, CancellationToken ct)
    {
        var d = (await DocsAsync(ct)).FirstOrDefault(x => string.Equals(x.No, no?.Trim(), StringComparison.OrdinalIgnoreCase));
        return d is null ? NotFound(new { error = $"ไม่พบงานยิง Serial เลขที่ {no}" }) : Json(new { kind = d.Kind, id = d.Id });
    }

    [HttpGet("R/{id:guid}")]
    public async Task<IActionResult> Receipt(Guid id, CancellationToken ct)
    {
        var repo = _repo.For(TenantId);
        var lines = await repo.GetReceiptLinesAsync(id, ct);
        if (lines.Count == 0) return NotFound(new { error = "ไม่พบใบรับ" });
        if (lines[0].Status != "Draft") return BadRequest(new { error = $"ใบรับ {lines[0].ReceivingNumber} โพสต์แล้ว ยิง Serial เพิ่มไม่ได้" });
        var counts = await repo.CountReceiveDraftsAsync(id, ct);
        var pol = await _serials.PoliciesAsync(TenantId, lines[0].OwnerId, lines.Select(l => l.ProductId).Distinct(), ct);
        return Json(new
        {
            kind = "R", id, no = lines[0].ReceivingNumber,
            lines = lines.Where(l => pol[l.ProductId].InboundOn).Select(l => new
            {
                key = l.LineKey, n = l.LineNumber, code = l.ProductCode, name = l.ProductName ?? "", loc = l.LocationCode ?? "", lot = "",
                need = (int)Math.Floor(l.ReceivedQuantity), have = counts.GetValueOrDefault(l.LineKey),
                paste = pol[l.ProductId].AllowPaste, required = pol[l.ProductId].Inbound == "Required", check = "",
                url = $"/Inbound/Receipts/Serials/{id}/{l.LineKey}", listUrl = $"/Inbound/Receipts/Serials/{id}?line={l.LineKey}",
                removeUrl = $"/Inbound/Receipts/Serials/{id}/{l.LineKey}/Remove",
            }),
        });
    }

    [HttpGet("W/{id:guid}")]
    public async Task<IActionResult> Wave(Guid id, CancellationToken ct)
    {
        var all = await _repo.For(TenantId).GetPickLinesByWaveAsync(id, ct);
        if (all.Count == 0) return NotFound(new { error = "ไม่พบงานหยิบ" });
        var needs = (await _serials.WaveNeedsAsync(TenantId, id, ct)).ToDictionary(n => n.LineId);
        var open = all.Where(l => needs.ContainsKey(l.Id) && l.TaskStatus is "Pending" or "InProgress")
            .OrderBy(l => l.LocationCode).ThenBy(l => l.ProductCode).ThenBy(l => l.PickNumber);
        return Json(new
        {
            kind = "W", id, no = (await _list.For(TenantId).WaveNumberAsync(id, ct)) ?? "",
            lines = open.Select((l, i) => new
            {
                key = l.Id, n = i + 1, code = l.ProductCode, name = l.ProductName ?? "", loc = l.LocationCode ?? "", lot = l.LotNumber ?? "",
                so = l.PickNumber, need = (int)Math.Floor(l.ExpectedQuantity), have = l.SerialCount,
                paste = needs[l.Id].AllowPaste, required = true, check = needs[l.Id].Check,
                url = $"/Outbound/Picks/Serials/{l.Id}", listUrl = $"/Outbound/Picks/Serials/{l.Id}",
                removeUrl = $"/Outbound/Picks/Serials/{l.Id}/Remove",
            }),
        });
    }
}
