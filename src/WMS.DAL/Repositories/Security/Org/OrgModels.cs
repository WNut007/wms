namespace WMS.DAL.Repositories.Security.Org;

// Organisation chart, users and roles (migration 20261217_060, approved mockups/org-users-roles).

public sealed class OrgUnitRow
{
    public Guid Id { get; set; }
    public Guid? ParentId { get; set; }
    public string UnitType { get; set; } = "Department";
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? NameEn { get; set; }
    public Guid? WarehouseId { get; set; }
    public string? WarehouseCode { get; set; }
    public Guid? ManagerUserId { get; set; }
    public string? ManagerName { get; set; }
    public string? TaxBranchCode { get; set; }
    public string NodePath { get; set; } = "";
    public int Depth { get; set; }
    public int SortOrder { get; set; }
    public bool IsActive { get; set; }
    public int UserCount { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed record OrgUnitSave(Guid? Id, Guid? ParentId, string UnitType, string Code, string Name, string? NameEn,
    Guid? WarehouseId, Guid? ManagerUserId, string? TaxBranchCode, int SortOrder, bool IsActive);

public sealed class OrgUnitMember
{
    public Guid Id { get; set; }
    public string? FullName { get; set; }
    public string Email { get; set; } = "";
    public string? Position { get; set; }
    public string? EmployeeCode { get; set; }
    public string Why { get; set; } = "home";   // home | scope
    public string? RoleName { get; set; }
    public bool IsActive { get; set; }
}

public sealed record OrgUserFilter(string? Q = null, Guid? Unit = null, Guid? Role = null, string? Type = null,
    string? Status = null, int Page = 1, int Size = 50);

public sealed class OrgUserRow
{
    public Guid Id { get; set; }
    public string? FullName { get; set; }
    public string Email { get; set; } = "";
    public string? Position { get; set; }
    public string? EmployeeCode { get; set; }
    public Guid? HomeOrgUnitId { get; set; }
    public string? HomeUnitName { get; set; }
    public string UserType { get; set; } = "Staff";
    public bool AllOwners { get; set; }
    public string? OwnerCodes { get; set; }
    public string? RoleSummary { get; set; }
    public int RoleCount { get; set; }
    public DateTime? LastLoginAt { get; set; }
    public bool IsActive { get; set; }
    public DateTime? LockedUntil { get; set; }
    public string Status => !IsActive ? "Inactive" : LockedUntil > DateTime.UtcNow ? "Locked" : UserType == "Storer" ? "Storer" : "Active";
}

public sealed class OrgUserHeader
{
    public Guid Id { get; set; }
    public string Email { get; set; } = "";
    public string? FullName { get; set; }
    public string? Position { get; set; }
    public string? EmployeeCode { get; set; }
    public Guid? HomeOrgUnitId { get; set; }
    public string UserType { get; set; } = "Staff";
    public bool AllOwners { get; set; }
    public bool IsActive { get; set; }
    public bool MustChangePassword { get; set; }
    public DateTime? LastLoginAt { get; set; }
    public DateTime? LockedUntil { get; set; }
    public int FailedLoginAttempts { get; set; }
    public bool HasBadge { get; set; }
    public bool HasPin { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class OrgUserRoleRow
{
    public Guid Id { get; set; }
    public Guid RoleId { get; set; }
    public string RoleCode { get; set; } = "";
    public string RoleName { get; set; } = "";
    public Guid? ScopeOrgUnitId { get; set; }
    public string? ScopeName { get; set; }
    public string? ScopeType { get; set; }
    public DateTime? ValidFrom { get; set; }
    public DateTime? ValidTo { get; set; }
}

public sealed record OrgUserDetail(OrgUserHeader Header, IReadOnlyList<OrgUserRoleRow> Roles, IReadOnlyList<Guid> OwnerIds);

public sealed record OrgUserRoleSave(Guid RoleId, Guid? ScopeOrgUnitId, DateTime? ValidFrom, DateTime? ValidTo);

public sealed record OrgUserSave(Guid? Id, string Email, string? FullName, string? Position, string? EmployeeCode,
    Guid? HomeOrgUnitId, string UserType, bool AllOwners, IReadOnlyList<Guid>? OwnerIds, bool IsActive,
    IReadOnlyList<OrgUserRoleSave>? Roles, string? Password);

/// <summary>One function the user can use, with the 6 flags OR-ed over roles and where each grant applies.</summary>
public sealed class EffectivePermission
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Module { get; set; } = "";
    public bool View { get; set; }
    public bool Add { get; set; }
    public bool Edit { get; set; }
    public bool Approve { get; set; }
    public bool Delete { get; set; }
    public bool Export { get; set; }
    public List<string> Where { get; set; } = new();
}

public sealed class OrgRoleRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool IsSystemRole { get; set; }
    public bool IsActive { get; set; }
    public int UserCount { get; set; }
    public int PermCount { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class OrgRolePerm
{
    public Guid FunctionId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Module { get; set; } = "";
    public int DisplayOrder { get; set; }
    public bool View { get; set; }
    public bool Add { get; set; }
    public bool Edit { get; set; }
    public bool Approve { get; set; }
    public bool Delete { get; set; }
    public bool Export { get; set; }
}

public sealed class OrgRoleUser
{
    public Guid Id { get; set; }
    public string? FullName { get; set; }
    public string Email { get; set; } = "";
    public string? ScopeName { get; set; }
    public bool IsActive { get; set; }
}

public sealed record OrgRoleDetail(OrgRoleRow Role, IReadOnlyList<OrgRolePerm> Perms, IReadOnlyList<OrgRoleUser> Users);

public sealed record OrgRolePermSave(Guid FunctionId, bool View, bool Add, bool Edit, bool Approve, bool Delete, bool Export);

public sealed record OrgRoleSave(Guid? Id, string Code, string Name, string? Description, bool IsActive, IReadOnlyList<OrgRolePermSave>? Perms);

public sealed record OrgLookup(Guid Id, string Code, string Name);

/// <summary>Who may see what at login: warehouses (null = all) and Storers (null = all).</summary>
public sealed record UserAccess(string UserType, IReadOnlySet<Guid>? WarehouseIds, IReadOnlySet<Guid>? OwnerIds);
