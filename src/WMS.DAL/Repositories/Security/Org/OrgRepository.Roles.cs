using System.Text.RegularExpressions;
using Dapper;

namespace WMS.DAL.Repositories.Security.Org;

internal sealed partial class OrgRepository
{
    public async Task<IReadOnlyList<OrgRoleRow>> GetRolesAsync(CancellationToken ct = default) =>
        (await _db.QueryAsync<OrgRoleRow>(new CommandDefinition(@"
SELECT r.Id, r.Code, r.Name, r.Description, r.IsSystemRole, r.IsActive, r.CreatedAt, r.UpdatedAt,
       (SELECT COUNT(DISTINCT ur.UserId) FROM security.UserRoles ur WHERE ur.RoleId = r.Id) AS UserCount,
       (SELECT COUNT(*) FROM security.RoleFunctionPermissions p
        WHERE p.RoleId = r.Id AND (p.CanView = 1 OR p.CanAdd = 1 OR p.CanEdit = 1 OR p.CanDelete = 1 OR p.CanApprove = 1 OR p.CanExport = 1)) AS PermCount
FROM security.Roles r
ORDER BY r.IsSystemRole DESC, r.Name", cancellationToken: ct))).AsList();

    private const string PermSelect = @"
SELECT f.Id AS FunctionId, f.Code, f.Name, f.Module, COALESCE(f.DisplayOrder, 0) AS DisplayOrder,
       COALESCE(p.CanView, 0) AS [View], COALESCE(p.CanAdd, 0) AS [Add], COALESCE(p.CanEdit, 0) AS Edit,
       COALESCE(p.CanApprove, 0) AS Approve, COALESCE(p.CanDelete, 0) AS [Delete], COALESCE(p.CanExport, 0) AS Export
FROM security.Functions f
LEFT JOIN security.RoleFunctionPermissions p ON p.FunctionId = f.Id AND p.RoleId = @id
WHERE f.IsActive = 1
ORDER BY f.Module, COALESCE(f.DisplayOrder, 0), f.Code";

    public async Task<OrgRoleDetail?> GetRoleAsync(Guid id, CancellationToken ct = default)
    {
        var role = (await GetRolesAsync(ct)).FirstOrDefault(r => r.Id == id);
        if (role is null) return null;
        var perms = (await _db.QueryAsync<OrgRolePerm>(new CommandDefinition(PermSelect, new { id }, cancellationToken: ct))).AsList();
        if (role.Code == AdminRole)   // ADMIN = everything, whatever the matrix says (PermissionRepository bypass)
            foreach (var p in perms) p.View = p.Add = p.Edit = p.Approve = p.Delete = p.Export = true;
        var users = (await _db.QueryAsync<OrgRoleUser>(new CommandDefinition(@"
SELECT u.Id, u.FullName, u.Email, COALESCE(s.Name, N'ทั้งบริษัท') AS ScopeName, u.IsActive
FROM security.UserRoles ur JOIN security.Users u ON u.Id = ur.UserId
LEFT JOIN security.OrgUnits s ON s.Id = ur.ScopeOrgUnitId
WHERE ur.RoleId = @id ORDER BY COALESCE(u.FullName, u.Email), s.NodePath", new { id }, cancellationToken: ct))).AsList();
        return new OrgRoleDetail(role, perms, users);
    }

    public async Task<IReadOnlyList<OrgRolePerm>> GetBlankPermsAsync(CancellationToken ct = default) =>
        (await _db.QueryAsync<OrgRolePerm>(new CommandDefinition(PermSelect, new { id = Guid.Empty }, cancellationToken: ct))).AsList();

    public async Task<Guid> SaveRoleAsync(OrgRoleSave s, Guid? actor, CancellationToken ct = default)
    {
        var code = (s.Code ?? "").Trim().ToUpperInvariant();
        var name = (s.Name ?? "").Trim();
        if (!Regex.IsMatch(code, "^[A-Z0-9_\\-]{2,50}$")) throw new OrgRuleException("รหัสบทบาทใช้ A-Z 0-9 _ - ยาว 2–50 ตัว");
        if (name.Length == 0) throw new OrgRuleException("ใส่ชื่อบทบาท");

        using var tx = Begin();
        if (s.Id is { } eid)
        {
            var sys = await _db.ExecuteScalarAsync<bool?>(new CommandDefinition(
                "SELECT IsSystemRole FROM security.Roles WHERE Id = @eid", new { eid }, tx, cancellationToken: ct));
            if (sys is null) throw new OrgRuleException("ไม่พบบทบาทนี้แล้ว");
            if (sys == true) throw new OrgRuleException("บทบาทของระบบแก้ไขไม่ได้ ใช้ \"คัดลอกเป็นบทบาทใหม่\" แล้วแก้ที่บทบาทใหม่");
        }
        var id = s.Id ?? Guid.NewGuid();
        try
        {
            await _db.ExecuteAsync(new CommandDefinition(s.Id is null
                ? @"INSERT INTO security.Roles (Id, Code, Name, Description, IsSystemRole, IsActive, CreatedAt, CreatedBy)
                    VALUES (@id, @code, @name, @desc, 0, @active, SYSUTCDATETIME(), @actor)"
                : @"UPDATE security.Roles SET Code = @code, Name = @name, Description = @desc, IsActive = @active,
                    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @actor WHERE Id = @id",
                new { id, code, name, desc = Blank(s.Description), active = s.IsActive, actor }, tx, cancellationToken: ct));
        }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number is 2627 or 2601)
        {
            throw new OrgRuleException($"รหัสบทบาท {code} มีอยู่แล้ว");
        }

        var perms = (s.Perms ?? Array.Empty<OrgRolePermSave>()).GroupBy(p => p.FunctionId).Select(g => g.Last()).ToList();
        var json = System.Text.Json.JsonSerializer.Serialize(perms.Select(p => new
        {
            f = p.FunctionId, v = p.View, a = p.Add, e = p.Edit, ap = p.Approve, d = p.Delete, x = p.Export,
        }));
        // only rows that really change are touched, so the audit trail shows the real edits
        await _db.ExecuteAsync(new CommandDefinition(@"
DECLARE @p TABLE (f UNIQUEIDENTIFIER PRIMARY KEY, v BIT, a BIT, e BIT, ap BIT, d BIT, x BIT);
INSERT INTO @p SELECT j.f, j.v, j.a, j.e, j.ap, j.d, j.x
FROM OPENJSON(@json) WITH (f UNIQUEIDENTIFIER '$.f', v BIT '$.v', a BIT '$.a', e BIT '$.e', ap BIT '$.ap', d BIT '$.d', x BIT '$.x') j
WHERE EXISTS (SELECT 1 FROM security.Functions fn WHERE fn.Id = j.f);

DELETE rfp FROM security.RoleFunctionPermissions rfp
WHERE rfp.RoleId = @id AND NOT EXISTS (SELECT 1 FROM @p p WHERE p.f = rfp.FunctionId AND (p.v | p.a | p.e | p.ap | p.d | p.x) = 1);

UPDATE rfp SET CanView = p.v, CanAdd = p.a, CanEdit = p.e, CanApprove = p.ap, CanDelete = p.d, CanExport = p.x,
    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @actor
FROM security.RoleFunctionPermissions rfp JOIN @p p ON p.f = rfp.FunctionId
WHERE rfp.RoleId = @id AND (rfp.CanView <> p.v OR rfp.CanAdd <> p.a OR rfp.CanEdit <> p.e OR rfp.CanApprove <> p.ap
                            OR rfp.CanDelete <> p.d OR rfp.CanExport <> p.x);

INSERT INTO security.RoleFunctionPermissions (Id, RoleId, FunctionId, CanView, CanAdd, CanEdit, CanDelete, CanApprove, CanExport, CreatedAt, CreatedBy)
SELECT NEWID(), @id, p.f, p.v, p.a, p.e, p.d, p.ap, p.x, SYSUTCDATETIME(), @actor
FROM @p p
WHERE (p.v | p.a | p.e | p.ap | p.d | p.x) = 1
  AND NOT EXISTS (SELECT 1 FROM security.RoleFunctionPermissions rfp WHERE rfp.RoleId = @id AND rfp.FunctionId = p.f);",
            new { id, json, actor }, tx, cancellationToken: ct));
        tx.Commit();
        return id;
    }

    public async Task DeleteRoleAsync(Guid id, CancellationToken ct = default)
    {
        var r = (await GetRolesAsync(ct)).FirstOrDefault(x => x.Id == id) ?? throw new OrgRuleException("ไม่พบบทบาทนี้แล้ว");
        if (r.IsSystemRole) throw new OrgRuleException("บทบาทของระบบลบไม่ได้");
        if (r.UserCount > 0) throw new OrgRuleException($"ยังมีผู้ใช้ {r.UserCount} คนที่มีบทบาทนี้ เอาบทบาทออกจากผู้ใช้ก่อน หรือปิดใช้งานแทน");
        using var tx = Begin();
        await _db.ExecuteAsync(new CommandDefinition(@"
DELETE FROM security.RoleFunctionPermissions WHERE RoleId = @id;
DELETE FROM security.Roles WHERE Id = @id;", new { id }, tx, cancellationToken: ct));
        tx.Commit();
    }
}
