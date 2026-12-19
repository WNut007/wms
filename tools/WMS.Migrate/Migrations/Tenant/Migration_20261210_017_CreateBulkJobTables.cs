using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS module (docs/oms/OMS_Schema_v1.2.sql). Excel import / update / export jobs and their per-row validation results (2 tables).
// Raw T-SQL on purpose: the script is the reviewed source of truth (CHECKs, filtered and
// INCLUDE indexes, named constraints) and FluentMigrator has no fluent form for most of it.
[Migration(20261210017L)]
[Tags("Tenant")]
public class Migration_20261210_017_CreateBulkJobTables : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"-- integration.BulkJobs
--   One Excel/CSV import, update or export job. The file is validated first; nothing is written until confirmed.
CREATE TABLE [integration].[BulkJobs] (
    [Id]            UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_BulkJobs_Id] DEFAULT (NEWSEQUENTIALID()),
    [OwnerId]       UNIQUEIDENTIFIER   NULL,      -- NULL = operator-level job
    [JobType]       VARCHAR(40)        NOT NULL,  -- e.g. OrderImport, OrderUpdate, ProductImport, PriceUpdate, SkuMap, SkuUnmap, TrackingUpdate
    [Mode]          VARCHAR(10)        NOT NULL,  -- Import | Update | Export
    [FileName]      NVARCHAR(260)      NOT NULL,
    [FileUrl]       NVARCHAR(500)      NULL,
    [ErrorFileUrl]  NVARCHAR(500)      NULL,      -- rows with problems + reason, for download
    [Status]        VARCHAR(20)        NOT NULL CONSTRAINT [DF_BulkJobs_Status] DEFAULT ('Uploaded'),
    [OnError]       VARCHAR(12)        NOT NULL CONSTRAINT [DF_BulkJobs_OnError] DEFAULT ('SkipBadRows'),
    [TotalRows]     INT                NOT NULL CONSTRAINT [DF_BulkJobs_TotalRows] DEFAULT (0),
    [OkRows]        INT                NOT NULL CONSTRAINT [DF_BulkJobs_OkRows] DEFAULT (0),
    [WarningRows]   INT                NOT NULL CONSTRAINT [DF_BulkJobs_WarningRows] DEFAULT (0),
    [ErrorRows]     INT                NOT NULL CONSTRAINT [DF_BulkJobs_ErrorRows] DEFAULT (0),
    [AppliedRows]   INT                NOT NULL CONSTRAINT [DF_BulkJobs_AppliedRows] DEFAULT (0),
    [StartedAt]     DATETIME2          NULL,
    [FinishedAt]    DATETIME2          NULL,
    [CreatedAt]     DATETIME2          NOT NULL CONSTRAINT [DF_BulkJobs_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]     DATETIME2          NULL,
    [CreatedBy]     UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]     UNIQUEIDENTIFIER   NULL,
    [Version]       INT                NOT NULL CONSTRAINT [DF_BulkJobs_Version] DEFAULT (0),
    CONSTRAINT [PK_BulkJobs] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_BulkJobs_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_BulkJobs_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_BulkJobs_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_BulkJobs_Mode] CHECK ([Mode] IN ('Import', 'Update', 'Export')),
    CONSTRAINT [CK_BulkJobs_Status] CHECK ([Status] IN ('Uploaded', 'Validating', 'Validated', 'Applying', 'Completed', 'Failed', 'Cancelled')),
    CONSTRAINT [CK_BulkJobs_OnError] CHECK ([OnError] IN ('SkipBadRows', 'AllOrNothing'))
);
CREATE INDEX [IX_BulkJobs_Owner_CreatedAt] ON [integration].[BulkJobs] ([OwnerId], [CreatedAt] DESC) INCLUDE ([JobType], [Mode], [Status], [FileName], [TotalRows], [ErrorRows]);
CREATE INDEX [IX_BulkJobs_Active] ON [integration].[BulkJobs] ([Status], [CreatedAt]) WHERE [Status] IN ('Uploaded', 'Validating', 'Applying');");

        Execute.Sql(@"-- integration.BulkJobRows
--   Per-row validation result. Only rows with a warning or an error are stored (append-only).
CREATE TABLE [integration].[BulkJobRows] (
    [Id]          BIGINT             IDENTITY(1,1) NOT NULL,
    [BulkJobId]   UNIQUEIDENTIFIER   NOT NULL,
    [RowNo]       INT                NOT NULL,
    [Severity]    VARCHAR(8)         NOT NULL,   -- Warning | Error
    [ColumnName]  NVARCHAR(100)      NULL,
    [RawValue]    NVARCHAR(400)      NULL,
    [ReasonCode]  VARCHAR(40)        NOT NULL,
    [Message]     NVARCHAR(400)      NOT NULL,
    CONSTRAINT [PK_BulkJobRows] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_BulkJobRows_BulkJob] FOREIGN KEY ([BulkJobId]) REFERENCES [integration].[BulkJobs] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [CK_BulkJobRows_Severity] CHECK ([Severity] IN ('Warning', 'Error'))
);
CREATE INDEX [IX_BulkJobRows_Job_Row] ON [integration].[BulkJobRows] ([BulkJobId], [RowNo]) INCLUDE ([Severity], [ColumnName], [ReasonCode], [Message]);");
    }

    public override void Down()
    {
        Execute.Sql(@"IF OBJECT_ID(N'integration.BulkJobRows', N'U') IS NOT NULL DROP TABLE [integration].[BulkJobRows];");
        Execute.Sql(@"IF OBJECT_ID(N'integration.BulkJobs', N'U') IS NOT NULL DROP TABLE [integration].[BulkJobs];");
    }
}
