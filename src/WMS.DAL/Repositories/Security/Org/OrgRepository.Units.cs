using Dapper;

namespace WMS.DAL.Repositories.Security.Org;

internal sealed partial class OrgRepository
{
    // parent type -> allowed child types (QMS OrgUnitTypes.IsValidChild, warehouses are our branch level)
    private static readonly Dictionary<string, string[]> Children = new()
    {
        ["Company"] = new[] { "Branch", "Warehouse", "Department" },
        ["Branch"] = new[] { "Warehouse", "Department" },
        ["Warehouse"] = new[] { "Department" },
        ["Department"] = new[] { "Department" },
    };

    private const string UnitSelect = @"
SELECT o.Id, o.ParentId, o.UnitType, o.Code, o.Name, o.NameEn, o.WarehouseId, w.Code AS WarehouseCode,
       o.ManagerUserId, COALESCE(m.FullName, m.Email) AS ManagerName, o.TaxBranchCode, o.NodePath, o.Depth, o.SortOrder,
       o.IsActive, o.CreatedAt, o.UpdatedAt,
       (SELECT COUNT(*) FROM security.Users u WHERE u.HomeOrgUnitId = o.Id AND u.IsActive = 1) AS UserCount
FROM security.OrgUnits o
LEFT JOIN master.Warehouses w ON w.Id = o.WarehouseId
LEFT JOIN security.Users m ON m.Id = o.ManagerUserId";

    // Company root + one node per warehouse. New warehouses appear under the company the next time the
    // org page opens; renamed warehouses keep the node name the user typed.
    public async Task SyncWarehousesAsync(Guid? user, CancellationToken ct = default) =>
        await _db.ExecuteAsync(new CommandDefinition(@"
SET XACT_ABORT ON;
DECLARE @root UNIQUEIDENTIFIER = (SELECT TOP 1 Id FROM security.OrgUnits WHERE ParentId IS NULL ORDER BY SortOrder, CreatedAt);
IF @root IS NULL
BEGIN
    SET @root = NEWID();
    INSERT INTO security.OrgUnits (Id, ParentId, UnitType, Code, Name, NodePath, Depth, SortOrder, CreatedBy)
    VALUES (@root, NULL, 'Company', 'COMPANY', N'บริษัท', '/' + LOWER(REPLACE(CONVERT(VARCHAR(36), @root), '-', '')) + '/', 0, 0, @user);
END
IF EXISTS (SELECT 1 FROM master.Warehouses w WHERE NOT EXISTS (SELECT 1 FROM security.OrgUnits o WHERE o.WarehouseId = w.Id))
BEGIN
    DECLARE @rp VARCHAR(400) = (SELECT NodePath FROM security.OrgUnits WHERE Id = @root);
    DECLARE @base INT = (SELECT COALESCE(MAX(SortOrder), 0) FROM security.OrgUnits WHERE ParentId = @root);
    DECLARE @wh TABLE (NewId UNIQUEIDENTIFIER NOT NULL, Id UNIQUEIDENTIFIER NOT NULL, Code VARCHAR(30) NOT NULL, Name NVARCHAR(150) NOT NULL, Ord INT NOT NULL);
    INSERT INTO @wh
    SELECT NEWID(), w.Id, LEFT(w.Code, 30), LEFT(w.Name, 150), ROW_NUMBER() OVER (ORDER BY w.Code)
    FROM master.Warehouses w
    WHERE NOT EXISTS (SELECT 1 FROM security.OrgUnits o WHERE o.WarehouseId = w.Id)
      AND NOT EXISTS (SELECT 1 FROM security.OrgUnits o WHERE o.Code = LEFT(w.Code, 30));
    INSERT INTO security.OrgUnits (Id, ParentId, UnitType, Code, Name, WarehouseId, NodePath, Depth, SortOrder, CreatedBy)
    SELECT x.NewId, @root, 'Warehouse', x.Code, x.Name, x.Id, @rp + LOWER(REPLACE(CONVERT(VARCHAR(36), x.NewId), '-', '')) + '/', 1, @base + x.Ord, @user
    FROM @wh x;
END", new { user }, cancellationToken: ct));

    public async Task<IReadOnlyList<OrgUnitRow>> GetTreeAsync(CancellationToken ct = default) =>
        (await _db.QueryAsync<OrgUnitRow>(new CommandDefinition(UnitSelect + " ORDER BY o.Depth, o.SortOrder, o.Code", cancellationToken: ct))).AsList();

    public async Task<OrgUnitRow?> GetUnitAsync(Guid id, CancellationToken ct = default) =>
        await _db.QuerySingleOrDefaultAsync<OrgUnitRow>(new CommandDefinition(UnitSelect + " WHERE o.Id = @id", new { id }, cancellationToken: ct));

    // People of a unit: those who belong here (home unit) + those holding a role scoped to it.
    public async Task<IReadOnlyList<OrgUnitMember>> GetUnitMembersAsync(Guid id, CancellationToken ct = default) =>
        (await _db.QueryAsync<OrgUnitMember>(new CommandDefinition(@"
SELECT u.Id, u.FullName, u.Email, u.Position, u.EmployeeCode, 'home' AS Why, NULL AS RoleName, u.IsActive
FROM security.Users u WHERE u.HomeOrgUnitId = @id
UNION ALL
SELECT u.Id, u.FullName, u.Email, u.Position, u.EmployeeCode, 'scope', r.Name, u.IsActive
FROM security.UserRoles ur
JOIN security.Users u ON u.Id = ur.UserId
JOIN security.Roles r ON r.Id = ur.RoleId
WHERE ur.ScopeOrgUnitId = @id
ORDER BY 6, 2, 3", new { id }, cancellationToken: ct))).AsList();

    public async Task<Guid> SaveUnitAsync(OrgUnitSave s, Guid? user, CancellationToken ct = default)
    {
        var code = (s.Code ?? "").Trim().ToUpperInvariant();
        var name = (s.Name ?? "").Trim();
        if (code.Length == 0) throw new OrgRuleException("ใส่รหัสหน่วยงาน");
        if (name.Length == 0) throw new OrgRuleException("ใส่ชื่อหน่วยงาน");
        if (!Children.ContainsKey(s.UnitType)) throw new OrgRuleException("ประเภทหน่วยงานไม่ถูกต้อง");

        using var tx = Begin();
        var old = s.Id is { } eid
            ? await _db.QuerySingleOrDefaultAsync<OrgUnitRow>(new CommandDefinition(UnitSelect + " WHERE o.Id = @id", new { id = eid }, tx, cancellationToken: ct))
              ?? throw new OrgRuleException("ไม่พบหน่วยงานนี้แล้ว")
            : null;

        OrgUnitRow? parent = null;
        if (s.UnitType == "Company")
        {
            if (old is null || old.ParentId is not null) throw new OrgRuleException("บริษัทมีได้หน่วยเดียว (บนสุดของผัง)");
        }
        else
        {
            if (s.ParentId is not { } pid) throw new OrgRuleException("เลือกว่าอยู่ภายใต้หน่วยงานไหน");
            parent = await _db.QuerySingleOrDefaultAsync<OrgUnitRow>(new CommandDefinition(UnitSelect + " WHERE o.Id = @id", new { id = pid }, tx, cancellationToken: ct))
                     ?? throw new OrgRuleException("ไม่พบหน่วยงานแม่");
            if (!Children[parent.UnitType].Contains(s.UnitType))
                throw new OrgRuleException($"{TypeName(s.UnitType)}อยู่ภายใต้{TypeName(parent.UnitType)}ไม่ได้");
            if (old is not null && (parent.Id == old.Id || parent.NodePath.StartsWith(old.NodePath, StringComparison.Ordinal)))
                throw new OrgRuleException("ย้ายหน่วยงานไปอยู่ใต้ตัวเองหรือหน่วยงานย่อยของตัวเองไม่ได้");
        }

        if (s.UnitType == "Warehouse" && s.WarehouseId is null) throw new OrgRuleException("เลือกคลังในระบบที่หน่วยงานนี้เป็นตัวแทน");
        var whId = s.UnitType == "Warehouse" ? s.WarehouseId : null;
        if (whId is { } w && await _db.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM security.OrgUnits WHERE WarehouseId = @w AND Id <> @id", new { w, id = s.Id ?? Guid.Empty }, tx, cancellationToken: ct)) > 0)
            throw new OrgRuleException("คลังนี้ผูกกับหน่วยงานอื่นในผังแล้ว");

        if (old is not null && old.UnitType != s.UnitType)
        {
            var kids = await _db.QueryAsync<string>(new CommandDefinition(
                "SELECT DISTINCT UnitType FROM security.OrgUnits WHERE ParentId = @id", new { id = old.Id }, tx, cancellationToken: ct));
            if (kids.Any(k => !Children[s.UnitType].Contains(k)))
                throw new OrgRuleException($"เปลี่ยนเป็น{TypeName(s.UnitType)}ไม่ได้ เพราะมีหน่วยงานย่อยที่อยู่ภายใต้{TypeName(s.UnitType)}ไม่ได้");
        }

        var id = s.Id ?? Guid.NewGuid();
        var path = (parent?.NodePath ?? "/") + Hex(id) + "/";
        var depth = parent is null ? 0 : parent.Depth + 1;
        if (depth > 12) throw new OrgRuleException("ผังลึกเกิน 12 ชั้น");
        var args = new
        {
            id, parentId = parent?.Id, type = s.UnitType, code, name, nameEn = Blank(s.NameEn), whId,
            mgr = s.ManagerUserId, tax = Blank(s.TaxBranchCode), sort = s.SortOrder, active = s.IsActive, path, depth, user,
        };
        try
        {
            if (old is null)
            {
                await _db.ExecuteAsync(new CommandDefinition(@"
INSERT INTO security.OrgUnits (Id, ParentId, UnitType, Code, Name, NameEn, WarehouseId, ManagerUserId, TaxBranchCode, NodePath, Depth, SortOrder, IsActive, CreatedBy)
VALUES (@id, @parentId, @type, @code, @name, @nameEn, @whId, @mgr, @tax, @path, @depth,
        CASE WHEN @sort > 0 THEN @sort ELSE (SELECT COALESCE(MAX(SortOrder), 0) + 1 FROM security.OrgUnits WHERE ParentId = @parentId) END, @active, @user)",
                    args, tx, cancellationToken: ct));
            }
            else
            {
                await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE security.OrgUnits SET ParentId = @parentId, UnitType = @type, Code = @code, Name = @name, NameEn = @nameEn, WarehouseId = @whId,
    ManagerUserId = @mgr, TaxBranchCode = @tax, NodePath = @path, Depth = @depth, SortOrder = @sort, IsActive = @active,
    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user
WHERE Id = @id", args, tx, cancellationToken: ct));
                if (old.NodePath != path)   // moved: carry the whole subtree along
                    await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE security.OrgUnits SET NodePath = @path + SUBSTRING(NodePath, LEN(@oldPath) + 1, 400), Depth = Depth + @delta,
    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user
WHERE NodePath LIKE @oldPath + '%' AND Id <> @id",
                        new { path, oldPath = old.NodePath, delta = depth - old.Depth, id, user }, tx, cancellationToken: ct));
            }
            tx.Commit();
        }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number is 2627 or 2601)
        {
            throw new OrgRuleException($"รหัส {code} มีอยู่แล้ว");
        }
        return id;
    }

    public async Task DeleteUnitAsync(Guid id, CancellationToken ct = default)
    {
        var u = await GetUnitAsync(id, ct) ?? throw new OrgRuleException("ไม่พบหน่วยงานนี้แล้ว");
        if (u.ParentId is null) throw new OrgRuleException("ลบหน่วยบนสุด (บริษัท) ไม่ได้");
        if (u.WarehouseId is not null) throw new OrgRuleException("หน่วยงานนี้ผูกกับคลังจริง ลบไม่ได้ ให้ปิดใช้งานแทน");
        var used = await _db.QuerySingleAsync<(int Kids, int Users, int Scopes)>(new CommandDefinition(@"
SELECT (SELECT COUNT(*) FROM security.OrgUnits WHERE ParentId = @id),
       (SELECT COUNT(*) FROM security.Users WHERE HomeOrgUnitId = @id),
       (SELECT COUNT(*) FROM security.UserRoles WHERE ScopeOrgUnitId = @id)", new { id }, cancellationToken: ct));
        if (used.Kids > 0) throw new OrgRuleException($"ยังมีหน่วยงานย่อย {used.Kids} หน่วย ย้ายหรือลบก่อน");
        if (used.Users > 0) throw new OrgRuleException($"ยังมีผู้ใช้สังกัดหน่วยงานนี้ {used.Users} คน ย้ายสังกัดก่อน");
        if (used.Scopes > 0) throw new OrgRuleException($"ยังมีบทบาท {used.Scopes} รายการที่ให้สิทธิ์ในหน่วยงานนี้ แก้ขอบเขตก่อน");
        await _db.ExecuteAsync(new CommandDefinition("DELETE FROM security.OrgUnits WHERE Id = @id", new { id }, cancellationToken: ct));
    }

    private static string TypeName(string t) => t switch
    {
        "Company" => "บริษัท", "Branch" => "สาขา", "Warehouse" => "คลัง", _ => "แผนก",
    };

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
