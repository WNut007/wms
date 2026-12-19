using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Inbound.Docs;
using WMS.DAL.Repositories.Printing;
using WMS.Web.Filters;
using WMS.Web.Services.Printing;
using WMS.Web.Services.Wms;

namespace WMS.Web.Controllers;

// Shared print form (vault pattern shipcode-print-document): GRN print + ตั้งค่า › แบบฟอร์มพิมพ์ + live preview.
// The pick sheet print stays on /Outbound/Picks/Print/{id} and uses the same PrintDocService.
[Authorize]
[Route("Print")]
[AutoValidateAntiforgeryToken]
public sealed partial class PrintController : Controller
{
    private readonly PrintDocService _print;
    private readonly IReceiptDocRepositoryFactory _receipts;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;

    public PrintController(PrintDocService print, IReceiptDocRepositoryFactory receipts, ITenantContext tenant, ICurrentUser user)
    {
        _print = print; _receipts = receipts; _tenant = tenant; _user = user;
    }

    private Guid TenantId => _tenant.RequireTenantId();

    [HttpGet("Grn/{id:guid}")]
    [RequirePermission("INBOUND.RECEIVING", PermissionAction.View)]
    public async Task<IActionResult> Grn(Guid id, string? paper, string? density, string? lang, bool? auto, CancellationToken ct)
    {
        var doc = await _receipts.For(TenantId).GetAsync(id, ct);
        if (doc is null) return NotFound();
        return View("~/Views/Print/Grn.cshtml", await GrnModelAsync(doc, PrintDocService.FromQuery(paper, density), lang, false, auto == true,
            $"{Request.Scheme}://{Request.Host}/Inbound/Receipts?id={id}", ct));
    }

    private async Task<GrnPrintModel> GrnModelAsync(ReceiptEdit doc, PrintSettings? live, string? lang, bool preview, bool auto, string? qrUrl, CancellationToken ct)
    {
        var repo = _print.Repo;
        var storer = doc.OwnerId is { } o ? await repo.GetOwnerAsync(o, ct) : null;
        var supplier = string.IsNullOrEmpty(doc.SupplierCode) ? null : await repo.GetOwnerByCodeAsync(doc.SupplierCode, ct);
        var forced = ProductNames.Pick(lang);
        var docLang = forced ?? storer?.DocLanguage ?? "th";
        if (docLang != "th" && !preview)
        {
            var en = await repo.GetNamesEnAsync(doc.Lines.Select(l => l.ProductId), ct);
            foreach (var l in doc.Lines) l.ProductName = ProductNames.Doc(l.ProductName ?? "", en.GetValueOrDefault(l.ProductId), docLang);
        }
        var form = await _print.FormAsync(PrintForms.Grn, doc.OwnerId, live, ct);
        var head = await _print.HeaderAsync(doc.WarehouseId == Guid.Empty ? _user.WarehouseId : doc.WarehouseId, qrUrl, forced, preview, auto, ct);
        return new GrnPrintModel(form, head, doc, storer, supplier);
    }

    // ---------- ตั้งค่า › แบบฟอร์มพิมพ์ ----------

    [HttpGet("Forms")]
    [RequirePermission("SETUP.PRINT_FORMS", PermissionAction.View)]
    public async Task<IActionResult> Forms(string? doc, Guid? owner, CancellationToken ct)
    {
        ViewData["WmsNav"] = "printforms";
        var def = PrintForms.Find(doc) ?? PrintForms.Grn;
        if (!def.PerOwner) owner = null;
        var repo = _print.Repo;
        var (std, own) = await repo.GetAsync(def.Key, owner, ct);
        ViewBag.Owners = await repo.GetOwnersAsync(ct);
        ViewBag.Saved = await repo.ListAsync(ct);
        ViewBag.Owner = owner;
        ViewBag.HasOwn = own is not null;
        ViewBag.HasStd = std is not null;
        // What the page edits: the level being edited on top of what it inherits.
        var form = owner is null ? PrintForms.Resolve(def, std, null) : PrintForms.Resolve(def, std, own);
        ViewBag.Inherited = owner is null ? PrintForms.Resolve(def, null, null) : PrintForms.Resolve(def, std, null);
        return View("~/Views/Print/Forms.cshtml", form);
    }

    public sealed record SaveBody(string Doc, Guid? Owner, PrintSettings Settings);

    [HttpPost("Forms")]
    [RequirePermission("SETUP.PRINT_FORMS", PermissionAction.Edit)]
    public async Task<IActionResult> Save([FromBody] SaveBody b, CancellationToken ct)
    {
        var def = PrintForms.Find(b.Doc);
        if (def is null) return BadRequest(new { error = "ไม่รู้จักแบบฟอร์มนี้" });
        if (!def.PerOwner && b.Owner is not null) return BadRequest(new { error = "ใบนี้ตั้งได้เฉพาะมาตรฐานของคลัง" });
        await _print.Repo.SaveAsync(def.Key, b.Owner, PrintForms.ToJson(def, b.Settings ?? new()), _user.UserId, ct);
        return Json(new { ok = true });
    }

    public sealed record ResetBody(string Doc, Guid? Owner);

    // Owner: back to the warehouse standard. Standard: back to the built-in default.
    [HttpPost("Forms/Reset")]
    [RequirePermission("SETUP.PRINT_FORMS", PermissionAction.Edit)]
    public async Task<IActionResult> Reset([FromBody] ResetBody b, CancellationToken ct)
    {
        var def = PrintForms.Find(b.Doc);
        if (def is null) return BadRequest(new { error = "ไม่รู้จักแบบฟอร์มนี้" });
        await _print.Repo.DeleteAsync(def.Key, b.Owner, ct);
        return Json(new { ok = true });
    }

    // Preview for the settings page: sample document rendered with the unsaved settings (?s= JSON).
    [HttpGet("Preview/{doc}")]
    [RequirePermission("SETUP.PRINT_FORMS", PermissionAction.View)]
    public async Task<IActionResult> Preview(string doc, Guid? owner, string? s, CancellationToken ct)
    {
        var def = PrintForms.Find(doc);
        if (def is null) return NotFound();
        Response.Headers["X-Frame-Options"] = "SAMEORIGIN";   // shown inside the settings page iframe
        PrintSettings? live = null;
        if (!string.IsNullOrEmpty(s)) live = PrintForms.Parse(s);
        // The settings page sends every toggle + caption of the level it edits, so the sample uses only that.
        var repo = _print.Repo;
        var form = PrintForms.Resolve(def, null, null, live);
        var head = await _print.HeaderAsync(_user.WarehouseId, "https://wms.shipcode.app/sample", null, true, false, ct);
        var storer = owner is { } o ? await repo.GetOwnerAsync(o, ct) : null;
        if (def.Key == "pick")
            return View("~/Views/Print/Pick.cshtml", new PickPrintModel(form, head, PrintSamples.Pick(head.Warehouse?.Code)));
        if (def.Key == "manifest")
            return View("~/Views/Print/Manifest.cshtml", new ManifestPrintModel(form, head, PrintSamples.Manifest(head.Warehouse?.Code)));
        if (def.Key is "invoice" or "creditnote" or "taxdoc" or "codpayout")
            return View("~/Views/Print/Money.cshtml", new MoneyPrintModel(form, head, def.Key switch
            {
                "invoice" => PrintSamples.Invoice(), "creditnote" => PrintSamples.CreditNote(),
                "taxdoc" => PrintSamples.TaxDoc(), _ => PrintSamples.CodPayout(),
            }));
        if (def.Key == "putaway")
            return View("~/Views/Print/Putaway.cshtml", new PutawayPrintModel(form, head, "wait", null, PrintSamples.Putaway()));
        if (def.Key == "count")
        {
            var (ch, cl) = PrintSamples.Count();
            return View("~/Views/Print/Count.cshtml", new CountPrintModel(form, head, ch, cl, false));
        }
        if (def.Key == "adjust")
        {
            var (ah, al) = PrintSamples.Adjust();
            if (storer is not null) { ah.Owner = storer.Code; ah.OwnerName = storer.Name; }
            return View("~/Views/Print/Adjust.cshtml", new AdjustPrintModel(form, head, ah, al));
        }
        if (def.Key == "packlist")
        {
            var (carton, order, items) = PrintSamples.PackList();
            if (storer is not null) { order.OwnerCode = storer.Code; order.OwnerName = storer.Name; }
            return View("~/Views/Print/PackList.cshtml", new PackListPrintModel(form, head, carton, order, items, 2));
        }
        var sample = PrintSamples.Receipt();
        storer ??= PrintSamples.Storer();
        return View("~/Views/Print/Grn.cshtml", new GrnPrintModel(form, head, sample, storer, PrintSamples.Supplier()));
    }
}
