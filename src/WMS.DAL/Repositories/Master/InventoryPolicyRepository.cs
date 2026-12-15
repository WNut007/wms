using System.Data;
using Dapper;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Master;

// master.InventoryPolicies row. OwnerId / ProductId NULL = wider scope.
public sealed class InventoryPolicyRow
{
    public Guid Id { get; set; }
    public Guid? OwnerId { get; set; }
    public string? OwnerCode { get; set; }
    public Guid? ProductId { get; set; }
    public string? ProductCode { get; set; }
    public string? AllocationStrategy { get; set; }
    public int? MinRemainingShelfLifeDays { get; set; }
    public Guid? LotAttributeTemplateId { get; set; }
    public string? LotAttributeTemplateCode { get; set; }
    public bool IsActive { get; set; }
}

// Effective policy for one (Owner, Product): each field taken from the most specific
// row that sets it — Owner+Product > Product > Owner > tenant default.
public sealed record EffectiveInventoryPolicy(
    string AllocationStrategy,
    int MinRemainingShelfLifeDays,
    Guid? LotAttributeTemplateId)
{
    public static readonly EffectiveInventoryPolicy Default = new("FIFO", 0, null);

    public static EffectiveInventoryPolicy Merge(IEnumerable<InventoryPolicyRow> rows)
    {
        var ordered = rows
            .Where(r => r.IsActive)
            .OrderByDescending(r => (r.ProductId.HasValue ? 2 : 0) + (r.OwnerId.HasValue ? 1 : 0))
            .ToList();
        return new EffectiveInventoryPolicy(
            ordered.Select(r => r.AllocationStrategy).FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? Default.AllocationStrategy,
            ordered.Select(r => r.MinRemainingShelfLifeDays).FirstOrDefault(d => d.HasValue) ?? 0,
            ordered.Select(r => r.LotAttributeTemplateId).FirstOrDefault(t => t.HasValue));
    }
}

public interface IInventoryPolicyRepository
{
    Task<EffectiveInventoryPolicy> ResolveAsync(Guid ownerId, Guid productId, CancellationToken ct = default);
    Task<IReadOnlyList<InventoryPolicyRow>> ListAsync(CancellationToken ct = default);
    // Insert-or-update the row for this exact scope (null = wider scope).
    Task<Guid> UpsertAsync(InventoryPolicyRow row, Guid? userId, CancellationToken ct = default);
    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);
}

public interface IInventoryPolicyRepositoryFactory
{
    IInventoryPolicyRepository For(Guid tenantId);
}

public sealed class InventoryPolicyRepositoryFactory : IInventoryPolicyRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public InventoryPolicyRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IInventoryPolicyRepository For(Guid tenantId) => new InventoryPolicyRepository(_cf.CreateConnection(tenantId));
}

internal sealed class InventoryPolicyRepository : IInventoryPolicyRepository
{
    private readonly IDbConnection _c;
    public InventoryPolicyRepository(IDbConnection c) => _c = c;

    // Up to 4 rows, all seeks on UX_InventoryPolicies_Scope (OwnerId, ProductId).
    public async Task<EffectiveInventoryPolicy> ResolveAsync(Guid ownerId, Guid productId, CancellationToken ct = default)
    {
        var rows = await _c.QueryAsync<InventoryPolicyRow>(new CommandDefinition(@"
SELECT Id, OwnerId, ProductId, AllocationStrategy, MinRemainingShelfLifeDays, LotAttributeTemplateId, IsActive
FROM master.InventoryPolicies
WHERE (OwnerId = @ownerId AND ProductId = @productId)
   OR (OwnerId IS NULL   AND ProductId = @productId)
   OR (OwnerId = @ownerId AND ProductId IS NULL)
   OR (OwnerId IS NULL   AND ProductId IS NULL);", new { ownerId, productId }, cancellationToken: ct));
        return EffectiveInventoryPolicy.Merge(rows);
    }

    public async Task<IReadOnlyList<InventoryPolicyRow>> ListAsync(CancellationToken ct = default) =>
        (await _c.QueryAsync<InventoryPolicyRow>(new CommandDefinition(@"
SELECT p.Id, p.OwnerId, o.Code AS OwnerCode, p.ProductId, pr.Code AS ProductCode,
       p.AllocationStrategy, p.MinRemainingShelfLifeDays, p.LotAttributeTemplateId,
       t.Code AS LotAttributeTemplateCode, p.IsActive
FROM master.InventoryPolicies p
LEFT JOIN master.Owners o ON o.Id = p.OwnerId
LEFT JOIN master.Products pr ON pr.Id = p.ProductId
LEFT JOIN master.LotAttributeTemplates t ON t.Id = p.LotAttributeTemplateId
ORDER BY CASE WHEN p.OwnerId IS NULL AND p.ProductId IS NULL THEN 0 ELSE 1 END, o.Code, pr.Code;",
            cancellationToken: ct))).AsList();

    public Task<Guid> UpsertAsync(InventoryPolicyRow row, Guid? userId, CancellationToken ct = default) =>
        _c.QuerySingleAsync<Guid>(new CommandDefinition(@"
SET XACT_ABORT ON;
BEGIN TRAN;
DECLARE @id UNIQUEIDENTIFIER;
SELECT @id = Id FROM master.InventoryPolicies WITH (UPDLOCK, HOLDLOCK)
WHERE ((@OwnerId IS NULL AND OwnerId IS NULL) OR OwnerId = @OwnerId)
  AND ((@ProductId IS NULL AND ProductId IS NULL) OR ProductId = @ProductId);
IF @id IS NULL
BEGIN
    SET @id = NEWID();
    INSERT INTO master.InventoryPolicies (Id, OwnerId, ProductId, AllocationStrategy, MinRemainingShelfLifeDays,
        LotAttributeTemplateId, IsActive, CreatedBy)
    VALUES (@id, @OwnerId, @ProductId, @AllocationStrategy, @MinRemainingShelfLifeDays,
        @LotAttributeTemplateId, @IsActive, @UserId);
END
ELSE
    UPDATE master.InventoryPolicies SET AllocationStrategy = @AllocationStrategy,
        MinRemainingShelfLifeDays = @MinRemainingShelfLifeDays, LotAttributeTemplateId = @LotAttributeTemplateId,
        IsActive = @IsActive, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @UserId, Version = Version + 1
    WHERE Id = @id;
COMMIT;
SELECT @id;",
            new
            {
                row.OwnerId, row.ProductId, row.AllocationStrategy, row.MinRemainingShelfLifeDays,
                row.LotAttributeTemplateId, row.IsActive, UserId = userId,
            }, cancellationToken: ct));

    // The tenant default row (both NULL) cannot be deleted, only edited.
    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default) =>
        await _c.ExecuteAsync(new CommandDefinition(
            "DELETE FROM master.InventoryPolicies WHERE Id = @id AND (OwnerId IS NOT NULL OR ProductId IS NOT NULL);",
            new { id }, cancellationToken: ct)) > 0;
}
