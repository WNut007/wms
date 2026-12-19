using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Audit tuning (Nut007 2026-12-15: "won't the history table get huge and slow?").
// Measured on 037's generic triggers: UPDATE of 10,000 rows 45 ms -> 3.4 s, 500 single-row
// updates 98 ms -> 668 ms, ~340 bytes per logged row. Changes here:
//
//   1. audit.AuditConfig — per table: Mode All / Fields / Off, the audited field list for
//      Fields mode, BatchThreshold. Triggers are generated from it with an explicit column
//      list (JSON over only the audited columns) and exit at once when an UPDATE touches
//      none of them (IF NOT (UPDATE(a) OR UPDATE(b) ...)). Change config + run
//      audit.usp_ApplyAuditConfig to regenerate.
//   2. Bulk = one event. A statement touching more rows than BatchThreshold (default 100)
//      writes ONE ChangeLog row (Action 'B', BulkAction I/U/D, RowsAffected, Keys = JSON
//      array of ids, Changes = per changed field: the new value when all rows got the same
//      value, else the number of distinct values) instead of one row per record.
//   3. Ledgers are not audited: inventory.Stock / StockMovements (the stock ledger), scan
//      events, allocations and carton lines (OrderAllocations / CartonLines set Off).
//      High-volume order tables audit only business fields (status, qty, address, price).
//   4. audit.ChangeLog is partitioned by month on OccurredAt (PAGE compression), so old
//      months drop out instantly: audit.usp_PurgeChangeLog @KeepMonths truncates whole
//      partitions (archive to cold storage comes with the file-storage design).
//      audit.usp_ExtendChangeLogPartitions adds future months (run monthly by the job).
//
// Indexes (all partition-aligned): CX (OccurredAt, Id) clustered = date-range feed;
// Entity / Parent / User / Label / Owner / Correlation as in 037.
[Migration(20261215039L)]
[Tags("Tenant")]
public class Migration_20261215_039_AuditTuning : MigrationBase
{
    // Tables whose default is not "All": (table, mode, fields, threshold).
    private static readonly (string Table, string Mode, string? Fields)[] Overrides =
    {
        ("outbound.OrderAllocations", "Off", null),
        ("outbound.CartonLines", "Off", null),
        ("outbound.PickTaskLines", "Fields", "PickedQuantity,LineStatus,ShortPickReason,LocationId,LotId,PalletId"),
        ("outbound.SalesOrderLines", "Fields", "ProductId,UomId,OrderedQuantity,UnitPrice,Notes"),
        ("oms.ChannelOrders", "Fields", "Status,PaymentStatus,CancelReason,RecipientName,RecipientPhone,AddressLine,SubDistrict,District,Province,PostalCode,DeliveryMethod,CodAmount,TotalAmount,BuyerNote,SellerNote,VerificationStatus,ShopId,OwnerId"),
        ("oms.ChannelOrderLines", "Fields", "Quantity,CancelledQty,ReturnedQty,Status,SkuMappingId,SellerSku,UnitPrice"),
        ("oms.FulfillmentOrders", "Fields", "Status,WarehouseId,TrackingNumber,CarrierName,CodAmount,WmsCancelResult"),
        ("shipping.Parcels", "Fields", "Status,TrackingNumber,CarrierId,LabelStatus,WeightKg,CodAmount,ManifestId,ShippingCost"),
    };

    public override void Up()
    {
        // ---------------- config ----------------
        Execute.Sql(@"
CREATE TABLE [audit].[AuditConfig] (
    [TableName]      VARCHAR(100)   NOT NULL CONSTRAINT [PK_AuditConfig] PRIMARY KEY,
    [Mode]           VARCHAR(10)    NOT NULL CONSTRAINT [DF_AuditConfig_Mode] DEFAULT ('All'),
    [Fields]         NVARCHAR(2000) NULL,     -- comma list, used when Mode = 'Fields'
    [LabelColumn]    SYSNAME        NULL,
    [ParentColumn]   SYSNAME        NULL,
    [ParentType]     VARCHAR(100)   NULL,
    [BatchThreshold] INT            NOT NULL CONSTRAINT [DF_AuditConfig_Batch] DEFAULT (100),
    [UpdatedAt]      DATETIME2      NULL,
    [UpdatedBy]      UNIQUEIDENTIFIER NULL,
    CONSTRAINT [CK_AuditConfig_Mode] CHECK ([Mode] IN ('All','Fields','Off')),
    CONSTRAINT [CK_AuditConfig_Batch] CHECK ([BatchThreshold] >= 1)
);
CREATE TABLE [audit].[Settings] (
    [Id]                 TINYINT NOT NULL CONSTRAINT [PK_AuditSettings] PRIMARY KEY CONSTRAINT [CK_AuditSettings_One] CHECK ([Id] = 1),
    [RetentionMonths]    INT     NOT NULL CONSTRAINT [DF_AuditSettings_Ret] DEFAULT (24) CONSTRAINT [CK_AuditSettings_Ret] CHECK ([RetentionMonths] BETWEEN 3 AND 120)
);
INSERT INTO [audit].[Settings] ([Id]) VALUES (1);");

        foreach (var (table, label, parentCol, parentTable) in Migration_20261215_037_EnterprisePhase1.Audited)
        {
            var o = Array.Find(Overrides, x => x.Table == table);
            var mode = o.Table is null ? "All" : o.Mode;
            Execute.Sql(
                "INSERT INTO [audit].[AuditConfig] (TableName, Mode, Fields, LabelColumn, ParentColumn, ParentType) VALUES (" +
                $"'{table}', '{mode}', {Q(o.Fields)}, {Q(label)}, {Q(parentCol)}, {Q(parentTable)});");
        }

        // ---------------- ChangeLog: bulk columns + monthly partitions ----------------
        Execute.Sql(@"
DECLARE @b NVARCHAR(MAX) = N'', @d DATE = '2025-01-01';
WHILE @d <= '2028-12-01' BEGIN SET @b += CASE WHEN @b = N'' THEN N'' ELSE N',' END + N'''' + CONVERT(NCHAR(10), @d, 23) + N''''; SET @d = DATEADD(MONTH, 1, @d); END;
EXEC (N'CREATE PARTITION FUNCTION [PF_AuditMonth] (DATETIME2(3)) AS RANGE RIGHT FOR VALUES (' + @b + N')');
CREATE PARTITION SCHEME [PS_AuditMonth] AS PARTITION [PF_AuditMonth] ALL TO ([PRIMARY]);");

        Execute.Sql(@"
CREATE TABLE [audit].[ChangeLog_New] (
    [Id]            BIGINT IDENTITY(1,1) NOT NULL,
    [OccurredAt]    DATETIME2(3)     NOT NULL CONSTRAINT [DF_ChangeLogN_OccurredAt] DEFAULT (SYSUTCDATETIME()),
    [EntityType]    VARCHAR(100)     NOT NULL,
    [EntityId]      NVARCHAR(64)     NOT NULL,
    [Action]        CHAR(1)          NOT NULL,
    [Label]         NVARCHAR(200)    NULL,
    [ParentType]    VARCHAR(100)     NULL,
    [ParentId]      NVARCHAR(64)     NULL,
    [OwnerId]       UNIQUEIDENTIFIER NULL,
    [WarehouseId]   UNIQUEIDENTIFIER NULL,
    [Changes]       NVARCHAR(MAX)    NULL,
    [UserId]        UNIQUEIDENTIFIER NULL,
    [UserName]      NVARCHAR(200)    NULL,
    [Source]        VARCHAR(20)      NULL,
    [CorrelationId] VARCHAR(64)      NULL,
    [ClientIp]      VARCHAR(45)      NULL,
    [DeviceId]      NVARCHAR(100)    NULL,
    [Reason]        NVARCHAR(500)    NULL,
    [BulkAction]    CHAR(1)          NULL,       -- for Action 'B': I / U / D
    [RowsAffected]  INT              NULL,       -- for Action 'B'
    [Keys]          VARCHAR(MAX)     NULL,       -- for Action 'B': JSON array of ids (max 20,000)
    CONSTRAINT [CK_ChangeLogN_Action] CHECK ([Action] IN ('I','U','D','B'))
) ON [PS_AuditMonth] ([OccurredAt]);
CREATE CLUSTERED INDEX [CX_ChangeLog] ON [audit].[ChangeLog_New] ([OccurredAt], [Id]) WITH (DATA_COMPRESSION = PAGE) ON [PS_AuditMonth] ([OccurredAt]);
SET IDENTITY_INSERT [audit].[ChangeLog_New] ON;
INSERT INTO [audit].[ChangeLog_New] (Id, OccurredAt, EntityType, EntityId, [Action], Label, ParentType, ParentId, OwnerId, WarehouseId,
    Changes, UserId, UserName, Source, CorrelationId, ClientIp, DeviceId, Reason)
SELECT Id, OccurredAt, EntityType, EntityId, [Action], Label, ParentType, ParentId, OwnerId, WarehouseId,
    Changes, UserId, UserName, Source, CorrelationId, ClientIp, DeviceId, Reason FROM [audit].[ChangeLog];
SET IDENTITY_INSERT [audit].[ChangeLog_New] OFF;
DROP TABLE [audit].[ChangeLog];
EXEC sp_rename 'audit.ChangeLog_New', 'ChangeLog';
EXEC sp_rename 'audit.DF_ChangeLogN_OccurredAt', 'DF_ChangeLog_OccurredAt', 'OBJECT';
EXEC sp_rename 'audit.CK_ChangeLogN_Action', 'CK_ChangeLog_Action', 'OBJECT';");

        Execute.Sql(@"
ALTER TABLE [audit].[ChangeLog] ADD CONSTRAINT [PK_ChangeLog] PRIMARY KEY NONCLUSTERED ([Id], [OccurredAt]) WITH (DATA_COMPRESSION = PAGE) ON [PS_AuditMonth] ([OccurredAt]);
CREATE INDEX [IX_ChangeLog_Entity] ON [audit].[ChangeLog] ([EntityType], [EntityId], [Id] DESC) WITH (DATA_COMPRESSION = PAGE) ON [PS_AuditMonth] ([OccurredAt]);
CREATE INDEX [IX_ChangeLog_Parent] ON [audit].[ChangeLog] ([ParentType], [ParentId], [Id] DESC) WHERE [ParentId] IS NOT NULL WITH (DATA_COMPRESSION = PAGE) ON [PS_AuditMonth] ([OccurredAt]);
CREATE INDEX [IX_ChangeLog_User] ON [audit].[ChangeLog] ([UserId], [Id] DESC) WHERE [UserId] IS NOT NULL WITH (DATA_COMPRESSION = PAGE) ON [PS_AuditMonth] ([OccurredAt]);
CREATE INDEX [IX_ChangeLog_Label] ON [audit].[ChangeLog] ([Label], [Id] DESC) WHERE [Label] IS NOT NULL WITH (DATA_COMPRESSION = PAGE) ON [PS_AuditMonth] ([OccurredAt]);
CREATE INDEX [IX_ChangeLog_Owner] ON [audit].[ChangeLog] ([OwnerId], [Id] DESC) WHERE [OwnerId] IS NOT NULL WITH (DATA_COMPRESSION = PAGE) ON [PS_AuditMonth] ([OccurredAt]);
CREATE INDEX [IX_ChangeLog_Correlation] ON [audit].[ChangeLog] ([CorrelationId]) WHERE [CorrelationId] IS NOT NULL WITH (DATA_COMPRESSION = PAGE) ON [PS_AuditMonth] ([OccurredAt]);
-- bulk events only (the entity index does not find a record inside a bulk; this one narrows the scan)
CREATE INDEX [IX_ChangeLog_Bulk] ON [audit].[ChangeLog] ([EntityType], [Id] DESC) WHERE [Action] = 'B' WITH (DATA_COMPRESSION = PAGE) ON [PS_AuditMonth] ([OccurredAt]);");

        Execute.Sql(@"
CREATE TRIGGER [audit].[TR_ChangeLog_Immutable] ON [audit].[ChangeLog]
INSTEAD OF UPDATE, DELETE AS
BEGIN
    THROW 51000, 'audit.ChangeLog is append-only: rows cannot be updated or deleted (old months drop by partition retention).', 1;
END;");

        // ---------------- partition maintenance + retention ----------------
        Execute.Sql(@"
CREATE OR ALTER PROCEDURE [audit].[usp_ExtendChangeLogPartitions] @MonthsAhead INT = 6
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @last DATE = (SELECT MAX(CONVERT(DATE, value)) FROM sys.partition_range_values v
                          JOIN sys.partition_functions f ON f.function_id = v.function_id WHERE f.name = 'PF_AuditMonth');
    DECLARE @target DATE = DATEADD(MONTH, @MonthsAhead, DATEFROMPARTS(YEAR(SYSUTCDATETIME()), MONTH(SYSUTCDATETIME()), 1));
    WHILE @last < @target
    BEGIN
        SET @last = DATEADD(MONTH, 1, @last);
        ALTER PARTITION SCHEME [PS_AuditMonth] NEXT USED [PRIMARY];
        ALTER PARTITION FUNCTION [PF_AuditMonth] () SPLIT RANGE (CONVERT(DATETIME2(3), @last));
    END;
END;");
        Execute.Sql(@"
CREATE OR ALTER PROCEDURE [audit].[usp_PurgeChangeLog] @KeepMonths INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET @KeepMonths = COALESCE(@KeepMonths, (SELECT RetentionMonths FROM [audit].[Settings] WHERE Id = 1), 24);
    IF @KeepMonths < 3 THROW 51001, 'Keep at least 3 months of change history.', 1;
    DECLARE @cut DATETIME2(3) = DATEADD(MONTH, -@KeepMonths, DATEFROMPARTS(YEAR(SYSUTCDATETIME()), MONTH(SYSUTCDATETIME()), 1));
    -- whole partitions whose upper bound is <= cut-off (RANGE RIGHT: partition n holds [b(n-1), b(n)))
    DECLARE @p INT = (SELECT MAX(v.boundary_id) FROM sys.partition_range_values v
                      JOIN sys.partition_functions f ON f.function_id = v.function_id
                      WHERE f.name = 'PF_AuditMonth' AND CONVERT(DATETIME2(3), v.value) <= @cut);
    IF @p IS NULL RETURN;
    DECLARE @sql NVARCHAR(200) = N'TRUNCATE TABLE [audit].[ChangeLog] WITH (PARTITIONS (1 TO ' + CONVERT(NVARCHAR(10), @p) + N'));';
    EXEC (@sql);
END;");

        // ---------------- trigger generator v2 ----------------
        Execute.Sql(GeneratorSql);
        Execute.Sql(@"
CREATE OR ALTER PROCEDURE [audit].[usp_ApplyAuditConfig] @Table VARCHAR(100) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @t VARCHAR(100);
    DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT TableName FROM [audit].[AuditConfig] WHERE @Table IS NULL OR TableName = @Table;
    OPEN c; FETCH NEXT FROM c INTO @t;
    WHILE @@FETCH_STATUS = 0 BEGIN EXEC [audit].[usp_EnableAudit] @Table = @t; FETCH NEXT FROM c INTO @t; END;
    CLOSE c; DEALLOCATE c;
END;");
        Execute.Sql("EXEC [audit].[usp_ApplyAuditConfig];");
    }

    // usp_EnableAudit v2: reads audit.AuditConfig; Off drops the trigger.
    private const string GeneratorSql = @"
CREATE OR ALTER PROCEDURE [audit].[usp_EnableAudit]
    @Table SYSNAME
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @obj INT = OBJECT_ID(@Table);
    IF @obj IS NULL RETURN;
    IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = @obj AND name = 'Id') RETURN;

    DECLARE @mode VARCHAR(10), @fields NVARCHAR(2000), @lbl SYSNAME, @pcol SYSNAME, @ptype VARCHAR(100), @thr INT;
    SELECT @mode = Mode, @fields = Fields, @lbl = LabelColumn, @pcol = ParentColumn, @ptype = ParentType, @thr = BatchThreshold
    FROM [audit].[AuditConfig] WHERE TableName = @Table;
    SET @mode = COALESCE(@mode, 'All'); SET @thr = COALESCE(@thr, 100);

    DECLARE @sch SYSNAME = OBJECT_SCHEMA_NAME(@obj), @tbl SYSNAME = OBJECT_NAME(@obj);
    DECLARE @trg NVARCHAR(300) = QUOTENAME(@sch) + N'.' + QUOTENAME(N'TR_' + @tbl + N'_Audit');
    IF @mode = 'Off' BEGIN EXEC (N'DROP TRIGGER IF EXISTS ' + @trg); RETURN; END;

    IF @lbl IS NOT NULL AND COL_LENGTH(@Table, @lbl) IS NULL SET @lbl = NULL;
    IF @pcol IS NOT NULL AND COL_LENGTH(@Table, @pcol) IS NULL SET @pcol = NULL;

    -- audited columns (computed / blob columns skipped)
    DECLARE @cols TABLE (name SYSNAME PRIMARY KEY, secret BIT);
    INSERT INTO @cols
    SELECT c.name, CASE WHEN c.name LIKE '%Password%' OR c.name LIKE '%Secret%' OR c.name LIKE '%Token%' OR c.name LIKE '%Hash%'
                          OR c.name LIKE '%ApiKey%' OR c.name LIKE '%BadgeCode%' OR c.name LIKE '%Encrypted%' THEN 1 ELSE 0 END
    FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id
    WHERE c.object_id = @obj AND c.is_computed = 0 AND t.name NOT IN ('varbinary','image','timestamp','xml','geography','geometry')
      AND c.name NOT IN ('Id','UpdatedAt','UpdatedBy','Version','RowVersion','LastMovementAt','LastLoginAt','LastLoginIp')
      AND (@mode = 'All' OR c.name IN (SELECT LTRIM(RTRIM(value)) FROM STRING_SPLIT(@fields, ',')));
    IF NOT EXISTS (SELECT 1 FROM @cols) BEGIN EXEC (N'DROP TRIGGER IF EXISTS ' + @trg); RETURN; END;

    -- extra columns needed for label / parent / owner / warehouse / user fallback (selected, not diffed)
    DECLARE @extra TABLE (name SYSNAME PRIMARY KEY);
    INSERT INTO @extra SELECT n FROM (VALUES (@lbl), (@pcol), ('OwnerId'), ('WarehouseId'), ('CreatedBy'), ('UpdatedBy'), ('CreatedAt')) v(n)
    WHERE n IS NOT NULL AND COL_LENGTH(@Table, n) IS NOT NULL AND n NOT IN (SELECT name FROM @cols);

    DECLARE @sel NVARCHAR(MAX) = N'x.[Id]', @upd NVARCHAR(MAX) = N'', @diffKeys NVARCHAR(MAX) = N'', @bulk NVARCHAR(MAX) = N'', @secret NVARCHAR(MAX) = N'';
    SELECT @sel += N', x.' + QUOTENAME(name) FROM (SELECT name FROM @cols UNION SELECT name FROM @extra) a;
    SELECT @upd += CASE WHEN @upd = N'' THEN N'' ELSE N' OR ' END + N'UPDATE(' + QUOTENAME(name) + N')' FROM @cols WHERE name NOT IN ('CreatedAt','CreatedBy');
    SELECT @diffKeys += CASE WHEN @diffKeys = N'' THEN N'' ELSE N',' END + N'''' + name + N'''' FROM @cols;
    SELECT @secret += N',''' + name + N'''' FROM @cols WHERE secret = 1;
    SELECT @bulk += CASE WHEN @bulk = N'' THEN N'' ELSE N' UNION ALL ' END
        + N'SELECT f = ''' + name + N''', n = CASE WHEN COUNT(DISTINCT v) = 1 AND COUNT(*) = COUNT(v) THEN '
        + CASE WHEN secret = 1 THEN N'N''***''' ELSE N'LEFT(MAX(v), 1000)' END
        + N' WHEN COUNT(v) = 0 THEN NULL END, changedRows = COUNT(*), distinctValues = COUNT(DISTINCT v) FROM (SELECT v = CONVERT(NVARCHAR(4000), i.'
        + QUOTENAME(name) + N') FROM inserted i JOIN deleted d ON d.[Id] = i.[Id] WHERE UPDATE(' + QUOTENAME(name) + N') AND EXISTS (SELECT i.'
        + QUOTENAME(name) + N' EXCEPT SELECT d.' + QUOTENAME(name) + N')) q HAVING COUNT(*) > 0'
        FROM @cols WHERE name NOT IN ('CreatedAt','CreatedBy');
    IF @upd = N'' SET @upd = N'1 = 0';
    IF @bulk = N'' SET @bulk = N'SELECT f = NULL, n = NULL, changedRows = NULL, distinctValues = NULL WHERE 1 = 0';

    DECLARE @label NVARCHAR(400) = CASE WHEN @lbl IS NULL THEN N'NULL'
        ELSE N'LEFT(COALESCE(JSON_VALUE(j.nj, ''$.' + @lbl + N'''), JSON_VALUE(j.oj, ''$.' + @lbl + N''')), 200)' END;
    DECLARE @parent NVARCHAR(400) = CASE WHEN @pcol IS NULL THEN N'NULL'
        ELSE N'COALESCE(JSON_VALUE(j.nj, ''$.' + @pcol + N'''), JSON_VALUE(j.oj, ''$.' + @pcol + N'''))' END;
    DECLARE @ptypeS NVARCHAR(200) = CASE WHEN @pcol IS NULL OR @ptype IS NULL THEN N'NULL' ELSE N'''' + @ptype + N'''' END;
    DECLARE @ent NVARCHAR(200) = N'''' + @sch + N'.' + @tbl + N'''';

    DECLARE @sql NVARCHAR(MAX) = N'
CREATE OR ALTER TRIGGER ' + @trg + N' ON ' + QUOTENAME(@sch) + N'.' + QUOTENAME(@tbl) + N'
AFTER INSERT, UPDATE, DELETE AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @ni INT = (SELECT COUNT(*) FROM inserted), @nd INT = (SELECT COUNT(*) FROM deleted);
    IF @ni = 0 AND @nd = 0 RETURN;
    DECLARE @act CHAR(1) = CASE WHEN @ni > 0 AND @nd > 0 THEN ''U'' WHEN @ni > 0 THEN ''I'' ELSE ''D'' END;
    IF @act = ''U'' AND NOT (' + @upd + N') RETURN;   -- no audited field touched

    DECLARE @uid UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N''wms.uid'')),
            @un NVARCHAR(200) = CONVERT(NVARCHAR(200), SESSION_CONTEXT(N''wms.uname'')),
            @src VARCHAR(20) = COALESCE(CONVERT(VARCHAR(20), SESSION_CONTEXT(N''wms.src'')), ''Sql''),
            @cid VARCHAR(64) = CONVERT(VARCHAR(64), SESSION_CONTEXT(N''wms.cid'')),
            @ip VARCHAR(45) = CONVERT(VARCHAR(45), SESSION_CONTEXT(N''wms.ip'')),
            @dev NVARCHAR(100) = CONVERT(NVARCHAR(100), SESSION_CONTEXT(N''wms.dev'')),
            @why NVARCHAR(500) = CONVERT(NVARCHAR(500), SESSION_CONTEXT(N''wms.reason''));

    IF (CASE WHEN @ni > @nd THEN @ni ELSE @nd END) > ' + CONVERT(NVARCHAR(10), @thr) + N'
    BEGIN
        -- bulk statement: one event
        INSERT INTO [audit].[ChangeLog] (EntityType, EntityId, [Action], BulkAction, RowsAffected, Keys, Changes,
            UserId, UserName, Source, CorrelationId, ClientIp, DeviceId, Reason)
        SELECT ' + @ent + N', N''*'', ''B'', @act, CASE WHEN @ni > @nd THEN @ni ELSE @nd END,
            (SELECT ''['' + STRING_AGG(CONVERT(VARCHAR(MAX), CHAR(34) + CONVERT(VARCHAR(64), k.Id) + CHAR(34)), '','') + '']'' FROM (SELECT TOP (20000) Id FROM (SELECT Id FROM inserted UNION SELECT Id FROM deleted) u) k),
            CASE WHEN @act = ''U'' THEN (SELECT f, n, changedRows, distinctValues FROM (' + @bulk + N') b FOR JSON PATH) END,
            @uid, @un, @src, @cid, @ip, @dev, @why;
        RETURN;
    END;

    INSERT INTO [audit].[ChangeLog]
        (EntityType, EntityId, [Action], Label, ParentType, ParentId, OwnerId, WarehouseId, Changes,
         UserId, UserName, Source, CorrelationId, ClientIp, DeviceId, Reason)
    SELECT ' + @ent + N', CONVERT(NVARCHAR(64), k.Id), @act,
           ' + @label + N', ' + @ptypeS + N', ' + @parent + N',
           TRY_CONVERT(UNIQUEIDENTIFIER, COALESCE(JSON_VALUE(j.nj, ''$.OwnerId''), JSON_VALUE(j.oj, ''$.OwnerId''))),
           TRY_CONVERT(UNIQUEIDENTIFIER, COALESCE(JSON_VALUE(j.nj, ''$.WarehouseId''), JSON_VALUE(j.oj, ''$.WarehouseId''))),
           c.ch,
           COALESCE(@uid, TRY_CONVERT(UNIQUEIDENTIFIER, COALESCE(JSON_VALUE(j.nj, ''$.UpdatedBy''), JSON_VALUE(j.nj, ''$.CreatedBy'')))),
           @un, @src, @cid, @ip, @dev, @why
    FROM (SELECT Id FROM inserted UNION SELECT Id FROM deleted) k
    CROSS APPLY (SELECT
        nj = (SELECT ' + @sel + N' FROM inserted x WHERE x.Id = k.Id FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES),
        oj = (SELECT ' + @sel + N' FROM deleted  x WHERE x.Id = k.Id FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES)) j
    CROSS APPLY (SELECT ch = (
        SELECT f = d.k,
               o = CASE WHEN d.k IN (N''''' + @secret + N') AND d.ov IS NOT NULL THEN N''***'' ELSE LEFT(d.ov, 1000) END,
               n = CASE WHEN d.k IN (N''''' + @secret + N') AND d.nv IS NOT NULL THEN N''***'' ELSE LEFT(d.nv, 1000) END
        FROM (SELECT k = COALESCE(n.[key], o.[key]), nv = n.[value], ov = o.[value]
              FROM OPENJSON(j.nj) n FULL JOIN OPENJSON(j.oj) o ON o.[key] = n.[key]) d
        WHERE d.k IN (' + @diffKeys + N')
          AND (@act <> ''U'' OR d.k NOT IN (''CreatedAt'', ''CreatedBy''))
          AND ISNULL(d.nv, N''<null>'') <> ISNULL(d.ov, N''<null>'')
        FOR JSON PATH)) c
    WHERE @act <> ''U'' OR c.ch IS NOT NULL;
END;';
    EXEC sys.sp_executesql @sql;
END;";

    public override void Down()
    {
        Execute.Sql(@"
DECLARE @s NVARCHAR(MAX) = N'';
SELECT @s += N'DROP TRIGGER ' + QUOTENAME(OBJECT_SCHEMA_NAME(t.parent_id)) + N'.' + QUOTENAME(t.name) + N';'
FROM sys.triggers t WHERE t.name LIKE 'TR[_]%[_]Audit' AND t.parent_class = 1;
EXEC sys.sp_executesql @s;
DROP PROCEDURE IF EXISTS [audit].[usp_ApplyAuditConfig];
DROP PROCEDURE IF EXISTS [audit].[usp_PurgeChangeLog];
DROP PROCEDURE IF EXISTS [audit].[usp_ExtendChangeLogPartitions];
DROP TABLE IF EXISTS [audit].[AuditConfig];
DROP TABLE IF EXISTS [audit].[Settings];");
        // Back to 037's non-partitioned table (history in the partitioned table is dropped:
        // rolling back this far is a dev-only operation).
        Execute.Sql(@"
DROP TABLE [audit].[ChangeLog];
DROP PARTITION SCHEME [PS_AuditMonth];
DROP PARTITION FUNCTION [PF_AuditMonth];");
        Execute.Sql(@"
CREATE TABLE [audit].[ChangeLog] (
    [Id] BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT [PK_ChangeLog] PRIMARY KEY CLUSTERED,
    [OccurredAt] DATETIME2(3) NOT NULL CONSTRAINT [DF_ChangeLog_OccurredAt] DEFAULT (SYSUTCDATETIME()),
    [EntityType] VARCHAR(100) NOT NULL, [EntityId] NVARCHAR(64) NOT NULL, [Action] CHAR(1) NOT NULL,
    [Label] NVARCHAR(200) NULL, [ParentType] VARCHAR(100) NULL, [ParentId] NVARCHAR(64) NULL,
    [OwnerId] UNIQUEIDENTIFIER NULL, [WarehouseId] UNIQUEIDENTIFIER NULL, [Changes] NVARCHAR(MAX) NULL,
    [UserId] UNIQUEIDENTIFIER NULL, [UserName] NVARCHAR(200) NULL, [Source] VARCHAR(20) NULL,
    [CorrelationId] VARCHAR(64) NULL, [ClientIp] VARCHAR(45) NULL, [DeviceId] NVARCHAR(100) NULL, [Reason] NVARCHAR(500) NULL,
    CONSTRAINT [CK_ChangeLog_Action] CHECK ([Action] IN ('I','U','D'))
) WITH (DATA_COMPRESSION = PAGE);
CREATE INDEX [IX_ChangeLog_Entity] ON [audit].[ChangeLog] ([EntityType], [EntityId], [Id] DESC) WITH (DATA_COMPRESSION = PAGE);
CREATE INDEX [IX_ChangeLog_OccurredAt] ON [audit].[ChangeLog] ([OccurredAt] DESC) INCLUDE ([EntityType], [Action], [UserId], [OwnerId]) WITH (DATA_COMPRESSION = PAGE);");
        Execute.Sql(@"
CREATE TRIGGER [audit].[TR_ChangeLog_Immutable] ON [audit].[ChangeLog]
INSTEAD OF UPDATE, DELETE AS BEGIN THROW 51000, 'audit.ChangeLog is append-only.', 1; END;");
    }

    private static string Q(string? s) => s is null ? "NULL" : $"'{s}'";
}
