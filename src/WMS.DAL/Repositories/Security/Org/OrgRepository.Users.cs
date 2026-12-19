using Dapper;
using WMS.DAL.Common;

namespace WMS.DAL.Repositories.Security.Org;

internal sealed partial class OrgRepository
{
    private const string AdminRole = "ADMIN";

    private const string UserWhere = @"
WHERE (@q IS NULL OR u.FullName LIKE @qq OR u.Email LIKE @qq OR u.EmployeeCode LIKE @qq OR u.Position LIKE @qq)
  AND (@unit IS NULL OR EXISTS (SELECT 1 FROM security.OrgUnits h JOIN security.OrgUnits p ON p.Id = @unit
                                WHERE h.Id = u.HomeOrgUnitId AND h.NodePath LIKE p.NodePath + '%'))
  AND (@role IS NULL OR EXISTS (SELECT 1 FROM security.UserRoles ur WHERE ur.UserId = u.Id AND ur.RoleId = @role))
  AND (@type IS NULL OR u.UserType = @type)
  AND (@status IS NULL
       OR (@status = 'Active' AND u.IsActive = 1 AND (u.LockedUntil IS NULL OR u.LockedUntil <= SYSUTCDATETIME()))
       OR (@status = 'Locked' AND u.IsActive = 1 AND u.LockedUntil > SYSUTCDATETIME())
       OR (@status = 'Inactive' AND u.IsActive = 0))";

    public async Task<PagedResult<OrgUserRow>> GetUsersAsync(OrgUserFilter f, CancellationToken ct = default)
    {
        var size = Math.Clamp(f.Size, 10, 200);
        var page = Math.Max(1, f.Page);
        var q = string.IsNullOrWhiteSpace(f.Q) ? null : f.Q.Trim();
        var args = new
        {
            q, qq = q is null ? null : "%" + q + "%", unit = f.Unit, role = f.Role,
            type = string.IsNullOrEmpty(f.Type) ? null : f.Type, status = string.IsNullOrEmpty(f.Status) ? null : f.Status,
            skip = (page - 1) * size, size,
        };
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(
            "SELECT COUNT(*) FROM security.Users u" + UserWhere + @";
SELECT u.Id, u.FullName, u.Email, u.Position, u.EmployeeCode, u.HomeOrgUnitId, h.Name AS HomeUnitName, u.UserType, u.AllOwners,
       u.LastLoginAt, u.IsActive, u.LockedUntil,
       (SELECT STRING_AGG(o.Code, ', ') WITHIN GROUP (ORDER BY o.Code)
        FROM security.UserOwners uo JOIN master.Owners o ON o.Id = uo.OwnerId WHERE uo.UserId = u.Id) AS OwnerCodes,
       (SELECT STRING_AGG(r.Name + COALESCE(N' @ ' + s.Code, N''), N', ') WITHIN GROUP (ORDER BY r.Name)
        FROM security.UserRoles ur JOIN security.Roles r ON r.Id = ur.RoleId
        LEFT JOIN security.OrgUnits s ON s.Id = ur.ScopeOrgUnitId WHERE ur.UserId = u.Id) AS RoleSummary,
       (SELECT COUNT(*) FROM security.UserRoles ur WHERE ur.UserId = u.Id) AS RoleCount
FROM security.Users u
LEFT JOIN security.OrgUnits h ON h.Id = u.HomeOrgUnitId" + UserWhere + @"
ORDER BY u.IsActive DESC, COALESCE(u.FullName, u.Email)
OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY;", args, cancellationToken: ct));
        var total = await m.ReadSingleAsync<int>();
        var items = (await m.ReadAsync<OrgUserRow>()).AsList();
        return new PagedResult<OrgUserRow> { Items = items, Total = total, Page = page, PageSize = size, TotalPages = (int)Math.Ceiling(total / (double)size) };
    }

    public async Task<OrgUserDetail?> GetUserAsync(Guid id, CancellationToken ct = default)
    {
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(@"
SELECT Id, Email, FullName, Position, EmployeeCode, HomeOrgUnitId, UserType, AllOwners, IsActive, MustChangePassword, LastLoginAt,
       LockedUntil, FailedLoginAttempts, CAST(CASE WHEN BadgeCode IS NULL THEN 0 ELSE 1 END AS BIT) AS HasBadge,
       CAST(CASE WHEN PinHash IS NULL THEN 0 ELSE 1 END AS BIT) AS HasPin, CreatedAt, UpdatedAt
FROM security.Users WHERE Id = @id;
SELECT ur.Id, ur.RoleId, r.Code AS RoleCode, r.Name AS RoleName, ur.ScopeOrgUnitId, s.Name AS ScopeName, s.UnitType AS ScopeType,
       ur.ValidFrom, ur.ValidTo
FROM security.UserRoles ur JOIN security.Roles r ON r.Id = ur.RoleId
LEFT JOIN security.OrgUnits s ON s.Id = ur.ScopeOrgUnitId
WHERE ur.UserId = @id ORDER BY r.Name, s.NodePath;
SELECT OwnerId FROM security.UserOwners WHERE UserId = @id;", new { id }, cancellationToken: ct));
        var h = await m.ReadSingleOrDefaultAsync<OrgUserHeader>();
        if (h is null) return null;
        return new OrgUserDetail(h, (await m.ReadAsync<OrgUserRoleRow>()).AsList(), (await m.ReadAsync<Guid>()).AsList());
    }

    public async Task<Guid> SaveUserAsync(OrgUserSave s, string? passwordHash, Guid tenantId, Guid? actor, CancellationToken ct = default)
    {
        var email = (s.Email ?? "").Trim();
        if (email.Length == 0 || !email.Contains('@') || email.Length > 100) throw new OrgRuleException("ใส่อีเมลให้ถูกต้อง");
        var storer = s.UserType == "Storer";
        if (s.UserType is not ("Staff" or "Storer")) throw new OrgRuleException("ประเภทผู้ใช้ไม่ถูกต้อง");
        var owners = (s.OwnerIds ?? Array.Empty<Guid>()).Distinct().ToList();
        if (!s.AllOwners && owners.Count == 0) throw new OrgRuleException("เลือก Storer ที่ผู้ใช้นี้เห็นได้อย่างน้อย 1 ราย หรือเลือกทุก Storer");
        if (s.AllOwners) owners.Clear();

        // Storer users (3PL customer staff) belong to no department and work company-wide inside their Storers.
        var roles = (s.Roles ?? Array.Empty<OrgUserRoleSave>())
            .Select(r => storer ? r with { ScopeOrgUnitId = null } : r).ToList();
        if (roles.GroupBy(r => (r.RoleId, r.ScopeOrgUnitId)).Any(g => g.Count() > 1))
            throw new OrgRuleException("มีบทบาทเดียวกันในขอบเขตเดียวกันซ้ำ");
        if (roles.Any(r => r.ValidFrom is { } a && r.ValidTo is { } b && b < a))
            throw new OrgRuleException("วันหมดอายุของบทบาทต้องไม่ก่อนวันเริ่ม");
        if (s.Id is { } self && actor == self && !s.IsActive) throw new OrgRuleException("ปิดใช้งานบัญชีของตัวเองไม่ได้");

        using var tx = Begin();
        string? oldEmail = null;
        if (s.Id is { } eid)
        {
            oldEmail = await _db.ExecuteScalarAsync<string?>(new CommandDefinition("SELECT Email FROM security.Users WHERE Id = @eid", new { eid }, tx, cancellationToken: ct))
                       ?? throw new OrgRuleException("ไม่พบผู้ใช้นี้แล้ว");
        }
        if (await _db.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM security.Users WHERE Email = @email AND Id <> @id", new { email, id = s.Id ?? Guid.Empty }, tx, cancellationToken: ct)) > 0)
            throw new OrgRuleException($"อีเมล {email} มีผู้ใช้อื่นใช้แล้ว");
        var emp = Blank(s.EmployeeCode);
        if (emp is not null && await _db.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM security.Users WHERE EmployeeCode = @emp AND Id <> @id", new { emp, id = s.Id ?? Guid.Empty }, tx, cancellationToken: ct)) > 0)
            throw new OrgRuleException($"รหัสพนักงาน {emp} มีผู้ใช้อื่นใช้แล้ว");

        var id = s.Id ?? Guid.NewGuid();
        var args = new
        {
            id, email, name = Blank(s.FullName), pos = Blank(s.Position), emp, home = storer ? null : s.HomeOrgUnitId,
            type = s.UserType, all = s.AllOwners, active = s.IsActive, hash = passwordHash, actor,
        };
        if (s.Id is null)
        {
            if (passwordHash is null) throw new OrgRuleException("ต้องมีรหัสผ่านเริ่มต้น");
            await _db.ExecuteAsync(new CommandDefinition(@"
INSERT INTO security.Users (Id, Email, PasswordHash, FullName, Position, EmployeeCode, HomeOrgUnitId, UserType, AllOwners, IsActive,
    MustChangePassword, CreatedAt, CreatedBy)
VALUES (@id, @email, @hash, @name, @pos, @emp, @home, @type, @all, @active, 1, SYSUTCDATETIME(), @actor)", args, tx, cancellationToken: ct));
        }
        else
        {
            await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE security.Users SET Email = @email, FullName = @name, Position = @pos, EmployeeCode = @emp, HomeOrgUnitId = @home,
    UserType = @type, AllOwners = @all, IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @actor
WHERE Id = @id", args, tx, cancellationToken: ct));
        }

        // roles: keep rows that did not change (quiet audit trail), drop the rest, add the new ones
        var have = (await _db.QueryAsync<(Guid Id, Guid RoleId, Guid? ScopeOrgUnitId, DateTime? ValidFrom, DateTime? ValidTo)>(new CommandDefinition(
            "SELECT Id, RoleId, ScopeOrgUnitId, ValidFrom, ValidTo FROM security.UserRoles WHERE UserId = @id", new { id }, tx, cancellationToken: ct))).AsList();
        foreach (var h in have)
        {
            var want = roles.FirstOrDefault(r => r.RoleId == h.RoleId && r.ScopeOrgUnitId == h.ScopeOrgUnitId);
            if (want is null)
                await _db.ExecuteAsync(new CommandDefinition("DELETE FROM security.UserRoles WHERE Id = @rid", new { rid = h.Id }, tx, cancellationToken: ct));
            else if (want.ValidFrom?.Date != h.ValidFrom?.Date || want.ValidTo?.Date != h.ValidTo?.Date)
                await _db.ExecuteAsync(new CommandDefinition(
                    "UPDATE security.UserRoles SET ValidFrom = @f, ValidTo = @t, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @actor WHERE Id = @rid",
                    new { rid = h.Id, f = want.ValidFrom?.Date, t = want.ValidTo?.Date, actor }, tx, cancellationToken: ct));
        }
        foreach (var r in roles.Where(r => !have.Any(h => h.RoleId == r.RoleId && h.ScopeOrgUnitId == r.ScopeOrgUnitId)))
            await _db.ExecuteAsync(new CommandDefinition(@"
INSERT INTO security.UserRoles (Id, UserId, RoleId, ScopeOrgUnitId, ValidFrom, ValidTo, AssignedBy, CreatedAt, CreatedBy)
VALUES (NEWID(), @id, @role, @scope, @f, @t, @actor, SYSUTCDATETIME(), @actor)",
                new { id, role = r.RoleId, scope = r.ScopeOrgUnitId, f = r.ValidFrom?.Date, t = r.ValidTo?.Date, actor }, tx, cancellationToken: ct));

        await _db.ExecuteAsync(new CommandDefinition(@"
DELETE FROM security.UserOwners WHERE UserId = @id AND OwnerId NOT IN (SELECT value FROM OPENJSON(@json) WITH (value UNIQUEIDENTIFIER '$'));
INSERT INTO security.UserOwners (UserId, OwnerId, CreatedBy)
SELECT @id, j.value, @actor FROM OPENJSON(@json) WITH (value UNIQUEIDENTIFIER '$') j
WHERE NOT EXISTS (SELECT 1 FROM security.UserOwners x WHERE x.UserId = @id AND x.OwnerId = j.value);",
            new { id, json = System.Text.Json.JsonSerializer.Serialize(owners), actor }, tx, cancellationToken: ct));

        // somebody must still be able to manage the company
        var admins = await _db.ExecuteScalarAsync<int>(new CommandDefinition(@"
SELECT COUNT(DISTINCT u.Id) FROM security.Users u
JOIN security.UserRoles ur ON ur.UserId = u.Id JOIN security.Roles r ON r.Id = ur.RoleId
WHERE r.Code = @admin AND u.IsActive = 1 AND ur.ScopeOrgUnitId IS NULL AND ur.ValidTo IS NULL", new { admin = AdminRole }, tx, cancellationToken: ct));
        if (admins == 0) throw new OrgRuleException("ต้องมีผู้ดูแลระบบ (ADMIN) ทั้งบริษัท ที่ใช้งานอยู่อย่างน้อย 1 คน");

        tx.Commit();

        // login looks the email up in the master DB first
        using var master = _master.CreateConnection();
        if (oldEmail is not null && !string.Equals(oldEmail, email, StringComparison.OrdinalIgnoreCase))
            await master.ExecuteAsync(new CommandDefinition(
                "UPDATE master.UserTenantMap SET UserEmail = @email WHERE UserEmail = @oldEmail AND TenantId = @tenantId",
                new { email, oldEmail, tenantId }, cancellationToken: ct));
        await master.ExecuteAsync(new CommandDefinition(@"
IF NOT EXISTS (SELECT 1 FROM master.UserTenantMap WHERE UserEmail = @email AND TenantId = @tenantId)
INSERT INTO master.UserTenantMap (Id, UserEmail, TenantId, IsDefault, CreatedAt)
VALUES (NEWID(), @email, @tenantId,
        CASE WHEN EXISTS (SELECT 1 FROM master.UserTenantMap WHERE UserEmail = @email AND IsDefault = 1) THEN 0 ELSE 1 END, SYSUTCDATETIME());",
            new { email, tenantId }, cancellationToken: ct));
        return id;
    }

    public async Task SetPasswordAsync(Guid id, string passwordHash, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE security.Users SET PasswordHash = @passwordHash, MustChangePassword = 1, FailedLoginAttempts = 0, LockedUntil = NULL,
    UpdatedAt = SYSUTCDATETIME() WHERE Id = @id", new { id, passwordHash }, cancellationToken: ct));

    public async Task UnlockAsync(Guid id, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(
            "UPDATE security.Users SET FailedLoginAttempts = 0, LockedUntil = NULL, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id",
            new { id }, cancellationToken: ct));

    public async Task<IReadOnlyList<EffectivePermission>> GetEffectivePermissionsAsync(Guid userId, CancellationToken ct = default)
    {
        var rows = await _db.QueryAsync<EffRow>(
            new CommandDefinition(@"
SELECT f.Code, f.Name, f.Module, COALESCE(f.DisplayOrder, 0) AS Ord,
       CAST(CASE WHEN r.Code = @admin THEN 1 ELSE COALESCE(p.CanView, 0) END AS BIT) AS V,
       CAST(CASE WHEN r.Code = @admin THEN 1 ELSE COALESCE(p.CanAdd, 0) END AS BIT) AS A,
       CAST(CASE WHEN r.Code = @admin THEN 1 ELSE COALESCE(p.CanEdit, 0) END AS BIT) AS E,
       CAST(CASE WHEN r.Code = @admin THEN 1 ELSE COALESCE(p.CanApprove, 0) END AS BIT) AS Ap,
       CAST(CASE WHEN r.Code = @admin THEN 1 ELSE COALESCE(p.CanDelete, 0) END AS BIT) AS D,
       CAST(CASE WHEN r.Code = @admin THEN 1 ELSE COALESCE(p.CanExport, 0) END AS BIT) AS X,
       COALESCE(s.Name, N'ทั้งบริษัท') AS [Where]
FROM security.UserRoles ur
JOIN security.Roles r ON r.Id = ur.RoleId AND r.IsActive = 1
JOIN security.Functions f ON f.IsActive = 1
LEFT JOIN security.RoleFunctionPermissions p ON p.RoleId = r.Id AND p.FunctionId = f.Id
LEFT JOIN security.OrgUnits s ON s.Id = ur.ScopeOrgUnitId
WHERE ur.UserId = @userId
  AND (ur.ValidFrom IS NULL OR ur.ValidFrom <= SYSUTCDATETIME())
  AND (ur.ValidTo IS NULL OR CAST(ur.ValidTo AS DATE) >= CAST(SYSUTCDATETIME() AS DATE))
  AND (r.Code = @admin OR p.Id IS NOT NULL)", new { userId, admin = AdminRole }, cancellationToken: ct));
        return rows.Where(r => r.V || r.A || r.E || r.Ap || r.D || r.X)
            .GroupBy(r => r.Code)
            .Select(g =>
            {
                var f = g.First();
                return (f.Module, f.Ord, P: new EffectivePermission
                {
                    Code = f.Code, Name = f.Name, Module = f.Module,
                    View = g.Any(x => x.V), Add = g.Any(x => x.A), Edit = g.Any(x => x.E),
                    Approve = g.Any(x => x.Ap), Delete = g.Any(x => x.D), Export = g.Any(x => x.X),
                    Where = g.Select(x => x.Where).Distinct().ToList(),
                });
            })
            .OrderBy(x => x.Module).ThenBy(x => x.Ord).ThenBy(x => x.P.Code)
            .Select(x => x.P).ToList();
    }

    private sealed class EffRow
    {
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string Module { get; set; } = "";
        public int Ord { get; set; }
        public bool V { get; set; }
        public bool A { get; set; }
        public bool E { get; set; }
        public bool Ap { get; set; }
        public bool D { get; set; }
        public bool X { get; set; }
        public string Where { get; set; } = "";
    }
}
