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
}

public interface ILotAttributeRepository
{
    Task<IReadOnlyList<LotAttributeTemplateRow>> ListTemplatesAsync(CancellationToken ct = default);
    // Visible (non-Hidden) fields of a template, in display order. Receive screens call this.
    Task<IReadOnlyList<LotAttributeFieldRow>> GetFieldsAsync(Guid templateId, CancellationToken ct = default);
    // Replaces the template header + its fields in one transaction. Returns the template Id.
    Task<Guid> SaveTemplateAsync(LotAttributeTemplateRow template, Guid? userId, CancellationToken ct = default);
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

internal sealed class LotAttributeRepository : ILotAttributeRepository
{
    public static readonly string[] AllowedKeys =
    {
        "ExpiryDate", "ManufactureDate", "SupplierLotNumber",
        "Attr01", "Attr02", "Attr03", "Attr04", "Attr05", "Attr06", "Attr07", "Attr08",
    };

    private readonly IDbConnection _c;
    public LotAttributeRepository(IDbConnection c) => _c = c;

    public async Task<IReadOnlyList<LotAttributeTemplateRow>> ListTemplatesAsync(CancellationToken ct = default)
    {
        using var multi = await _c.QueryMultipleAsync(new CommandDefinition(@"
SELECT Id, Code, Name, Description, IsActive FROM master.LotAttributeTemplates ORDER BY Code;
SELECT Id, TemplateId, FieldKey, Label, DataType, Mode, ListValues, SortOrder
FROM master.LotAttributeFields ORDER BY TemplateId, SortOrder, FieldKey;", cancellationToken: ct));
        var templates = (await multi.ReadAsync<LotAttributeTemplateRow>()).AsList();
        var fields = (await multi.ReadAsync<LotAttributeFieldRow>()).ToLookup(f => f.TemplateId);
        foreach (var t in templates) t.Fields = fields[t.Id].ToList();
        return templates;
    }

    // Seek on UX_LotAttributeFields_Template_Key (covered).
    public async Task<IReadOnlyList<LotAttributeFieldRow>> GetFieldsAsync(Guid templateId, CancellationToken ct = default) =>
        (await _c.QueryAsync<LotAttributeFieldRow>(new CommandDefinition(@"
SELECT Id, TemplateId, FieldKey, Label, DataType, Mode, ListValues, SortOrder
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
INSERT INTO master.LotAttributeTemplates (Id, Code, Name, Description, IsActive, CreatedBy)
VALUES (@id, @Code, @Name, @Description, @IsActive, @userId);",
                new { id, Code = t.Code.Trim().ToUpperInvariant(), Name = t.Name.Trim(), t.Description, t.IsActive, userId }, tx, cancellationToken: ct));
        else
            await _c.ExecuteAsync(new CommandDefinition(@"
UPDATE master.LotAttributeTemplates SET Code = @Code, Name = @Name, Description = @Description, IsActive = @IsActive,
    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = Version + 1
WHERE Id = @id;",
                new { id, Code = t.Code.Trim().ToUpperInvariant(), Name = t.Name.Trim(), t.Description, t.IsActive, userId }, tx, cancellationToken: ct));

        // Field-level diff (so the audit log shows exactly which field changed).
        var keep = t.Fields.Select(f => f.FieldKey).ToArray();
        await _c.ExecuteAsync(new CommandDefinition(
            "DELETE FROM master.LotAttributeFields WHERE TemplateId = @id AND FieldKey NOT IN @keep;",
            new { id, keep = keep.Length == 0 ? new[] { "-" } : keep }, tx, cancellationToken: ct));
        foreach (var f in t.Fields)
        {
            await _c.ExecuteAsync(new CommandDefinition(@"
UPDATE master.LotAttributeFields SET Label = @Label, DataType = @DataType, Mode = @Mode, ListValues = @ListValues,
    SortOrder = @SortOrder, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId
WHERE TemplateId = @id AND FieldKey = @FieldKey
  AND (Label <> @Label OR DataType <> @DataType OR Mode <> @Mode OR ISNULL(ListValues, N'') <> ISNULL(@ListValues, N'') OR SortOrder <> @SortOrder);
IF NOT EXISTS (SELECT 1 FROM master.LotAttributeFields WHERE TemplateId = @id AND FieldKey = @FieldKey)
    INSERT INTO master.LotAttributeFields (TemplateId, FieldKey, Label, DataType, Mode, ListValues, SortOrder, CreatedBy)
    VALUES (@id, @FieldKey, @Label, @DataType, @Mode, @ListValues, @SortOrder, @userId);",
                new { id, f.FieldKey, f.Label, f.DataType, f.Mode, f.ListValues, f.SortOrder, userId }, tx, cancellationToken: ct));
        }
        tx.Commit();
        return id;
    }
}
