using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Auth;
using WMS.BLL.Services.Oms.Carriers;
using WMS.BLL.Services.Oms.Platforms;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Oms;
using WMS.Web.Filters;
using WMS.Web.Services.Oms;
using WMS.Web.ViewModels.Oms;

namespace WMS.Web.Controllers;

// Carrier accounts + selection rules for off-platform orders sent by carrier.
//   GET  /Oms/Carriers              accounts + rules of the current Owner (and the shared ones)
//   GET  /Oms/Carriers/Body         the same, as a partial (htmx refresh)
//   POST /Oms/Carriers/Account      create / update an account (keys encrypted, never shown again)
//   POST /Oms/Carriers/Rule         create / update a rule
//   POST /Oms/Carriers/Rule/{id}/Delete
// Shared = OwnerId NULL: serves every Owner of the tenant (e.g. the 3PL's own Flash account).
[Authorize]
[Route("Oms/Carriers")]
[RequirePermission("OMS.CARRIERS", PermissionAction.View)]
// Needs both modules: carrier booking from our warehouse.
[RequireModule(ProductModule.Both)]
public sealed class OmsCarriersController : Controller
{
    private static readonly string[] RemitValues = { "None", "Owner", "Operator" };

    private readonly IOmsRepositoryFactory _repos;
    private readonly IOmsOwnerContext _owner;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;
    private readonly ISecretProtector _secrets;
    private readonly ICarrierShippingService _carriers;
    private readonly IPermissionService _perms;

    public OmsCarriersController(IOmsRepositoryFactory repos, IOmsOwnerContext owner, ITenantContext tenant, ICurrentUser user,
        ISecretProtector secrets, ICarrierShippingService carriers, IPermissionService perms)
    {
        _repos = repos;
        _owner = owner;
        _tenant = tenant;
        _user = user;
        _secrets = secrets;
        _carriers = carriers;
        _perms = perms;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return View("~/Views/OmsOrders/NoOwner.cshtml");
        ViewData["OmsNav"] = "carriers";
        return View(await BuildAsync(owner, ct));
    }

    [HttpGet("Body")]
    public async Task<IActionResult> Body(CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        return owner is null ? NoContent() : PartialView("_Body", await BuildAsync(owner, ct));
    }

    [HttpPost("Account")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.CARRIERS", PermissionAction.Edit)]
    public Task<IActionResult> Account(OmsCarrierAccountForm f, CancellationToken ct) =>
        ChangeAsync(async (t, o) =>
        {
            var repo = _repos.Shipping(t);
            Guid? ownerId = f.Shared ? null : o;
            if (f.Id is { } id)
            {
                // Scope is fixed once created; keep whatever the account already has.
                var existing = await repo.GetAccountAsync(o, id, ct) ?? throw new KeyNotFoundException();
                ownerId = existing.OwnerId;
            }
            var code = (f.AccountCode ?? "").Trim();
            var name = (f.AccountName ?? "").Trim();
            if (code.Length is 0 or > 50) throw new InvalidOperationException("รหัสบัญชีต้องมี 1-50 ตัวอักษร");
            if (name.Length is 0 or > 200) throw new InvalidOperationException("ชื่อบัญชีต้องมี 1-200 ตัวอักษร");
            if (!(await repo.GetCarriersAsync(ct)).Any(c => c.Id == f.CarrierId)) throw new InvalidOperationException("เลือกขนส่ง");
            var remit = RemitValues.Contains(f.CodRemitTo) ? f.CodRemitTo : "None";
            if (f.CodEnabled && remit == "None") throw new InvalidOperationException("บัญชีที่รับ COD ต้องเลือกว่าขนส่งโอนเงินให้ใคร");
            if (!f.CodEnabled) remit = "None";
            if (await repo.AccountCodeTakenAsync(f.CarrierId, code, f.Id, ct))
                throw new InvalidOperationException($"รหัสบัญชี {code} ของขนส่งนี้มีอยู่แล้ว");

            byte[]? cred = null;
            if (!string.IsNullOrWhiteSpace(f.Credentials))
                cred = _secrets.Protect(JsonSerializer.Serialize(ParseKeys(f.Credentials)));

            await repo.SaveAccountAsync(new CarrierAccountSave(f.Id, f.CarrierId, ownerId, code, name, f.CodEnabled, remit,
                f.IsDefault, f.IsActive, cred, f.ClearCredentials && cred is null), _user.UserId, ct);
            return f.Id is null ? "เพิ่มบัญชีขนส่งแล้ว" : "บันทึกบัญชีขนส่งแล้ว";
        }, ct);

    [HttpPost("Rule")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.CARRIERS", PermissionAction.Edit)]
    public Task<IActionResult> Rule(OmsCarrierRuleForm f, CancellationToken ct) =>
        ChangeAsync(async (t, o) =>
        {
            var repo = _repos.Shipping(t);
            Guid? ownerId = f.Shared ? null : o;
            if (f.Id is { } id)
            {
                var existing = (await repo.GetRulesAsync(o, ct)).FirstOrDefault(r => r.Id == id) ?? throw new KeyNotFoundException();
                ownerId = existing.OwnerId;
            }
            var account = await repo.GetAccountAsync(o, f.CarrierAccountId, ct)
                ?? throw new InvalidOperationException("เลือกบัญชีขนส่ง");
            if (ownerId is null && account.OwnerId is not null)
                throw new InvalidOperationException("กฎที่ใช้ร่วมทุกเจ้าของสินค้า ต้องเลือกบัญชีขนส่งที่ใช้ร่วมกันด้วย");
            if (f.WeightFromKg is < 0 || f.WeightToKg is < 0 || (f.WeightFromKg is { } a && f.WeightToKg is { } b && b <= a))
                throw new InvalidOperationException("ช่วงน้ำหนักไม่ถูกต้อง (ถึง ต้องมากกว่า ตั้งแต่)");
            static string? T(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Trim()[..Math.Min(s.Trim().Length, max)];
            bool? cod = f.Cod switch { "true" => true, "false" => false, _ => null };
            await repo.SaveRuleAsync(new CarrierRuleSave(f.Id, ownerId, Math.Clamp(f.Priority, 0, 9999), T(f.Province, 100),
                T(f.PostalCodeFrom, 10), T(f.PostalCodeTo, 10), f.WeightFromKg, f.WeightToKg, cod, account.Id, f.IsActive), _user.UserId, ct);
            return "บันทึกกฎเลือกขนส่งแล้ว";
        }, ct);

    [HttpPost("Rule/{id:guid}/Delete")]
    [ValidateAntiForgeryToken]
    [RequirePermission("OMS.CARRIERS", PermissionAction.Edit)]
    public Task<IActionResult> DeleteRule(Guid id, CancellationToken ct) =>
        ChangeAsync(async (t, o) =>
        {
            var repo = _repos.Shipping(t);
            var rule = (await repo.GetRulesAsync(o, ct)).FirstOrDefault(r => r.Id == id) ?? throw new KeyNotFoundException();
            if (!await repo.DeleteRuleAsync(rule.OwnerId, id, ct)) throw new KeyNotFoundException();
            return "ลบกฎแล้ว";
        }, ct);

    // "key=value" (or "key: value") per line → dictionary. Blank lines and "#" comments skipped.
    internal static Dictionary<string, string> ParseKeys(string text)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var i = line.IndexOf('=');
            if (i < 0) i = line.IndexOf(':');
            if (i <= 0) throw new InvalidOperationException("คีย์ต้องเขียนบรรทัดละ 1 ค่า แบบ ชื่อ=ค่า");
            d[line[..i].Trim()] = line[(i + 1)..].Trim();
        }
        if (d.Count == 0) throw new InvalidOperationException("ไม่พบคีย์ในช่องที่กรอก");
        return d;
    }

    private async Task<OmsCarriersViewModel> BuildAsync(DAL.Common.LookupItem owner, CancellationToken ct)
    {
        var t = _tenant.RequireTenantId();
        var repo = _repos.Shipping(t);
        var carriers = await repo.GetCarriersAsync(ct);
        return new OmsCarriersViewModel
        {
            Owner = owner,
            Carriers = carriers,
            Accounts = await repo.GetAccountsAsync(owner.Id, ct),
            Rules = await repo.GetRulesAsync(owner.Id, ct),
            WithApi = carriers.Where(c => _carriers.HasApi(c.Code)).Select(c => c.Code).ToHashSet(StringComparer.OrdinalIgnoreCase),
            CanEdit = _user.UserId is { } u && await _perms.HasPermissionAsync(u, t, "OMS.CARRIERS", PermissionAction.Edit, ct),
        };
    }

    private async Task<IActionResult> ChangeAsync(Func<Guid, Guid, Task<string>> action, CancellationToken ct)
    {
        var owner = await _owner.GetCurrentAsync(ct);
        if (owner is null) return BadRequest();
        try
        {
            OmsToast.Set(Response, await action(_tenant.RequireTenantId(), owner.Id));
        }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (InvalidOperationException e) { OmsToast.Set(Response, e.Message, changed: false); }
        return NoContent();
    }
}
