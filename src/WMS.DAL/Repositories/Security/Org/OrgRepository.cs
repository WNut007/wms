using System.Data;
using Dapper;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Security.Org;

// Organisation chart + users + roles (migration 20261217_060). One repository, split by subject:
//   OrgRepository.Units.cs   tree (บริษัท > สาขา / คลัง > แผนก), warehouse sync, moves keep NodePath in step
//   OrgRepository.Users.cs   users with role + scope rows, Storer limits, effective permissions
//   OrgRepository.Roles.cs   roles with the 6-flag matrix (custom roles; system roles read-only)
//   OrgRepository.Access.cs  what a user may pick at login (warehouses / Storers)
public interface IOrgRepository
{
    // units
    Task SyncWarehousesAsync(Guid? user, CancellationToken ct = default);
    Task<IReadOnlyList<OrgUnitRow>> GetTreeAsync(CancellationToken ct = default);
    Task<OrgUnitRow?> GetUnitAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<OrgUnitMember>> GetUnitMembersAsync(Guid id, CancellationToken ct = default);
    Task<Guid> SaveUnitAsync(OrgUnitSave s, Guid? user, CancellationToken ct = default);
    Task DeleteUnitAsync(Guid id, CancellationToken ct = default);

    // users
    Task<Common.PagedResult<OrgUserRow>> GetUsersAsync(OrgUserFilter f, CancellationToken ct = default);
    Task<OrgUserDetail?> GetUserAsync(Guid id, CancellationToken ct = default);
    Task<Guid> SaveUserAsync(OrgUserSave s, string? passwordHash, Guid tenantId, Guid? actor, CancellationToken ct = default);
    Task SetPasswordAsync(Guid id, string passwordHash, CancellationToken ct = default);
    Task UnlockAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<EffectivePermission>> GetEffectivePermissionsAsync(Guid userId, CancellationToken ct = default);

    // roles
    Task<IReadOnlyList<OrgRoleRow>> GetRolesAsync(CancellationToken ct = default);
    Task<OrgRoleDetail?> GetRoleAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<OrgRolePerm>> GetBlankPermsAsync(CancellationToken ct = default);
    Task<Guid> SaveRoleAsync(OrgRoleSave s, Guid? actor, CancellationToken ct = default);
    Task DeleteRoleAsync(Guid id, CancellationToken ct = default);

    // lookups + access
    Task<IReadOnlyList<OrgLookup>> GetOwnersAsync(CancellationToken ct = default);
    Task<IReadOnlyList<OrgLookup>> GetWarehousesAsync(CancellationToken ct = default);
    Task<UserAccess> GetAccessAsync(Guid userId, CancellationToken ct = default);
}

public interface IOrgRepositoryFactory { IOrgRepository For(Guid tenantId); }

public sealed class OrgRepositoryFactory : IOrgRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    private readonly IMasterConnectionFactory _master;
    public OrgRepositoryFactory(ITenantConnectionFactory cf, IMasterConnectionFactory master) { _cf = cf; _master = master; }
    public IOrgRepository For(Guid tenantId) => new OrgRepository(_cf.CreateConnection(tenantId), _master);
}

/// <summary>Business-rule refusal with a message for the user (Thai). Controllers turn it into 400.</summary>
public sealed class OrgRuleException : Exception
{
    public OrgRuleException(string message) : base(message) { }
}

internal sealed partial class OrgRepository : IOrgRepository
{
    private readonly IDbConnection _db;
    private readonly IMasterConnectionFactory _master;

    public OrgRepository(IDbConnection db, IMasterConnectionFactory master) { _db = db; _master = master; }

    private static string Hex(Guid id) => id.ToString("N");

    private IDbTransaction Begin()
    {
        if (_db.State != ConnectionState.Open) _db.Open();
        return _db.BeginTransaction();
    }

    public async Task<IReadOnlyList<OrgLookup>> GetOwnersAsync(CancellationToken ct = default) =>
        (await _db.QueryAsync<OrgLookup>(new CommandDefinition(
            "SELECT Id, Code, Name FROM master.Owners WHERE IsActive = 1 AND OwnerType <> 'Supplier' ORDER BY Code", cancellationToken: ct))).AsList();

    public async Task<IReadOnlyList<OrgLookup>> GetWarehousesAsync(CancellationToken ct = default) =>
        (await _db.QueryAsync<OrgLookup>(new CommandDefinition(
            "SELECT Id, Code, Name FROM master.Warehouses ORDER BY Code", cancellationToken: ct))).AsList();
}
