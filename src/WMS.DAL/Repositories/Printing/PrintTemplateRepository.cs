using System.Data;
using Dapper;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Printing;

// Print form settings (ตั้งค่า › แบบฟอร์มพิมพ์) + the header data every printed document needs
// (company = billing.IssuerProfile, Storer = master.Owners, warehouse). Settings JSON is validated
// and whitelisted in WMS.Web.Services.Printing.PrintForms; this layer only stores it.
// One row per (DocKey, OwnerId): OwnerId NULL = warehouse standard, else per-Storer override.
public interface IPrintTemplateRepository
{
    // Both levels in one round trip: (standard, owner override). Seek UX_PrintTemplates_Doc_Owner.
    Task<(string? Standard, string? Owner)> GetAsync(string docKey, Guid? ownerId, CancellationToken ct = default);
    Task<IReadOnlyList<PrintTemplateRow>> ListAsync(CancellationToken ct = default);
    Task SaveAsync(string docKey, Guid? ownerId, string settingsJson, Guid? userId, CancellationToken ct = default);
    Task<bool> DeleteAsync(string docKey, Guid? ownerId, CancellationToken ct = default);
    Task<PrintCompany?> GetCompanyAsync(CancellationToken ct = default);
    Task<PrintParty?> GetOwnerAsync(Guid ownerId, CancellationToken ct = default);
    Task<PrintParty?> GetOwnerByCodeAsync(string code, CancellationToken ct = default);
    Task<PrintParty?> GetWarehouseAsync(Guid warehouseId, CancellationToken ct = default);
    // English product names for the document language switch. Seeks PK_Products.
    Task<IReadOnlyDictionary<Guid, string?>> GetNamesEnAsync(IEnumerable<Guid> productIds, CancellationToken ct = default);
    Task<IReadOnlyList<PrintOwnerItem>> GetOwnersAsync(CancellationToken ct = default);
}

public interface IPrintTemplateRepositoryFactory
{
    IPrintTemplateRepository For(Guid tenantId);
}

public sealed class PrintTemplateRepositoryFactory : IPrintTemplateRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public PrintTemplateRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IPrintTemplateRepository For(Guid tenantId) => new PrintTemplateRepository(_cf.CreateConnection(tenantId));
}

public sealed class PrintTemplateRow
{
    public string DocKey { get; set; } = "";
    public Guid? OwnerId { get; set; }
    public string? OwnerCode { get; set; }
    public string? OwnerName { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string? UpdatedByName { get; set; }
}

public sealed class PrintCompany
{
    public string? LegalName { get; set; }
    public string? TaxId { get; set; }
    public string? BranchCode { get; set; }
    public string? Address { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
}

public sealed class PrintParty
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? NameEn { get; set; }
    public string? TaxId { get; set; }
    public string? Branch { get; set; }
    public string? Address { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? ContactName { get; set; }
    public string DocLanguage { get; set; } = "th";
}

public sealed record PrintOwnerItem(Guid Id, string Code, string Name);

internal sealed class PrintTemplateRepository : IPrintTemplateRepository
{
    private readonly IDbConnection _db;
    public PrintTemplateRepository(IDbConnection db) => _db = db;

    public async Task<(string? Standard, string? Owner)> GetAsync(string docKey, Guid? ownerId, CancellationToken ct = default)
    {
        var rows = (await _db.QueryAsync<(Guid? OwnerId, string Settings)>(new CommandDefinition(@"
SELECT OwnerId, Settings FROM master.PrintTemplates
WHERE DocKey = @docKey AND (OwnerId IS NULL OR OwnerId = @ownerId);", new { docKey, ownerId }, cancellationToken: ct))).AsList();
        return (rows.FirstOrDefault(r => r.OwnerId is null).Settings,
                ownerId is null ? null : rows.FirstOrDefault(r => r.OwnerId == ownerId).Settings);
    }

    public async Task<IReadOnlyList<PrintTemplateRow>> ListAsync(CancellationToken ct = default) =>
        (await _db.QueryAsync<PrintTemplateRow>(new CommandDefinition(@"
SELECT t.DocKey, t.OwnerId, o.Code AS OwnerCode, o.Name AS OwnerName, t.UpdatedAt,
       COALESCE(NULLIF(u.FullName, ''), u.Email) AS UpdatedByName
FROM master.PrintTemplates t
LEFT JOIN master.Owners o ON o.Id = t.OwnerId
LEFT JOIN security.Users u ON u.Id = t.UpdatedBy
ORDER BY t.DocKey, o.Code;", cancellationToken: ct))).AsList();

    public Task SaveAsync(string docKey, Guid? ownerId, string settingsJson, Guid? userId, CancellationToken ct = default) =>
        _db.ExecuteAsync(new CommandDefinition(@"
UPDATE master.PrintTemplates SET Settings = @settingsJson, UpdatedBy = @userId, UpdatedAt = SYSUTCDATETIME()
WHERE DocKey = @docKey AND ((@ownerId IS NULL AND OwnerId IS NULL) OR OwnerId = @ownerId);
IF @@ROWCOUNT = 0
    INSERT INTO master.PrintTemplates (DocKey, OwnerId, Settings, UpdatedBy) VALUES (@docKey, @ownerId, @settingsJson, @userId);",
            new { docKey, ownerId, settingsJson, userId }, cancellationToken: ct));

    public async Task<bool> DeleteAsync(string docKey, Guid? ownerId, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(@"
DELETE FROM master.PrintTemplates WHERE DocKey = @docKey AND ((@ownerId IS NULL AND OwnerId IS NULL) OR OwnerId = @ownerId);",
            new { docKey, ownerId }, cancellationToken: ct)) > 0;

    public Task<PrintCompany?> GetCompanyAsync(CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<PrintCompany?>(new CommandDefinition(
            "SELECT LegalName, TaxId, BranchCode, Address, Phone, Email FROM billing.IssuerProfile WHERE Id = 1", cancellationToken: ct));

    private const string PartySql = @"
SELECT o.Id, o.Code, COALESCE(NULLIF(o.LegalName, ''), o.Name) AS Name, o.NameEn, o.TaxId, o.Branch,
       COALESCE(NULLIF(LTRIM(CONCAT(o.AddrLine, ' ', o.SubDistrict, ' ', o.District, ' ', o.Province, ' ', o.Zip)), ''), o.Address) AS Address,
       o.Phone, o.Email, o.ContactName, ISNULL(os.DocLanguage, 'th') AS DocLanguage
FROM master.Owners o
LEFT JOIN oms.OwnerSettings os ON os.OwnerId = o.Id
";

    public Task<PrintParty?> GetOwnerAsync(Guid ownerId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<PrintParty?>(new CommandDefinition(PartySql + "WHERE o.Id = @ownerId;", new { ownerId }, cancellationToken: ct));

    // UQ on master.Owners.Code
    public Task<PrintParty?> GetOwnerByCodeAsync(string code, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<PrintParty?>(new CommandDefinition(PartySql + "WHERE o.Code = @code;", new { code }, cancellationToken: ct));

    public async Task<IReadOnlyDictionary<Guid, string?>> GetNamesEnAsync(IEnumerable<Guid> productIds, CancellationToken ct = default)
    {
        var ids = productIds.Distinct().ToArray();
        if (ids.Length == 0) return new Dictionary<Guid, string?>();
        var rows = await _db.QueryAsync<(Guid Id, string? NameEn)>(new CommandDefinition(
            "SELECT Id, NameEn FROM master.Products WHERE Id IN @ids;", new { ids }, cancellationToken: ct));
        return rows.ToDictionary(r => r.Id, r => r.NameEn);
    }

    public Task<PrintParty?> GetWarehouseAsync(Guid warehouseId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<PrintParty?>(new CommandDefinition(@"
SELECT Id, Code, Name, Address, PhoneNumber AS Phone, ManagerName AS ContactName
FROM master.Warehouses WHERE Id = @warehouseId;", new { warehouseId }, cancellationToken: ct));

    public async Task<IReadOnlyList<PrintOwnerItem>> GetOwnersAsync(CancellationToken ct = default) =>
        (await _db.QueryAsync<PrintOwnerItem>(new CommandDefinition(
            "SELECT Id, Code, Name FROM master.Owners WHERE IsActive = 1 AND OwnerType <> 'Supplier' ORDER BY Code;", cancellationToken: ct))).AsList();
}
