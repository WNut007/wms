using Dapper;

namespace WMS.DAL.Repositories.Security.Org;

internal sealed partial class OrgRepository
{
    // What the login picker may offer this user.
    //   Warehouses: a role with no scope (or scoped to the company root) = every warehouse. A role scoped to a branch
    //               = the warehouses under it; to a warehouse = that warehouse; to a department = its warehouse.
    //               A user with no current role at all keeps the old behaviour (every warehouse) so existing
    //               accounts are not locked out by the upgrade. Storer users get no warehouse (they work in OMS).
    //   Storers:    AllOwners = every Storer, else the rows in security.UserOwners.
    public async Task<UserAccess> GetAccessAsync(Guid userId, CancellationToken ct = default)
    {
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(@"
SELECT UserType, AllOwners FROM security.Users WHERE Id = @userId;
SELECT ur.ScopeOrgUnitId, s.NodePath, s.Depth
FROM security.UserRoles ur
JOIN security.Roles r ON r.Id = ur.RoleId AND r.IsActive = 1
LEFT JOIN security.OrgUnits s ON s.Id = ur.ScopeOrgUnitId
WHERE ur.UserId = @userId
  AND (ur.ValidFrom IS NULL OR ur.ValidFrom <= SYSUTCDATETIME())
  AND (ur.ValidTo IS NULL OR CAST(ur.ValidTo AS DATE) >= CAST(SYSUTCDATETIME() AS DATE));
SELECT o.WarehouseId, o.NodePath FROM security.OrgUnits o WHERE o.WarehouseId IS NOT NULL;
SELECT OwnerId FROM security.UserOwners WHERE UserId = @userId;", new { userId }, cancellationToken: ct));
        var u = await m.ReadSingleOrDefaultAsync<(string UserType, bool AllOwners)>();
        var scopes = (await m.ReadAsync<(Guid? ScopeOrgUnitId, string? NodePath, int? Depth)>()).AsList();
        var whNodes = (await m.ReadAsync<(Guid WarehouseId, string NodePath)>()).AsList();
        var owners = (await m.ReadAsync<Guid>()).ToHashSet();
        if (u.UserType is null) return new UserAccess("Staff", new HashSet<Guid>(), new HashSet<Guid>());

        IReadOnlySet<Guid>? whs;
        if (u.UserType == "Storer") whs = new HashSet<Guid>();
        else if (scopes.Count == 0 || scopes.Any(s => s.ScopeOrgUnitId is null || s.Depth == 0)) whs = null;
        else
            whs = whNodes.Where(w => scopes.Any(s => s.NodePath is { } p
                    && (w.NodePath.StartsWith(p, StringComparison.Ordinal) || p.StartsWith(w.NodePath, StringComparison.Ordinal))))
                .Select(w => w.WarehouseId).ToHashSet();
        return new UserAccess(u.UserType, whs, u.AllOwners ? null : owners);
    }
}
