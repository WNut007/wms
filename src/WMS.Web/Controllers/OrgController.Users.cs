using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc;
using WMS.BLL.Services.Security;
using WMS.Common.Auth;
using WMS.DAL.Repositories.Security.Org;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

public sealed partial class OrgController
{
    [HttpGet("Users")]
    [RequirePermission("SECURITY.USERS", PermissionAction.View)]
    public async Task<IActionResult> Users(string? app, CancellationToken ct)
    {
        await Repo.SyncWarehousesAsync(_user.UserId, ct);
        ViewBag.Units = await Repo.GetTreeAsync(ct);
        ViewBag.Roles = await Repo.GetRolesAsync(ct);
        ViewBag.Owners = await Repo.GetOwnersAsync(ct);
        ViewBag.Me = _user.UserId;
        return Page("Users", "users", app);
    }

    [HttpGet("Users/Data")]
    [RequirePermission("SECURITY.USERS", PermissionAction.View)]
    public async Task<IActionResult> UsersData(string? q, Guid? unit, Guid? role, string? type, string? status, int page = 1, int size = 50,
        CancellationToken ct = default)
    {
        var r = await Repo.GetUsersAsync(new OrgUserFilter(q, unit, role, type, status, page, size), ct);
        return Json(new
        {
            items = r.Items.Select(u => new
            {
                u.Id, u.FullName, u.Email, u.Position, u.EmployeeCode, u.HomeOrgUnitId, u.HomeUnitName, u.UserType, u.AllOwners,
                u.OwnerCodes, u.RoleSummary, u.RoleCount, u.LastLoginAt, u.IsActive, u.Status,
            }),
            r.Total, r.Page, r.PageSize, r.TotalPages,
        });
    }

    [HttpGet("Users/Get/{id:guid}")]
    [RequirePermission("SECURITY.USERS", PermissionAction.View)]
    public async Task<IActionResult> UserGet(Guid id, CancellationToken ct)
    {
        var d = await Repo.GetUserAsync(id, ct);
        if (d is null) return NotFound();
        return Json(new { d.Header, d.Roles, d.OwnerIds, effective = await Repo.GetEffectivePermissionsAsync(id, ct) });
    }

    [HttpGet("Users/History/{id:guid}")]
    [RequirePermission("SECURITY.USERS", PermissionAction.View)]
    public Task<IActionResult> UserHistory(Guid id, CancellationToken ct) => HistoryOf("security.Users", id, ct);

    // New user: the typed password, or a generated one shown once. Either way it must be changed at first login.
    [HttpPost("Users/Save")]
    [RequirePermission("SECURITY.USERS", PermissionAction.Edit)]
    public Task<IActionResult> UserSave([FromBody] OrgUserSave body, CancellationToken ct) => Run(async () =>
    {
        string? temp = null, hash = null;
        if (body.Id is null)
        {
            temp = string.IsNullOrWhiteSpace(body.Password) ? TempPassword() : body.Password!;
            if (PasswordPolicy.Validate(temp) is { } why) return BadRequest(new { error = PasswordThai(why) });
            hash = _auth.HashPassword(temp);
        }
        var id = await Repo.SaveUserAsync(body, hash, TenantId, _user.UserId, ct);
        Changed();
        return Json(new { id, tempPassword = string.IsNullOrWhiteSpace(body.Password) ? temp : null });
    });

    [HttpPost("Users/ResetPassword/{id:guid}")]
    [RequirePermission("SECURITY.USERS", PermissionAction.Edit)]
    public Task<IActionResult> UserResetPassword(Guid id, CancellationToken ct) => Run(async () =>
    {
        if (id == _user.UserId) return BadRequest(new { error = "รหัสผ่านของตัวเองให้เปลี่ยนที่เมนูโปรไฟล์ > เปลี่ยนรหัสผ่าน" });
        var temp = TempPassword();
        await Repo.SetPasswordAsync(id, _auth.HashPassword(temp), ct);
        return Json(new { tempPassword = temp });
    });

    [HttpPost("Users/Unlock/{id:guid}")]
    [RequirePermission("SECURITY.USERS", PermissionAction.Edit)]
    public Task<IActionResult> UserUnlock(Guid id, CancellationToken ct) => Run(async () =>
    {
        await Repo.UnlockAsync(id, ct);
        return Json(new { ok = true });
    });

    [HttpGet("Users/Export")]
    [RequirePermission("SECURITY.USERS", PermissionAction.View)]
    public async Task<IActionResult> UsersExport(string? q, Guid? unit, Guid? role, string? type, string? status, CancellationToken ct)
    {
        var rows = (await Repo.GetUsersAsync(new OrgUserFilter(q, unit, role, type, status, 1, 200), ct)).Items;
        using var wb = new ClosedXML.Excel.XLWorkbook();
        var ws = wb.Worksheets.Add("ผู้ใช้");
        string[] head = { "ชื่อ", "อีเมล", "ตำแหน่ง", "รหัสพนักงาน", "สังกัด", "ประเภท", "บทบาท", "Storer", "เข้าใช้ล่าสุด", "สถานะ" };
        for (var i = 0; i < head.Length; i++) ws.Cell(1, i + 1).Value = head[i];
        ws.Row(1).Style.Font.Bold = true;
        var r = 2;
        foreach (var x in rows)
        {
            ws.Cell(r, 1).Value = x.FullName; ws.Cell(r, 2).Value = x.Email; ws.Cell(r, 3).Value = x.Position; ws.Cell(r, 4).Value = x.EmployeeCode;
            ws.Cell(r, 5).Value = x.HomeUnitName; ws.Cell(r, 6).Value = x.UserType == "Storer" ? "ลูกค้า (Storer)" : "พนักงาน";
            ws.Cell(r, 7).Value = x.RoleSummary; ws.Cell(r, 8).Value = x.AllOwners ? "ทุก Storer" : x.OwnerCodes;
            ws.Cell(r, 9).Value = x.LastLoginAt?.ToLocalTime().ToString("dd/MM/yyyy HH:mm"); ws.Cell(r, 10).Value = x.Status;
            r++;
        }
        ws.Columns().AdjustToContents();
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"users-{DateTime.UtcNow:yyyyMMdd-HHmm}.xlsx");
    }

    // 10 chars, upper + lower + digits, no look-alikes (0/O, 1/l/I)
    private static string TempPassword()
    {
        const string up = "ABCDEFGHJKMNPQRSTUVWXYZ", lo = "abcdefghijkmnpqrstuvwxyz", di = "23456789";
        var all = up + lo + di;
        var c = new char[10];
        c[0] = up[RandomNumberGenerator.GetInt32(up.Length)];
        c[1] = lo[RandomNumberGenerator.GetInt32(lo.Length)];
        c[2] = di[RandomNumberGenerator.GetInt32(di.Length)];
        for (var i = 3; i < c.Length; i++) c[i] = all[RandomNumberGenerator.GetInt32(all.Length)];
        return new string(c.OrderBy(_ => RandomNumberGenerator.GetInt32(1000)).ToArray());
    }

    private static string PasswordThai(string why) =>
        why.Contains("characters") ? "รหัสผ่านต้องยาวอย่างน้อย 8 ตัว"
        : why.Contains("uppercase") ? "รหัสผ่านต้องมีตัวพิมพ์ใหญ่อย่างน้อย 1 ตัว"
        : why.Contains("lowercase") ? "รหัสผ่านต้องมีตัวพิมพ์เล็กอย่างน้อย 1 ตัว"
        : why.Contains("digit") ? "รหัสผ่านต้องมีตัวเลขอย่างน้อย 1 ตัว"
        : "ใส่รหัสผ่าน";
}
