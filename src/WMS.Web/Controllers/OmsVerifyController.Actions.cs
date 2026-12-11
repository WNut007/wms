using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Oms.Verification;
using WMS.Common.Auth;
using WMS.DAL.Repositories.Oms;
using WMS.Web.Filters;
using WMS.Web.ViewModels.Oms;

namespace WMS.Web.Controllers;

// Slip actions, order flag actions, settings (rules + receiving accounts).
//   POST /Oms/Verify/Slip/{id}/Values      staff types what the slip says (Edit) → rules run
//   POST /Oms/Verify/Slip/{id}/Read        read again with AI (Edit)
//   POST /Oms/Verify/Slip/{id}/Approve     (Approve)  POST .../Reject (Approve, reason required)
//   POST /Oms/Verify/Order/{orderId}/Check  run order rules again (Edit)
//   POST /Oms/Verify/Order/{orderId}/Clear  accept a flagged order (Approve, reason required)
//   GET  /Oms/Verify/Settings              rules + receiving accounts
public sealed partial class OmsVerifyController
{
    [HttpPost("Slip/{id:guid}/Values")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.VERIFY", PermissionAction.Edit)]
    public Task<IActionResult> Values(Guid id, string? amount, string? paidAt, string? reference, string? bank, string? receiverAccount,
        string? receiverName, CancellationToken ct) =>
        SlipActionAsync(id, async owner =>
        {
            decimal? amt = decimal.TryParse(amount?.Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture, out var a) ? a : null;
            DateTime? when = DateTime.TryParseExact(paidAt, "yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;
            var r = await _verify.SaveManualReadingAsync(Tenant, owner, id, new ManualSlipValues(amt, when, reference, bank, receiverAccount, receiverName), _user.UserId, ct);
            return r.AutoReleased ? "บันทึกแล้ว สลิปผ่านทุกข้อ ออเดอร์กลับเข้าคิวแล้ว" : r.MatchStatus == "Duplicate" ? "บันทึกแล้ว สลิปนี้ซ้ำกับที่เคยใช้ รอคนตัดสิน" : "บันทึกแล้ว สลิปไม่ผ่านบางข้อ รอคนตัดสิน";
        });

    [HttpPost("Slip/{id:guid}/Read")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.VERIFY", PermissionAction.Edit)]
    public Task<IActionResult> Read(Guid id, CancellationToken ct) =>
        SlipActionAsync(id, async owner =>
        {
            if (!_verify.AiEnabled) throw new VerificationException("ยังไม่ได้เปิด AI อ่านสลิป");
            var r = await _verify.ReadSlipAsync(Tenant, owner, id, ct);
            return r is null ? "เรียก AI ไม่สำเร็จ ระบบจะลองใหม่เองภายในไม่กี่นาที" : "AI อ่านสลิปใหม่แล้ว";
        });

    [HttpPost("Slip/{id:guid}/Approve")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.VERIFY", PermissionAction.Approve)]
    public Task<IActionResult> Approve(Guid id, int version, string? note, CancellationToken ct) =>
        SlipActionAsync(id, async owner =>
        {
            await _verify.ApproveSlipAsync(Tenant, owner, id, version, note, _user.UserId, ct);
            return "อนุมัติสลิปแล้ว ออเดอร์พร้อมส่งเข้าคลัง (ถ้าไม่มีเรื่องอื่นค้าง)";
        });

    [HttpPost("Slip/{id:guid}/Reject")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.VERIFY", PermissionAction.Approve)]
    public Task<IActionResult> Reject(Guid id, int version, string? note, CancellationToken ct) =>
        SlipActionAsync(id, async owner =>
        {
            await _verify.RejectSlipAsync(Tenant, owner, id, version, note ?? "", _user.UserId, ct);
            return "ปฏิเสธสลิปแล้ว ออเดอร์ยังพักรอสลิปใหม่";
        });

    private async Task<IActionResult> SlipActionAsync(Guid id, Func<Guid, Task<string>> work)
    {
        var owner = await _owner.GetCurrentAsync(HttpContext.RequestAborted);
        if (owner is null) return RedirectToAction(nameof(Index));
        try { TempData["VerifyMessage"] = await work(owner.Id); }
        catch (Exception e) when (e is VerificationException or VerificationAiException or KeyNotFoundException) { TempData["VerifyError"] = e.Message; }
        return RedirectToAction(nameof(Slip), new { id });
    }

    [HttpPost("Order/{orderId:guid}/Check")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.VERIFY", PermissionAction.Edit)]
    public async Task<IActionResult> CheckOrder(Guid orderId, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        try
        {
            var r = await _verify.CheckOrderAsync(Tenant, owner.Id, orderId, _user.UserId, ct);
            TempData["VerifyMessage"] = r is null ? "ออเดอร์นี้ส่งเข้าคลังหรือปิดไปแล้ว ไม่ต้องตรวจ"
                : $"ตรวจแล้ว: {OmsVerifyViewModel.OrderStatus(r.Overall).Label}";
        }
        catch (KeyNotFoundException e) { TempData["VerifyError"] = e.Message; }
        return RedirectToAction(nameof(Index), new { tab = "orders" });
    }

    [HttpPost("Order/{orderId:guid}/Clear")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.VERIFY", PermissionAction.Approve)]
    public async Task<IActionResult> ClearOrder(Guid orderId, string? note, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return RedirectToAction(nameof(Index));
        try
        {
            await _verify.ClearOrderFlagAsync(Tenant, owner.Id, orderId, note ?? "", _user.UserId, ct);
            TempData["VerifyMessage"] = "ยอมรับออเดอร์แล้ว ปลดการพักจากการตรวจ";
        }
        catch (Exception e) when (e is VerificationException or KeyNotFoundException) { TempData["VerifyError"] = e.Message; }
        return RedirectToAction(nameof(Index), new { tab = "orders" });
    }

    // ── settings ────────────────────────────────────────────────────────

    [HttpGet("Settings")]
    public async Task<IActionResult> Settings(CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        ViewData["OmsNav"] = "verify";
        return View(new OmsVerifySettingsViewModel
        {
            Owner = owner,
            Rules = await _verify.GetRulesAsync(Tenant, owner.Id, _user.UserId, ct),
            Accounts = await _repos.Verification(Tenant).GetAccountsAsync(owner.Id, activeOnly: false, ct),
            AiEnabled = _verify.AiEnabled,
            CanEdit = await CanAsync(PermissionAction.Edit, ct),
        });
    }

    [HttpPost("Settings/Rule/{id:guid}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.VERIFY", PermissionAction.Edit)]
    public Task<IActionResult> SaveRule(Guid id, string? name, string? onFail, bool autoRelease, decimal minConfidence, bool active,
        string? condition, int version, CancellationToken ct) =>
        SettingsActionAsync(async owner =>
        {
            // Parameter inputs are named p_{key}; only numbers are kept.
            var ps = Request.Form.Keys.Where(k => k.StartsWith("p_", StringComparison.Ordinal))
                .ToDictionary(k => k[2..], k => decimal.TryParse(Request.Form[k], NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : -1m);
            await _verify.SaveRuleAsync(Tenant, owner, new VerificationRuleUpdate(id, name ?? "", ps.Count == 0 ? null : JsonSerializer.Serialize(ps),
                condition, onFail ?? "", autoRelease, minConfidence, active, version), _user.UserId, ct);
            return "บันทึกกฎแล้ว";
        });

    [HttpPost("Settings/Custom")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.VERIFY", PermissionAction.Edit)]
    public Task<IActionResult> AddCustom(string? name, string? condition, string? onFail, CancellationToken ct) =>
        SettingsActionAsync(async owner =>
        {
            await _verify.AddCustomRuleAsync(Tenant, owner, name ?? "", condition ?? "", onFail ?? "Flag", _user.UserId, ct);
            return _verify.AiEnabled ? "เพิ่มกฎแล้ว" : "เพิ่มกฎแล้ว (จะเริ่มใช้เมื่อเปิด AI)";
        });

    [HttpPost("Settings/Account")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.VERIFY", PermissionAction.Edit)]
    public Task<IActionResult> AddAccount(string? bankCode, string? accountName, string? accountNumber, CancellationToken ct) =>
        SettingsActionAsync(async owner =>
        {
            await _verify.AddAccountAsync(Tenant, owner, bankCode ?? "", accountName ?? "", accountNumber ?? "", _user.UserId, ct);
            return "เพิ่มบัญชีรับเงินแล้ว";
        });

    [HttpPost("Settings/Account/{id:guid}/Active")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.VERIFY", PermissionAction.Edit)]
    public Task<IActionResult> SetAccountActive(Guid id, bool active, CancellationToken ct) =>
        SettingsActionAsync(async owner =>
        {
            if (!await _repos.Verification(Tenant).SetAccountActiveAsync(owner, id, active, _user.UserId, ct))
                throw new VerificationException("ไม่พบบัญชีนี้");
            return active ? "เปิดใช้บัญชีแล้ว" : "ปิดใช้บัญชีแล้ว";
        });

    private async Task<IActionResult> SettingsActionAsync(Func<Guid, Task<string>> work)
    {
        var owner = await _owner.GetCurrentAsync(HttpContext.RequestAborted);
        if (owner is null) return RedirectToAction(nameof(Index));
        try { TempData["VerifyMessage"] = await work(owner.Id); }
        catch (VerificationException e) { TempData["VerifyError"] = e.Message; }
        return RedirectToAction(nameof(Settings));
    }
}
