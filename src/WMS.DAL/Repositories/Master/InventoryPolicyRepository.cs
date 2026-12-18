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
    // Serial config (NULL = inherit from the wider scope).
    public string? SerialInbound { get; set; }
    public string? SerialOutbound { get; set; }
    public string? SerialCheck { get; set; }
    public bool? SerialCheckLocation { get; set; }
    public bool? SerialCheckLot { get; set; }
    public string? SerialPerLevel { get; set; }
    public string? SerialPattern { get; set; }
    public byte? SerialMinLen { get; set; }
    public byte? SerialMaxLen { get; set; }
    public bool? SerialNormalize { get; set; }
    public bool? SerialAllowPaste { get; set; }
    public string? SerialLegacy { get; set; }
}

// SKU of a Storer that sets its own serial rule (Storer page list).
public sealed class SerialSkuRow
{
    public Guid ProductId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? SerialInbound { get; set; }
    public string? SerialOutbound { get; set; }
    public string? SerialCheck { get; set; }
    public string? SerialPerLevel { get; set; }
}

// Effective serial rules for one (Owner, Product).
public sealed record SerialPolicy(
    string Inbound, string Outbound, string Check, bool CheckLocation, bool CheckLot, string PerLevel,
    string? Pattern, int? MinLen, int? MaxLen, bool Normalize, bool AllowPaste)
{
    public static readonly SerialPolicy None = new("None", "None", "None", false, false, "Base", null, null, null, true, true);
    public bool InboundOn => Inbound is "Optional" or "Required";
    public bool PickScan => Outbound is "Pick" or "PickPack";
    public bool PackScan => Outbound is "Pack" or "PickPack";
    public bool Any => InboundOn || Outbound != "None";
    // Stock on hand before serial tracking started may pass Strict checks (with a warning).
    public bool LegacyExempt { get; init; }

    // Trim (+ upper when Normalize) then check length / pattern. Returns the clean serial or an error.
    public (string? Serial, string? Error) Clean(string? raw)
    {
        var s = (raw ?? "").Trim();
        if (Normalize) s = s.ToUpperInvariant();
        if (s.Length == 0) return (null, "Serial ว่าง");
        if (s.Length > 100) return (null, "Serial ยาวเกิน 100 ตัวอักษร");
        if (MinLen is { } mn && s.Length < mn) return (null, $"Serial สั้นกว่า {mn} ตัวอักษร");
        if (MaxLen is { } mx && s.Length > mx) return (null, $"Serial ยาวกว่า {mx} ตัวอักษร");
        if (!string.IsNullOrWhiteSpace(Pattern))
        {
            try
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(s, "^(?:" + Pattern + ")$", System.Text.RegularExpressions.RegexOptions.None,
                        TimeSpan.FromMilliseconds(50)))
                    return (null, "Serial ไม่ตรงรูปแบบที่ตั้งไว้");
            }
            catch (ArgumentException) { }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return (null, "Serial ไม่ตรงรูปแบบที่ตั้งไว้"); }
        }
        return (s, null);
    }
}

// Effective policy for one (Owner, Product): each field taken from the most specific
// row that sets it — Owner+Product > Product > Owner > tenant default.
public sealed record EffectiveInventoryPolicy(
    string AllocationStrategy,
    int MinRemainingShelfLifeDays,
    Guid? LotAttributeTemplateId,
    SerialPolicy Serial)
{
    public static readonly EffectiveInventoryPolicy Default = new("FIFO", 0, null, SerialPolicy.None);

    public static EffectiveInventoryPolicy Merge(IEnumerable<InventoryPolicyRow> rows)
    {
        var ordered = rows
            .Where(r => r.IsActive)
            .OrderByDescending(r => (r.ProductId.HasValue ? 2 : 0) + (r.OwnerId.HasValue ? 1 : 0))
            .ToList();
        return new EffectiveInventoryPolicy(
            ordered.Select(r => r.AllocationStrategy).FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? Default.AllocationStrategy,
            ordered.Select(r => r.MinRemainingShelfLifeDays).FirstOrDefault(d => d.HasValue) ?? 0,
            ordered.Select(r => r.LotAttributeTemplateId).FirstOrDefault(t => t.HasValue),
            MergeSerial(ordered));
    }

    // Each serial field from the most specific row that sets it.
    public static SerialPolicy MergeSerial(IReadOnlyList<InventoryPolicyRow> ordered)
    {
        string S(Func<InventoryPolicyRow, string?> f, string d) => ordered.Select(f).FirstOrDefault(v => !string.IsNullOrEmpty(v)) ?? d;
        bool B(Func<InventoryPolicyRow, bool?> f, bool d) => ordered.Select(f).FirstOrDefault(v => v.HasValue) ?? d;
        int? N(Func<InventoryPolicyRow, byte?> f) => ordered.Select(f).FirstOrDefault(v => v.HasValue);
        return new SerialPolicy(S(r => r.SerialInbound, "None"), S(r => r.SerialOutbound, "None"), S(r => r.SerialCheck, "None"),
            B(r => r.SerialCheckLocation, false), B(r => r.SerialCheckLot, false), S(r => r.SerialPerLevel, "Base"),
            ordered.Select(r => r.SerialPattern).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)),
            N(r => r.SerialMinLen), N(r => r.SerialMaxLen), B(r => r.SerialNormalize, true), B(r => r.SerialAllowPaste, true))
        { LegacyExempt = S(r => r.SerialLegacy, "") == "Exempt" };
    }
}

public interface IInventoryPolicyRepository
{
    Task<EffectiveInventoryPolicy> ResolveAsync(Guid ownerId, Guid productId, CancellationToken ct = default);
    // Serial rules for many products of one owner in one round trip (receive grid, pick job).
    Task<IReadOnlyDictionary<Guid, SerialPolicy>> ResolveSerialAsync(Guid ownerId, IEnumerable<Guid> productIds, CancellationToken ct = default);
    // Owner-level (Storer default) serial row; null fields = inherit tenant default.
    Task<InventoryPolicyRow?> GetScopeAsync(Guid? ownerId, Guid? productId, CancellationToken ct = default);
    Task<IReadOnlyList<SerialSkuRow>> ListSerialSkusAsync(Guid ownerId, CancellationToken ct = default);
    Task SaveSerialAsync(Guid? ownerId, Guid? productId, InventoryPolicyRow serial, Guid? userId, CancellationToken ct = default);
    // Qty on hand of a Storer (IX_Stock_Owner...) — asked before tightening serial rules.
    Task<decimal> OwnerStockQtyAsync(Guid ownerId, CancellationToken ct = default);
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
SELECT Id, OwnerId, ProductId, AllocationStrategy, MinRemainingShelfLifeDays, LotAttributeTemplateId, IsActive," + SerialCols + @"
FROM master.InventoryPolicies
WHERE (OwnerId = @ownerId AND ProductId = @productId)
   OR (OwnerId IS NULL   AND ProductId = @productId)
   OR (OwnerId = @ownerId AND ProductId IS NULL)
   OR (OwnerId IS NULL   AND ProductId IS NULL);", new { ownerId, productId }, cancellationToken: ct));
        return EffectiveInventoryPolicy.Merge(rows);
    }

    private const string SerialCols = @"
       SerialInbound, SerialOutbound, SerialCheck, SerialCheckLocation, SerialCheckLot, SerialPerLevel, SerialPattern,
       SerialMinLen, SerialMaxLen, SerialNormalize, SerialAllowPaste, SerialLegacy";

    // Owner rows + tenant default once, product rows by seek on UX_InventoryPolicies_Scope / IX_InventoryPolicies_Product.
    public async Task<IReadOnlyDictionary<Guid, SerialPolicy>> ResolveSerialAsync(Guid ownerId, IEnumerable<Guid> productIds,
        CancellationToken ct = default)
    {
        var ids = productIds.Distinct().ToArray();
        var result = new Dictionary<Guid, SerialPolicy>();
        if (ids.Length == 0) return result;
        var rows = (await _c.QueryAsync<InventoryPolicyRow>(new CommandDefinition(@"
SELECT Id, OwnerId, ProductId, IsActive," + SerialCols + @"
FROM master.InventoryPolicies
WHERE IsActive = 1 AND (OwnerId = @ownerId OR OwnerId IS NULL) AND (ProductId IS NULL OR ProductId IN @ids);",
            new { ownerId, ids }, cancellationToken: ct))).AsList();
        foreach (var pid in ids)
        {
            var ordered = rows.Where(r => r.ProductId is null || r.ProductId == pid)
                .OrderByDescending(r => (r.ProductId.HasValue ? 2 : 0) + (r.OwnerId.HasValue ? 1 : 0)).ToList();
            result[pid] = EffectiveInventoryPolicy.MergeSerial(ordered);
        }
        return result;
    }

    public Task<InventoryPolicyRow?> GetScopeAsync(Guid? ownerId, Guid? productId, CancellationToken ct = default) =>
        _c.QueryFirstOrDefaultAsync<InventoryPolicyRow?>(new CommandDefinition(@"
SELECT Id, OwnerId, ProductId, IsActive, LotAttributeTemplateId, MinRemainingShelfLifeDays, AllocationStrategy," + SerialCols + @"
FROM master.InventoryPolicies
WHERE ((@ownerId IS NULL AND OwnerId IS NULL) OR OwnerId = @ownerId)
  AND ((@productId IS NULL AND ProductId IS NULL) OR ProductId = @productId);", new { ownerId, productId }, cancellationToken: ct));

    // Product-level rows (OwnerId NULL) of this Storer's SKUs that set serial config: IX_InventoryPolicies_Serial + IX_Products_Owner.
    public async Task<IReadOnlyList<SerialSkuRow>> ListSerialSkusAsync(Guid ownerId, CancellationToken ct = default) =>
        (await _c.QueryAsync<SerialSkuRow>(new CommandDefinition(@"
SELECT TOP 200 p.Id AS ProductId, p.Code, p.Name, pol.SerialInbound, pol.SerialOutbound, pol.SerialCheck, pol.SerialPerLevel
FROM master.InventoryPolicies pol
JOIN master.Products p ON p.Id = pol.ProductId AND p.OwnerId = @ownerId
WHERE pol.OwnerId IS NULL AND pol.ProductId IS NOT NULL
  AND (pol.SerialInbound IS NOT NULL OR pol.SerialOutbound IS NOT NULL OR pol.SerialCheck IS NOT NULL)
ORDER BY p.Code;", new { ownerId }, cancellationToken: ct))).AsList();

    // Writes only the serial columns of this scope's row (creates the row when missing).
    public Task SaveSerialAsync(Guid? ownerId, Guid? productId, InventoryPolicyRow s, Guid? userId, CancellationToken ct = default) =>
        _c.ExecuteAsync(new CommandDefinition(@"
SET XACT_ABORT ON;
BEGIN TRAN;
DECLARE @id UNIQUEIDENTIFIER;
SELECT @id = Id FROM master.InventoryPolicies WITH (UPDLOCK, HOLDLOCK)
WHERE ((@ownerId IS NULL AND OwnerId IS NULL) OR OwnerId = @ownerId)
  AND ((@productId IS NULL AND ProductId IS NULL) OR ProductId = @productId);
IF @id IS NULL
BEGIN
    SET @id = NEWID();
    INSERT INTO master.InventoryPolicies (Id, OwnerId, ProductId, IsActive, CreatedBy) VALUES (@id, @ownerId, @productId, 1, @userId);
END
UPDATE master.InventoryPolicies SET SerialInbound = @SerialInbound, SerialOutbound = @SerialOutbound, SerialCheck = @SerialCheck,
    SerialCheckLocation = @SerialCheckLocation, SerialCheckLot = @SerialCheckLot, SerialPerLevel = @SerialPerLevel,
    SerialPattern = @SerialPattern, SerialMinLen = @SerialMinLen, SerialMaxLen = @SerialMaxLen,
    SerialNormalize = @SerialNormalize, SerialAllowPaste = @SerialAllowPaste, SerialLegacy = @SerialLegacy,
    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
WHERE Id = @id;
-- SKU-level row that no longer carries anything is dropped (Storer / default rows stay).
DELETE master.InventoryPolicies
WHERE Id = @id AND ProductId IS NOT NULL AND AllocationStrategy IS NULL AND MinRemainingShelfLifeDays IS NULL
  AND LotAttributeTemplateId IS NULL AND SerialInbound IS NULL AND SerialOutbound IS NULL AND SerialCheck IS NULL
  AND SerialCheckLocation IS NULL AND SerialCheckLot IS NULL AND SerialPerLevel IS NULL AND SerialPattern IS NULL
  AND SerialMinLen IS NULL AND SerialMaxLen IS NULL AND SerialNormalize IS NULL AND SerialAllowPaste IS NULL AND SerialLegacy IS NULL;
COMMIT;",
            new
            {
                ownerId, productId, userId, s.SerialInbound, s.SerialOutbound, s.SerialCheck, s.SerialCheckLocation, s.SerialCheckLot,
                s.SerialPerLevel, SerialPattern = string.IsNullOrWhiteSpace(s.SerialPattern) ? null : s.SerialPattern.Trim(),
                s.SerialMinLen, s.SerialMaxLen, s.SerialNormalize, s.SerialAllowPaste, s.SerialLegacy,
            }, cancellationToken: ct));

    public Task<decimal> OwnerStockQtyAsync(Guid ownerId, CancellationToken ct = default) =>
        _c.ExecuteScalarAsync<decimal>(new CommandDefinition(
            "SELECT COALESCE(SUM(QuantityOnHand), 0) FROM inventory.Stock WHERE OwnerId = @ownerId;", new { ownerId }, cancellationToken: ct));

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

// Thrown when serial rules get stricter while stock without serials is on hand: the page must ask
// the user (Scan = count those units later, Exempt = old units pass Strict with a warning) and resend.
public sealed class SerialLegacyConfirmException(decimal qty) : Exception("ต้องเลือกวิธีจัดการสต็อกเดิมที่ยังไม่มี Serial")
{
    public decimal Qty { get; } = qty;
}
