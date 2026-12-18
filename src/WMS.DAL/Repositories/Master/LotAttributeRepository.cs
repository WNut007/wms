using System.Data;
using Dapper;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Master;

public sealed class LotAttributeTemplateRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool IsActive { get; set; }
    // NULL = shared by every Storer.
    public Guid? OwnerId { get; set; }
    public string? OwnerCode { get; set; }
    public string? OwnerName { get; set; }
    // Read-only usage counts (list + delete guard).
    public int SkuCount { get; set; }
    public int StorerDefaultCount { get; set; }
    public byte[]? RowVersion { get; set; }
    public List<LotAttributeFieldRow> Fields { get; set; } = new();
}

public sealed class LotAttributeFieldRow
{
    public Guid Id { get; set; }
    public Guid TemplateId { get; set; }
    public string FieldKey { get; set; } = "";
    public string Label { get; set; } = "";
    public string DataType { get; set; } = "Text";   // Text / Date / Number / List
    public string Mode { get; set; } = "Optional";   // Hidden / Optional / Required
    public string? ListValues { get; set; }
    public int SortOrder { get; set; }
    public string? LabelEn { get; set; }
    // Mask: Y year digit, M month digit, D day digit, N digit, A letter, # letter or digit; other chars literal.
    public string? Pattern { get; set; }
    public int? MaxLength { get; set; }
    public bool IsSearchable { get; set; }
    // Order lines: Hidden / Optional / Required. A value entered on an order line = allocation must match it.
    public string OutboundMode { get; set; } = "Hidden";
}

public interface ILotAttributeRepository
{
    Task<IReadOnlyList<LotAttributeTemplateRow>> ListTemplatesAsync(CancellationToken ct = default);
    // Visible (non-Hidden) fields of a template, in display order. Receive screens call this.
    Task<IReadOnlyList<LotAttributeFieldRow>> GetFieldsAsync(Guid templateId, CancellationToken ct = default);
    // Replaces the template header + its fields in one transaction. Returns the template Id.
    Task<Guid> SaveTemplateAsync(LotAttributeTemplateRow template, Guid? userId, CancellationToken ct = default);
    // One template with all fields (Hidden included) — setup screen.
    Task<LotAttributeTemplateRow?> GetTemplateAsync(Guid id, CancellationToken ct = default);
    // Owner-level master.InventoryPolicies row = the Storer's default template (null = none / tenant default).
    Task<Guid?> GetOwnerDefaultAsync(Guid ownerId, CancellationToken ct = default);
    Task SetOwnerDefaultAsync(Guid ownerId, Guid? templateId, Guid? userId, CancellationToken ct = default);
    // Unused templates only (no SKU / Storer / tenant default points at it).
    Task<bool> DeleteTemplateAsync(Guid id, CancellationToken ct = default);
}

public interface ILotAttributeRepositoryFactory
{
    ILotAttributeRepository For(Guid tenantId);
}

public sealed class LotAttributeRepositoryFactory : ILotAttributeRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public LotAttributeRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public ILotAttributeRepository For(Guid tenantId) => new LotAttributeRepository(_cf.CreateConnection(tenantId));
}

public static class LotAttributeKeys
{
    public static IReadOnlyList<string> All => LotAttributeRepository.AllowedKeys;
}

internal sealed class LotAttributeRepository : ILotAttributeRepository
{
    public static readonly string[] AllowedKeys =
    {
        "ExpiryDate", "ManufactureDate", "SupplierLotNumber",
        "Attr01", "Attr02", "Attr03", "Attr04", "Attr05", "Attr06", "Attr07", "Attr08", "Attr09", "Attr10",
    };

    private readonly IDbConnection _c;
    public LotAttributeRepository(IDbConnection c) => _c = c;

    public async Task<IReadOnlyList<LotAttributeTemplateRow>> ListTemplatesAsync(CancellationToken ct = default)
    {
        using var multi = await _c.QueryMultipleAsync(new CommandDefinition(@"
SELECT t.Id, t.Code, t.Name, t.Description, t.IsActive, t.OwnerId, o.Code AS OwnerCode, o.Name AS OwnerName,
       (SELECT COUNT(*) FROM master.InventoryPolicies p WHERE p.LotAttributeTemplateId = t.Id AND p.ProductId IS NOT NULL) AS SkuCount,
       (SELECT COUNT(*) FROM master.InventoryPolicies p WHERE p.LotAttributeTemplateId = t.Id AND p.ProductId IS NULL AND p.OwnerId IS NOT NULL) AS StorerDefaultCount
FROM master.LotAttributeTemplates t LEFT JOIN master.Owners o ON o.Id = t.OwnerId
ORDER BY t.Code;
SELECT Id, TemplateId, FieldKey, Label, DataType, Mode, ListValues, SortOrder, LabelEn, Pattern, MaxLength, IsSearchable, OutboundMode
FROM master.LotAttributeFields ORDER BY TemplateId, SortOrder, FieldKey;", cancellationToken: ct));
        var templates = (await multi.ReadAsync<LotAttributeTemplateRow>()).AsList();
        var fields = (await multi.ReadAsync<LotAttributeFieldRow>()).ToLookup(f => f.TemplateId);
        foreach (var t in templates) t.Fields = fields[t.Id].ToList();
        return templates;
    }

    // Seek on UX_LotAttributeFields_Template_Key (covered).
    public async Task<IReadOnlyList<LotAttributeFieldRow>> GetFieldsAsync(Guid templateId, CancellationToken ct = default) =>
        (await _c.QueryAsync<LotAttributeFieldRow>(new CommandDefinition(@"
SELECT Id, TemplateId, FieldKey, Label, DataType, Mode, ListValues, SortOrder, LabelEn, Pattern, MaxLength, IsSearchable, OutboundMode
FROM master.LotAttributeFields
WHERE TemplateId = @templateId AND Mode <> 'Hidden'
ORDER BY SortOrder, FieldKey;", new { templateId }, cancellationToken: ct))).AsList();

    public async Task<Guid> SaveTemplateAsync(LotAttributeTemplateRow t, Guid? userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(t.Code)) throw new ArgumentException("Template code is required.");
        if (string.IsNullOrWhiteSpace(t.Name)) throw new ArgumentException("Template name is required.");
        foreach (var f in t.Fields)
        {
            if (!AllowedKeys.Contains(f.FieldKey))
                throw new ArgumentException($"Unknown lot field '{f.FieldKey}'.");
            if (f.DataType is not ("Text" or "Date" or "Number" or "List")) throw new ArgumentException($"Unknown data type '{f.DataType}'.");
            if (f.Mode is not ("Hidden" or "Optional" or "Required")) throw new ArgumentException($"Unknown mode '{f.Mode}'.");
            if (f.OutboundMode is not ("Hidden" or "Optional" or "Required")) throw new ArgumentException($"Unknown outbound mode '{f.OutboundMode}'.");
            if (string.IsNullOrWhiteSpace(f.Label)) throw new ArgumentException($"Label of {f.FieldKey} is required.");
        }
        if (t.Fields.GroupBy(f => f.FieldKey).Any(g => g.Count() > 1))
            throw new ArgumentException("Each lot field can appear only once in a template.");

        if (_c.State != ConnectionState.Open) _c.Open();
        using var tx = _c.BeginTransaction();
        var id = t.Id == Guid.Empty ? Guid.NewGuid() : t.Id;
        var exists = await _c.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM master.LotAttributeTemplates WITH (UPDLOCK) WHERE Id = @id", new { id }, tx, cancellationToken: ct));
        if (exists == 0)
            await _c.ExecuteAsync(new CommandDefinition(@"
INSERT INTO master.LotAttributeTemplates (Id, Code, Name, Description, IsActive, OwnerId, CreatedBy)
VALUES (@id, @Code, @Name, @Description, @IsActive, @OwnerId, @userId);",
                new { id, Code = t.Code.Trim().ToUpperInvariant(), Name = t.Name.Trim(), t.Description, t.IsActive, t.OwnerId, userId }, tx, cancellationToken: ct));
        else
            await _c.ExecuteAsync(new CommandDefinition(@"
UPDATE master.LotAttributeTemplates SET Code = @Code, Name = @Name, Description = @Description, IsActive = @IsActive,
    OwnerId = @OwnerId, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
WHERE Id = @id;",
                new { id, Code = t.Code.Trim().ToUpperInvariant(), Name = t.Name.Trim(), t.Description, t.IsActive, t.OwnerId, userId }, tx, cancellationToken: ct));

        // Field-level diff (so the audit log shows exactly which field changed).
        var keep = t.Fields.Select(f => f.FieldKey).ToArray();
        await _c.ExecuteAsync(new CommandDefinition(
            "DELETE FROM master.LotAttributeFields WHERE TemplateId = @id AND FieldKey NOT IN @keep;",
            new { id, keep = keep.Length == 0 ? new[] { "-" } : keep }, tx, cancellationToken: ct));
        foreach (var f in t.Fields)
        {
            await _c.ExecuteAsync(new CommandDefinition(@"
UPDATE master.LotAttributeFields SET Label = @Label, DataType = @DataType, Mode = @Mode, ListValues = @ListValues,
    SortOrder = @SortOrder, LabelEn = @LabelEn, Pattern = @Pattern, MaxLength = @MaxLength, IsSearchable = @IsSearchable, OutboundMode = @OutboundMode,
    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
WHERE TemplateId = @id AND FieldKey = @FieldKey
  AND (Label <> @Label OR DataType <> @DataType OR Mode <> @Mode OR ISNULL(ListValues, N'') <> ISNULL(@ListValues, N'') OR SortOrder <> @SortOrder
       OR ISNULL(LabelEn, N'') <> ISNULL(@LabelEn, N'') OR ISNULL(Pattern, N'') <> ISNULL(@Pattern, N'')
       OR ISNULL(MaxLength, 0) <> ISNULL(@MaxLength, 0) OR IsSearchable <> @IsSearchable OR OutboundMode <> @OutboundMode);
IF NOT EXISTS (SELECT 1 FROM master.LotAttributeFields WHERE TemplateId = @id AND FieldKey = @FieldKey)
    INSERT INTO master.LotAttributeFields (TemplateId, FieldKey, Label, DataType, Mode, ListValues, SortOrder,
        LabelEn, Pattern, MaxLength, IsSearchable, OutboundMode, CreatedBy)
    VALUES (@id, @FieldKey, @Label, @DataType, @Mode, @ListValues, @SortOrder, @LabelEn, @Pattern, @MaxLength, @IsSearchable, @OutboundMode, @userId);",
                new { id, f.FieldKey, f.Label, f.DataType, f.Mode, f.ListValues, f.SortOrder,
                      LabelEn = string.IsNullOrWhiteSpace(f.LabelEn) ? null : f.LabelEn.Trim(),
                      Pattern = string.IsNullOrWhiteSpace(f.Pattern) ? null : f.Pattern.Trim(),
                      f.MaxLength, f.IsSearchable, f.OutboundMode, userId }, tx, cancellationToken: ct));
        }
        tx.Commit();
        return id;
    }

    public async Task<LotAttributeTemplateRow?> GetTemplateAsync(Guid id, CancellationToken ct = default)
    {
        using var multi = await _c.QueryMultipleAsync(new CommandDefinition(@"
SELECT t.Id, t.Code, t.Name, t.Description, t.IsActive, t.OwnerId, o.Code AS OwnerCode, o.Name AS OwnerName,
       (SELECT COUNT(*) FROM master.InventoryPolicies p WHERE p.LotAttributeTemplateId = t.Id AND p.ProductId IS NOT NULL) AS SkuCount,
       (SELECT COUNT(*) FROM master.InventoryPolicies p WHERE p.LotAttributeTemplateId = t.Id AND p.ProductId IS NULL AND p.OwnerId IS NOT NULL) AS StorerDefaultCount
FROM master.LotAttributeTemplates t LEFT JOIN master.Owners o ON o.Id = t.OwnerId
WHERE t.Id = @id;
SELECT Id, TemplateId, FieldKey, Label, DataType, Mode, ListValues, SortOrder, LabelEn, Pattern, MaxLength, IsSearchable, OutboundMode
FROM master.LotAttributeFields WHERE TemplateId = @id ORDER BY SortOrder, FieldKey;", new { id }, cancellationToken: ct));
        var t = await multi.ReadSingleOrDefaultAsync<LotAttributeTemplateRow>();
        if (t is null) return null;
        t.Fields = (await multi.ReadAsync<LotAttributeFieldRow>()).AsList();
        return t;
    }

    // Seek on UX_InventoryPolicies_Scope (OwnerId, ProductId).
    public Task<Guid?> GetOwnerDefaultAsync(Guid ownerId, CancellationToken ct = default) =>
        _c.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
            "SELECT LotAttributeTemplateId FROM master.InventoryPolicies WHERE OwnerId = @ownerId AND ProductId IS NULL AND IsActive = 1;",
            new { ownerId }, cancellationToken: ct));

    // Only touches the lot template column of the Owner-level policy row (allocation / shelf life stay as they are).
    public Task SetOwnerDefaultAsync(Guid ownerId, Guid? templateId, Guid? userId, CancellationToken ct = default) =>
        _c.ExecuteAsync(new CommandDefinition(@"
SET XACT_ABORT ON;
BEGIN TRAN;
DECLARE @pid UNIQUEIDENTIFIER;
SELECT @pid = Id FROM master.InventoryPolicies WITH (UPDLOCK, HOLDLOCK) WHERE OwnerId = @ownerId AND ProductId IS NULL;
IF @pid IS NULL
BEGIN
    IF @templateId IS NOT NULL
        INSERT INTO master.InventoryPolicies (Id, OwnerId, ProductId, LotAttributeTemplateId, IsActive, CreatedBy)
        VALUES (NEWID(), @ownerId, NULL, @templateId, 1, @userId);
END
ELSE
    UPDATE master.InventoryPolicies SET LotAttributeTemplateId = @templateId, UpdatedAt = SYSUTCDATETIME(),
        UpdatedBy = @userId, Version = Version + 1
    WHERE Id = @pid AND ISNULL(LotAttributeTemplateId, '00000000-0000-0000-0000-000000000000')
                     <> ISNULL(@templateId, '00000000-0000-0000-0000-000000000000');
COMMIT;", new { ownerId, templateId, userId }, cancellationToken: ct));

    public async Task<bool> DeleteTemplateAsync(Guid id, CancellationToken ct = default) =>
        await _c.ExecuteAsync(new CommandDefinition(@"
SET XACT_ABORT ON;
BEGIN TRAN;
IF NOT EXISTS (SELECT 1 FROM master.InventoryPolicies WITH (UPDLOCK, HOLDLOCK) WHERE LotAttributeTemplateId = @id)
BEGIN
    DELETE FROM master.LotAttributeFields WHERE TemplateId = @id;
    DELETE FROM master.LotAttributeTemplates WHERE Id = @id;
END
COMMIT;", new { id }, cancellationToken: ct)) > 0;
}
