using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.DAL.Repositories.Security.Org;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

public sealed partial class OrgController
{
    [HttpGet("Roles")]
    [RequirePermission("SECURITY.ROLES", PermissionAction.View)]
    public async Task<IActionResult> Roles(string? app, CancellationToken ct)
    {
        ViewBag.Roles = await Repo.GetRolesAsync(ct);
        return Page("Roles", "roles", app);
    }

    [HttpGet("Roles/Data")]
    [RequirePermission("SECURITY.ROLES", PermissionAction.View)]
    public async Task<IActionResult> RolesData(string? q, string? status, int page = 1, int size = 50, CancellationToken ct = default)
    {
        IEnumerable<OrgRoleRow> rows = await Repo.GetRolesAsync(ct);
        if (!string.IsNullOrWhiteSpace(q))
            rows = rows.Where(r => r.Code.Contains(q, StringComparison.OrdinalIgnoreCase) || r.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
        if (status == "System") rows = rows.Where(r => r.IsSystemRole);
        else if (status == "Custom") rows = rows.Where(r => !r.IsSystemRole);
        else if (status == "Inactive") rows = rows.Where(r => !r.IsActive);
        var all = rows.ToList();
        size = Math.Clamp(size, 1, 500);
        var pages = Math.Max(1, (all.Count + size - 1) / size);
        page = Math.Clamp(page, 1, pages);
        var items = all.Skip((page - 1) * size).Take(size).ToList();
        return Json(new { items, total = all.Count, page, pageSize = size, totalPages = pages });
    }

    [HttpGet("Roles/Get/{id:guid}")]
    [RequirePermission("SECURITY.ROLES", PermissionAction.View)]
    public async Task<IActionResult> RoleGet(Guid id, CancellationToken ct)
    {
        var d = await Repo.GetRoleAsync(id, ct);
        return d is null ? NotFound() : Json(d);
    }

    [HttpGet("Roles/Blank")]
    [RequirePermission("SECURITY.ROLES", PermissionAction.View)]
    public async Task<IActionResult> RoleBlank(CancellationToken ct) => Json(await Repo.GetBlankPermsAsync(ct));

    [HttpGet("Roles/History/{id:guid}")]
    [RequirePermission("SECURITY.ROLES", PermissionAction.View)]
    public Task<IActionResult> RoleHistory(Guid id, CancellationToken ct) => HistoryOf("security.Roles", id, ct);

    [HttpPost("Roles/Save")]
    [RequirePermission("SECURITY.ROLES", PermissionAction.Edit)]
    public Task<IActionResult> RoleSave([FromBody] OrgRoleSave body, CancellationToken ct) => Run(async () =>
    {
        var id = await Repo.SaveRoleAsync(body, _user.UserId, ct);
        Changed();
        return Json(new { id });
    });

    [HttpPost("Roles/Delete/{id:guid}")]
    [RequirePermission("SECURITY.ROLES", PermissionAction.Delete)]
    public Task<IActionResult> RoleDelete(Guid id, CancellationToken ct) => Run(async () =>
    {
        await Repo.DeleteRoleAsync(id, ct);
        Changed();
        return Json(new { ok = true });
    });
}
