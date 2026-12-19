using System.Data;
using Dapper;
using WMS.Common.Auth;

namespace WMS.DAL.Repositories.Security;

// Resolves every effective (Function, Action) permission for one user
// in a single round-trip. The SQL aggregates flags with MAX so a user
// holding multiple roles gets the union of grants — any role with
// CanView wins over the others' zeros. The C# half then expands one
// row-with-flags into up to five UserPermission tuples.
//
// Inactive functions (security.Functions.IsActive = 0) are excluded
// from the result; revoking a function disables it everywhere without
// having to delete row-level grants.
//
// ADMIN bypass: a user holding the ADMIN role gets every action on
// every active function, whatever RoleFunctionPermissions says. This is
// the bypass migration 043 and the phase notes assume ("ADMIN via BLL
// bypass"); before it existed, functions seeded after 042 (REPORTS.VIEW,
// OMS.*) were invisible to ADMIN. Same role code as SecurityService's
// last-admin guard.
internal sealed class PermissionRepository : IPermissionRepository
{
    private const string AdminRoleCode = "ADMIN";

    private const string ScopeFilter = @"(ur.ValidFrom IS NULL OR ur.ValidFrom <= SYSUTCDATETIME())
        AND (ur.ValidTo IS NULL OR CAST(ur.ValidTo AS DATE) >= CAST(SYSUTCDATETIME() AS DATE))
        AND (@wh IS NULL OR ur.ScopeOrgUnitId IS NULL
             OR EXISTS (SELECT 1 FROM security.OrgUnits s JOIN security.OrgUnits w ON w.WarehouseId = @wh
                        WHERE s.Id = ur.ScopeOrgUnitId
                          AND (w.NodePath LIKE s.NodePath + '%' OR s.NodePath LIKE w.NodePath + '%')))";

    private readonly IDbConnection _connection;

    public PermissionRepository(IDbConnection connection) => _connection = connection;

    public Task<IReadOnlyList<UserPermission>> GetForUserAsync(
        Guid userId,
        CancellationToken ct = default) => GetForUserAtAsync(userId, null, ct);

    // Scoped roles (migration 20261217_060): a role given at a branch / warehouse / department counts only
    // when the user works in a warehouse inside that part of the org chart (or the department's own
    // warehouse). warehouseId null (OMS, no warehouse picked) = every role the user holds. Roles outside
    // their ValidFrom / ValidTo dates never count.
    public async Task<IReadOnlyList<UserPermission>> GetForUserAtAsync(
        Guid userId,
        Guid? warehouseId,
        CancellationToken ct = default)
    {
        var rows = await _connection.QueryAsync<FunctionPermissionRow>(new CommandDefinition(
            @"SELECT g.FunctionCode,
                     MAX(g.CanView)    AS CanView,
                     MAX(g.CanAdd)     AS CanAdd,
                     MAX(g.CanEdit)    AS CanEdit,
                     MAX(g.CanDelete)  AS CanDelete,
                     MAX(g.CanApprove) AS CanApprove,
                     MAX(g.CanExport)  AS CanExport
              FROM (
                  SELECT f.Code AS FunctionCode,
                         CASE WHEN rfp.CanView    = 1 THEN 1 ELSE 0 END AS CanView,
                         CASE WHEN rfp.CanAdd     = 1 THEN 1 ELSE 0 END AS CanAdd,
                         CASE WHEN rfp.CanEdit    = 1 THEN 1 ELSE 0 END AS CanEdit,
                         CASE WHEN rfp.CanDelete  = 1 THEN 1 ELSE 0 END AS CanDelete,
                         CASE WHEN rfp.CanApprove = 1 THEN 1 ELSE 0 END AS CanApprove,
                         CASE WHEN rfp.CanExport  = 1 THEN 1 ELSE 0 END AS CanExport
                  FROM security.UserRoles ur
                  JOIN security.RoleFunctionPermissions rfp ON rfp.RoleId = ur.RoleId
                  JOIN security.Functions f ON f.Id = rfp.FunctionId
                  WHERE ur.UserId = @userId
                    AND f.IsActive = 1
                    AND " + ScopeFilter + @"
                  UNION ALL
                  SELECT f.Code, 1, 1, 1, 1, 1, 1
                  FROM security.Functions f
                  WHERE f.IsActive = 1
                    AND EXISTS (SELECT 1
                                FROM security.UserRoles ur
                                JOIN security.Roles r ON r.Id = ur.RoleId
                                WHERE ur.UserId = @userId
                                  AND r.Code = @adminRoleCode
                                  AND " + ScopeFilter + @")
              ) g
              GROUP BY g.FunctionCode",
            new { userId, adminRoleCode = AdminRoleCode, wh = warehouseId },
            cancellationToken: ct));

        var perms = new List<UserPermission>();
        foreach (var row in rows)
        {
            if (row.CanView)    perms.Add(new UserPermission(row.FunctionCode, PermissionAction.View));
            if (row.CanAdd)     perms.Add(new UserPermission(row.FunctionCode, PermissionAction.Add));
            if (row.CanEdit)    perms.Add(new UserPermission(row.FunctionCode, PermissionAction.Edit));
            if (row.CanDelete)  perms.Add(new UserPermission(row.FunctionCode, PermissionAction.Delete));
            if (row.CanApprove) perms.Add(new UserPermission(row.FunctionCode, PermissionAction.Approve));
            if (row.CanExport)  perms.Add(new UserPermission(row.FunctionCode, PermissionAction.Export));
        }
        return perms;
    }

    private sealed class FunctionPermissionRow
    {
        public string FunctionCode { get; set; } = "";
        public bool CanView { get; set; }
        public bool CanAdd { get; set; }
        public bool CanEdit { get; set; }
        public bool CanDelete { get; set; }
        public bool CanApprove { get; set; }
        public bool CanExport { get; set; }
    }
}
