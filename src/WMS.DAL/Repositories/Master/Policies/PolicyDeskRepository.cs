using System.Data;
using Dapper;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Master.Policies;

// One scope on the stock policy page: tenant default (Level 0), a Storer (1), a SKU (2) or a SKU of one Storer (3).
// Policy columns are the scope's own values (NULL = inherit); Storers without a row come back with Id NULL.
public sealed class PolicyScopeRow : InventoryPolicyRow
{
    public int Level { get; set; }
    public string? OwnerName { get; set; }
    public string? ProductName { get; set; }
    public Guid? ProductOwnerId { get; set; }
    public string? ProductOwnerCode { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedByName { get; set; }
}

public sealed record PolicyProduct(Guid Id, string Code, string Name, Guid OwnerId, string OwnerCode);

public interface IPolicyDeskRepository
{
    // Tenant default + every active Storer + every SKU-level row. Explicit rows only, so this stays small.
    Task<IReadOnlyList<PolicyScopeRow>> ListAsync(CancellationToken ct = default);
    Task<PolicyProduct?> FindProductAsync(string code, CancellationToken ct = default);
    Task<PolicyProduct?> GetProductAsync(Guid id, CancellationToken ct = default);
    // Stock on hand of one SKU, or of the whole tenant when productId is null (asked before tightening serial rules).
    Task<decimal> ProductStockQtyAsync(Guid? productId, CancellationToken ct = default);
    // Writes every policy column of this exact scope; a non-default row that carries nothing is removed.
    Task<Guid?> SaveAsync(Guid? ownerId, Guid? productId, InventoryPolicyRow v, Guid? userId, CancellationToken ct = default);
}

public interface IPolicyDeskRepositoryFactory { IPolicyDeskRepository For(Guid tenantId); }

public sealed class PolicyDeskRepositoryFactory : IPolicyDeskRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public PolicyDeskRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IPolicyDeskRepository For(Guid tenantId) => new PolicyDeskRepository(_cf.CreateConnection(tenantId));
}

internal sealed class PolicyDeskRepository : IPolicyDeskRepository
{
    private readonly IDbConnection _c;
    public PolicyDeskRepository(IDbConnection c) => _c = c;

    private const string Cols = @"p.Id, p.OwnerId, p.ProductId, p.AllocationStrategy, p.MinRemainingShelfLifeDays, p.LotAttributeTemplateId,
       t.Code AS LotAttributeTemplateCode, ISNULL(p.IsActive, 1) AS IsActive, p.SerialInbound, p.SerialOutbound, p.SerialCheck,
       p.SerialCheckLocation, p.SerialCheckLot, p.SerialPerLevel, p.SerialPattern, p.SerialMinLen, p.SerialMaxLen,
       p.SerialNormalize, p.SerialAllowPaste, p.SerialLegacy, ISNULL(p.UpdatedAt, p.CreatedAt) AS UpdatedAt,
       COALESCE(u.FullName, u.Email) AS UpdatedByName";

    // 3 seeks/scans: the default row (UX_InventoryPolicies_Scope), Storers (small) left-joined to their row
    // (UX seek per owner), SKU rows (IX_InventoryPolicies_Product filtered on ProductId IS NOT NULL).
    public async Task<IReadOnlyList<PolicyScopeRow>> ListAsync(CancellationToken ct = default)
    {
        var sql = $@"
SELECT 0 AS Level, {Cols}
FROM (SELECT 1 AS x) d
LEFT JOIN master.InventoryPolicies p ON p.OwnerId IS NULL AND p.ProductId IS NULL
LEFT JOIN master.LotAttributeTemplates t ON t.Id = p.LotAttributeTemplateId
LEFT JOIN security.Users u ON u.Id = ISNULL(p.UpdatedBy, p.CreatedBy);

SELECT 1 AS Level, {Cols.Replace("p.OwnerId,", "o.Id AS OwnerId,")}, o.Code AS OwnerCode, o.Name AS OwnerName
FROM master.Owners o
LEFT JOIN master.InventoryPolicies p ON p.OwnerId = o.Id AND p.ProductId IS NULL
LEFT JOIN master.LotAttributeTemplates t ON t.Id = p.LotAttributeTemplateId
LEFT JOIN security.Users u ON u.Id = ISNULL(p.UpdatedBy, p.CreatedBy)
WHERE o.OwnerType IN ('Self','Customer3PL','VMI') AND o.Status <> 'Inactive'
ORDER BY o.Code;

SELECT CASE WHEN p.OwnerId IS NULL THEN 2 ELSE 3 END AS Level, {Cols}, o.Code AS OwnerCode, o.Name AS OwnerName,
       pr.Code AS ProductCode, pr.Name AS ProductName, pr.OwnerId AS ProductOwnerId, po.Code AS ProductOwnerCode
FROM master.InventoryPolicies p
JOIN master.Products pr ON pr.Id = p.ProductId
LEFT JOIN master.Owners po ON po.Id = pr.OwnerId
LEFT JOIN master.Owners o ON o.Id = p.OwnerId
LEFT JOIN master.LotAttributeTemplates t ON t.Id = p.LotAttributeTemplateId
LEFT JOIN security.Users u ON u.Id = ISNULL(p.UpdatedBy, p.CreatedBy)
WHERE p.ProductId IS NOT NULL
ORDER BY pr.Code;";
        using var m = await _c.QueryMultipleAsync(new CommandDefinition(sql, cancellationToken: ct));
        var list = new List<PolicyScopeRow>();
        list.AddRange(await m.ReadAsync<PolicyScopeRow>());
        list.AddRange(await m.ReadAsync<PolicyScopeRow>());
        list.AddRange(await m.ReadAsync<PolicyScopeRow>());
        return list;
    }

    public Task<PolicyProduct?> FindProductAsync(string code, CancellationToken ct = default) =>
        _c.QueryFirstOrDefaultAsync<PolicyProduct?>(new CommandDefinition(@"
SELECT TOP 1 pr.Id, pr.Code, pr.Name, pr.OwnerId, o.Code AS OwnerCode
FROM master.Products pr JOIN master.Owners o ON o.Id = pr.OwnerId
WHERE pr.Code = @code;", new { code = code.Trim() }, cancellationToken: ct));

    public Task<PolicyProduct?> GetProductAsync(Guid id, CancellationToken ct = default) =>
        _c.QueryFirstOrDefaultAsync<PolicyProduct?>(new CommandDefinition(@"
SELECT pr.Id, pr.Code, pr.Name, pr.OwnerId, o.Code AS OwnerCode
FROM master.Products pr JOIN master.Owners o ON o.Id = pr.OwnerId WHERE pr.Id = @id;", new { id }, cancellationToken: ct));

    public Task<decimal> ProductStockQtyAsync(Guid? productId, CancellationToken ct = default) =>
        _c.ExecuteScalarAsync<decimal>(new CommandDefinition(productId is null
            ? "SELECT COALESCE(SUM(QuantityOnHand), 0) FROM inventory.Stock;"
            : "SELECT COALESCE(SUM(QuantityOnHand), 0) FROM inventory.Stock WHERE ProductId = @productId;", new { productId }, cancellationToken: ct));

    public Task<Guid?> SaveAsync(Guid? ownerId, Guid? productId, InventoryPolicyRow v, Guid? userId, CancellationToken ct = default) =>
        _c.QuerySingleAsync<Guid?>(new CommandDefinition(@"
SET XACT_ABORT ON;
BEGIN TRAN;
DECLARE @id UNIQUEIDENTIFIER;
SELECT @id = Id FROM master.InventoryPolicies WITH (UPDLOCK, HOLDLOCK)
WHERE ((@ownerId IS NULL AND OwnerId IS NULL) OR OwnerId = @ownerId)
  AND ((@productId IS NULL AND ProductId IS NULL) OR ProductId = @productId);
DECLARE @empty BIT = CASE WHEN (@ownerId IS NOT NULL OR @productId IS NOT NULL)
    AND @AllocationStrategy IS NULL AND @MinRemainingShelfLifeDays IS NULL AND @LotAttributeTemplateId IS NULL
    AND @SerialInbound IS NULL AND @SerialOutbound IS NULL AND @SerialCheck IS NULL AND @SerialCheckLocation IS NULL
    AND @SerialCheckLot IS NULL AND @SerialPerLevel IS NULL AND @SerialPattern IS NULL AND @SerialMinLen IS NULL
    AND @SerialMaxLen IS NULL AND @SerialNormalize IS NULL AND @SerialAllowPaste IS NULL THEN 1 ELSE 0 END;
IF @empty = 1
BEGIN
    DELETE master.InventoryPolicies WHERE Id = @id;
    SET @id = NULL;
END
ELSE
BEGIN
    IF @id IS NULL
    BEGIN
        SET @id = NEWID();
        INSERT INTO master.InventoryPolicies (Id, OwnerId, ProductId, IsActive, CreatedBy) VALUES (@id, @ownerId, @productId, 1, @userId);
    END
    UPDATE master.InventoryPolicies SET AllocationStrategy = @AllocationStrategy, MinRemainingShelfLifeDays = @MinRemainingShelfLifeDays,
        LotAttributeTemplateId = @LotAttributeTemplateId, SerialInbound = @SerialInbound, SerialOutbound = @SerialOutbound,
        SerialCheck = @SerialCheck, SerialCheckLocation = @SerialCheckLocation, SerialCheckLot = @SerialCheckLot,
        SerialPerLevel = @SerialPerLevel, SerialPattern = @SerialPattern, SerialMinLen = @SerialMinLen, SerialMaxLen = @SerialMaxLen,
        SerialNormalize = @SerialNormalize, SerialAllowPaste = @SerialAllowPaste, SerialLegacy = @SerialLegacy, IsActive = 1,
        UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
    WHERE Id = @id;
END
COMMIT;
SELECT @id;",
            new
            {
                ownerId, productId, userId, v.AllocationStrategy, v.MinRemainingShelfLifeDays, v.LotAttributeTemplateId,
                v.SerialInbound, v.SerialOutbound, v.SerialCheck, v.SerialCheckLocation, v.SerialCheckLot, v.SerialPerLevel,
                SerialPattern = string.IsNullOrWhiteSpace(v.SerialPattern) ? null : v.SerialPattern.Trim(),
                v.SerialMinLen, v.SerialMaxLen, v.SerialNormalize, v.SerialAllowPaste, v.SerialLegacy,
            }, cancellationToken: ct));
}
