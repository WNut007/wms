using ClosedXML.Excel;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Oms.Carriers;
using WMS.Common.Auth;
using WMS.DAL.Repositories.Oms;
using WMS.Web.Filters;
using WMS.Web.ViewModels.Oms;

namespace WMS.Web.Controllers;

// Owner COD payouts: COD a carrier paid to the 3PL, passed on to the Owner.
//   GET  /Oms/Cod/Payouts?upTo=          what can be paid up to a date + payout history
//   POST /Oms/Cod/Payouts                 draft payout (claims the collections)       OMS.COD Edit
//   GET  /Oms/Cod/Payouts/{id}             statement; ?all=1 renders every line for printing
//   GET  /Oms/Cod/Payouts/{id}/Lines?page= lines, paged on the server (htmx)
//   GET  /Oms/Cod/Payouts/{id}/Excel      lines as .xlsx
//   POST /Oms/Cod/Payouts/{id}/{Approve|Paid|Void}                                     OMS.COD Approve
public sealed partial class OmsCodController
{
    private const int PayoutPageSize = 50;

    [HttpGet("Payouts")]
    public async Task<IActionResult> Payouts(DateTime? upTo, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        ViewData["OmsNav"] = "cod";
        var t = _tenant.RequireTenantId();
        var repo = _repos.Shipping(t);
        var today = DateTime.UtcNow.AddHours(7).Date;
        var cut = (upTo ?? today).Date > today ? today : (upTo ?? today).Date;
        return View(new OmsCodPayoutsViewModel
        {
            Owner = owner,
            UpTo = cut,
            Candidate = await repo.GetPayoutCandidateAsync(owner.Id, cut, ct),
            Payouts = await repo.GetPayoutsAsync(owner.Id, 50, ct),
            CanEdit = await CanAsync(PermissionAction.Edit, ct),
        });
    }

    [HttpPost("Payouts")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.COD", PermissionAction.Edit)]
    public async Task<IActionResult> CreatePayout(DateTime upTo, decimal deductions, string? deductionNote, string? notes,
        [FromServices] ICodPayoutService payouts, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        try
        {
            var (id, number) = await payouts.CreateAsync(_tenant.RequireTenantId(), owner.Id, upTo, deductions, deductionNote, notes, _user.UserId, ct);
            TempData["CodMessage"] = $"สร้างรายการจ่าย {number} แล้ว (ร่าง) รออนุมัติ";
            return RedirectToAction(nameof(Payout), new { id });
        }
        catch (InvalidOperationException e)
        {
            TempData["CodError"] = e.Message;
            return RedirectToAction(nameof(Payouts), new { upTo = upTo.ToString("yyyy-MM-dd") });
        }
    }

    [HttpGet("Payouts/{id:guid}")]
    public async Task<IActionResult> Payout(Guid id, bool all = false, CancellationToken ct = default)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        ViewData["OmsNav"] = "cod";
        var t = _tenant.RequireTenantId();
        var repo = _repos.Shipping(t);
        var p = await repo.GetPayoutAsync(owner.Id, id, ct);
        if (p is null) return NotFound();
        return View(new OmsCodPayoutViewModel
        {
            Owner = owner,
            Payout = p,
            Lines = all ? await repo.GetPayoutLinesAsync(owner.Id, id, 1, 0, ct) : Array.Empty<CodPayoutLine>(),
            All = all,
            Issuer = await _repos.TaxDocs(t).GetIssuerAsync(ct),
            CanApprove = await CanAsync(PermissionAction.Approve, ct),
        });
    }

    // Lines of a payout, paged on the server (htmx partial).
    [HttpGet("Payouts/{id:guid}/Lines")]
    public async Task<IActionResult> PayoutLines(Guid id, int page = 1, CancellationToken ct = default)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NoContent();
        var repo = _repos.Shipping(_tenant.RequireTenantId());
        var p = await repo.GetPayoutAsync(owner.Id, id, ct);
        if (p is null) return NotFound();
        var pages = Math.Max(1, (p.ItemCount + PayoutPageSize - 1) / PayoutPageSize);
        page = Math.Clamp(page, 1, pages);
        return PartialView("_PayoutLines", new OmsCodPayoutLinesViewModel
        {
            PayoutId = id,
            Lines = await repo.GetPayoutLinesAsync(owner.Id, id, page, PayoutPageSize, ct),
            Page = page,
            Pages = pages,
            PageSize = PayoutPageSize,
            Total = p.ItemCount,
        });
    }

    [HttpGet("Payouts/{id:guid}/Excel")]
    public async Task<IActionResult> PayoutExcel(Guid id, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return NotFound();
        var repo = _repos.Shipping(_tenant.RequireTenantId());
        var p = await repo.GetPayoutAsync(owner.Id, id, ct);
        if (p is null) return NotFound();
        var lines = await repo.GetPayoutLinesAsync(owner.Id, id, 1, 0, ct);
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("COD " + p.PayoutNumber);
        string[] head = { "เลขออเดอร์", "ผู้รับ", "ขนส่ง", "เลขพัสดุ", "รอบโอนของขนส่ง", "วันที่ขนส่งโอน", "ยอด COD" };
        for (var i = 0; i < head.Length; i++) ws.Cell(1, i + 1).Value = head[i];
        ws.Row(1).Style.Font.Bold = true;
        var r = 2;
        foreach (var l in lines)
        {
            ws.Cell(r, 1).SetValue(l.OrderNumber); ws.Cell(r, 2).SetValue(l.RecipientName); ws.Cell(r, 3).SetValue(l.CarrierName ?? "");
            ws.Cell(r, 4).SetValue(l.TrackingNumber ?? ""); ws.Cell(r, 5).SetValue(l.RemittanceRef ?? "");
            if (l.RemittedAt is { } d) ws.Cell(r, 6).SetValue(d.Date);
            ws.Cell(r, 6).Style.DateFormat.Format = "dd/MM/yyyy";
            ws.Cell(r, 7).SetValue(l.Amount); ws.Cell(r, 7).Style.NumberFormat.Format = "#,##0.00";
            r++;
        }
        ws.Cell(r + 1, 6).Value = "ยอด COD รวม"; ws.Cell(r + 1, 7).SetValue(p.GrossCod);
        ws.Cell(r + 2, 6).Value = "หัก " + (p.DeductionNote ?? ""); ws.Cell(r + 2, 7).SetValue(-p.Deductions);
        ws.Cell(r + 3, 6).Value = "ยอดโอนสุทธิ"; ws.Cell(r + 3, 7).SetValue(p.NetAmount);
        ws.Range(r + 1, 7, r + 3, 7).Style.NumberFormat.Format = "#,##0.00";
        ws.Range(r + 3, 6, r + 3, 7).Style.Font.Bold = true;
        ws.SheetView.FreezeRows(1);
        ws.Columns().AdjustToContents(8, 40);
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"{p.PayoutNumber}.xlsx");
    }

    [HttpPost("Payouts/{id:guid}/Approve")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.COD", PermissionAction.Approve)]
    public Task<IActionResult> ApprovePayout(Guid id, [FromServices] ICodPayoutService payouts, CancellationToken ct) =>
        PayoutStep(id, "อนุมัติแล้ว รอโอนเงิน", (t, o) => payouts.ApproveAsync(t, o, id, _user.UserId, ct), ct);

    [HttpPost("Payouts/{id:guid}/Paid")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.COD", PermissionAction.Approve)]
    public Task<IActionResult> PayoutPaid(Guid id, DateTime? paidAt, string? paymentRef, [FromServices] ICodPayoutService payouts, CancellationToken ct) =>
        PayoutStep(id, "บันทึกการโอนแล้ว", (t, o) => payouts.MarkPaidAsync(t, o, id, paidAt, paymentRef, _user.UserId, ct), ct);

    [HttpPost("Payouts/{id:guid}/Void")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.COD", PermissionAction.Approve)]
    public Task<IActionResult> VoidPayout(Guid id, string? reason, [FromServices] ICodPayoutService payouts, CancellationToken ct) =>
        PayoutStep(id, "ยกเลิกรายการจ่ายแล้ว พัสดุกลับไปรอจ่ายรอบถัดไป", (t, o) => payouts.VoidAsync(t, o, id, reason, _user.UserId, ct), ct);

    private async Task<IActionResult> PayoutStep(Guid id, string done, Func<Guid, Guid, Task> step, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        try
        {
            await step(_tenant.RequireTenantId(), owner.Id);
            TempData["CodMessage"] = done;
        }
        catch (InvalidOperationException e) { TempData["CodError"] = e.Message; }
        return RedirectToAction(nameof(Payout), new { id });
    }

    private async Task<bool> CanAsync(string action, CancellationToken ct) =>
        _user.UserId is { } u && await _perms.HasPermissionAsync(u, _tenant.RequireTenantId(), "OMS.COD", action, ct);
}
