using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS module (docs/oms/OMS_Schema_v1.2.sql). Section 10b: Owner portal: who may log in for an Owner, and the event stream they see (4 tables).
// Raw T-SQL on purpose: the script is the reviewed source of truth (CHECKs, filtered and
// INCLUDE indexes, named constraints) and FluentMigrator has no fluent form for most of it.
[Migration(20261210014L)]
[Tags("Tenant")]
public class Migration_20261210_014_CreateOmsPortalTables : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"-- oms.OwnerPortalUsers
--   Links a login (security.Users) to the Owner it may see. A portal user sees ONLY rows of their Owner(s).
CREATE TABLE [oms].[OwnerPortalUsers] (
    [Id]           UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_OwnerPortalUsers_Id] DEFAULT (NEWID()),
    [UserId]       UNIQUEIDENTIFIER   NOT NULL,
    [OwnerId]      UNIQUEIDENTIFIER   NOT NULL,
    [PortalRole]   VARCHAR(10)        NOT NULL CONSTRAINT [DF_OwnerPortalUsers_PortalRole] DEFAULT ('Viewer'),  -- Operator: map SKU, key orders; Admin: manage shops + users
    [IsActive]     BIT                NOT NULL CONSTRAINT [DF_OwnerPortalUsers_IsActive] DEFAULT (1),
    [CreatedAt]    DATETIME2          NOT NULL CONSTRAINT [DF_OwnerPortalUsers_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]    DATETIME2          NULL,
    [CreatedBy]    UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]    UNIQUEIDENTIFIER   NULL,
    [Version]      INT                NOT NULL CONSTRAINT [DF_OwnerPortalUsers_Version] DEFAULT (0),
    CONSTRAINT [PK_OwnerPortalUsers] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_OwnerPortalUsers_User] FOREIGN KEY ([UserId]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_OwnerPortalUsers_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_OwnerPortalUsers_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_OwnerPortalUsers_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_OwnerPortalUsers_PortalRole] CHECK ([PortalRole] IN ('Viewer', 'Operator', 'Admin'))
);
CREATE UNIQUE INDEX [UX_OwnerPortalUsers_User_Owner] ON [oms].[OwnerPortalUsers] ([UserId], [OwnerId]);");

        Execute.Sql(@"-- oms.DashboardLayouts
--   Per-user dashboard: which widgets are shown, their order and size. Operators and portal users each keep their own.
CREATE TABLE [oms].[DashboardLayouts] (
    [Id]             UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_DashboardLayouts_Id] DEFAULT (NEWID()),
    [UserId]         UNIQUEIDENTIFIER   NOT NULL,
    [DashboardKey]   VARCHAR(30)        NOT NULL CONSTRAINT [DF_DashboardLayouts_DashboardKey] DEFAULT ('overview'),  -- overview / shipping / portal
    [Name]           NVARCHAR(100)      NULL,
    [LayoutJson]     NVARCHAR(MAX)      NOT NULL,  -- [{widget, x, y, w, h, settings}]
    [IsDefault]      BIT                NOT NULL CONSTRAINT [DF_DashboardLayouts_IsDefault] DEFAULT (1),
    [CreatedAt]      DATETIME2          NOT NULL CONSTRAINT [DF_DashboardLayouts_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]      DATETIME2          NULL,
    [CreatedBy]      UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]      UNIQUEIDENTIFIER   NULL,
    [Version]        INT                NOT NULL CONSTRAINT [DF_DashboardLayouts_Version] DEFAULT (0),
    CONSTRAINT [PK_DashboardLayouts] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_DashboardLayouts_User] FOREIGN KEY ([UserId]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_DashboardLayouts_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_DashboardLayouts_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id])
);
CREATE UNIQUE INDEX [UX_DashboardLayouts_User_Key_Name] ON [oms].[DashboardLayouts] ([UserId], [DashboardKey], [Name]);");

        Execute.Sql(@"-- oms.OwnerEvents
--   Owner-facing event stream (append-only). Projected from integration.OutboxEvents + OMS actions into plain business events; internal-only events are never written here.
CREATE TABLE [oms].[OwnerEvents] (
    [Id]                 BIGINT             IDENTITY(1,1) NOT NULL,
    [OwnerId]            UNIQUEIDENTIFIER   NOT NULL,
    [EventType]          VARCHAR(60)        NOT NULL,  -- OrderReceived / OrderOnHold / OrderShipped / Delivered / ReturnReceived / StockLow / StockSyncFailed / ShopReauthRequired / SlipFlagged / InvoiceIssued / ...
    [Category]           VARCHAR(15)        NOT NULL,
    [Severity]           VARCHAR(10)        NOT NULL CONSTRAINT [DF_OwnerEvents_Severity] DEFAULT ('Info'),
    [Title]              NVARCHAR(300)      NOT NULL,
    [Detail]             NVARCHAR(1000)     NULL,
    [ShopId]             UNIQUEIDENTIFIER   NULL,
    [WarehouseId]        UNIQUEIDENTIFIER   NULL,
    [EntityType]         VARCHAR(40)        NULL,
    [EntityId]           UNIQUEIDENTIFIER   NULL,
    [EntityNumber]       VARCHAR(100)       NULL,  -- order no / tracking / SKU shown in the feed
    [NeedsOwnerAction]   BIT                NOT NULL CONSTRAINT [DF_OwnerEvents_NeedsOwnerAction] DEFAULT (0),  -- e.g. map SKU, re-connect shop, approve return
    [ResolvedAt]         DATETIME2          NULL,
    [OccurredAt]         DATETIME2          NOT NULL CONSTRAINT [DF_OwnerEvents_OccurredAt] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_OwnerEvents] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_OwnerEvents_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_OwnerEvents_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]),
    CONSTRAINT [FK_OwnerEvents_Warehouse] FOREIGN KEY ([WarehouseId]) REFERENCES [master].[Warehouses] ([Id]),
    CONSTRAINT [CK_OwnerEvents_Category] CHECK ([Category] IN ('Order', 'Stock', 'Return', 'Shipping', 'Payment', 'Billing', 'Connection', 'Catalogue')),
    CONSTRAINT [CK_OwnerEvents_Severity] CHECK ([Severity] IN ('Info', 'Success', 'Warning', 'Error'))
);
CREATE INDEX [IX_OwnerEvents_Stream] ON [oms].[OwnerEvents] ([OwnerId], [Id] DESC);
CREATE INDEX [IX_OwnerEvents_Action] ON [oms].[OwnerEvents] ([OwnerId], [NeedsOwnerAction]) WHERE [NeedsOwnerAction] = 1 AND [ResolvedAt] IS NULL;
CREATE INDEX [IX_OwnerEvents_Entity] ON [oms].[OwnerEvents] ([EntityType], [EntityId]);");

        Execute.Sql(@"-- oms.OwnerEventSubscriptions
--   Push the same stream outside the portal: email, LINE, or a signed webhook to the Owner own system.
CREATE TABLE [oms].[OwnerEventSubscriptions] (
    [Id]                     UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_OwnerEventSubscriptions_Id] DEFAULT (NEWID()),
    [OwnerId]                UNIQUEIDENTIFIER   NOT NULL,
    [Channel]                VARCHAR(10)        NOT NULL,
    [Endpoint]               NVARCHAR(500)      NOT NULL,
    [SecretEncrypted]        VARBINARY(MAX)     NULL,  -- webhook signing secret
    [CategoriesCsv]          VARCHAR(200)       NULL,  -- NULL = all categories
    [MinSeverity]            VARCHAR(10)        NOT NULL CONSTRAINT [DF_OwnerEventSubscriptions_MinSeverity] DEFAULT ('Info'),
    [IsActive]               BIT                NOT NULL CONSTRAINT [DF_OwnerEventSubscriptions_IsActive] DEFAULT (1),
    [LastDeliveredEventId]   BIGINT             NULL,
    [LastError]              NVARCHAR(500)      NULL,
    [CreatedAt]              DATETIME2          NOT NULL CONSTRAINT [DF_OwnerEventSubscriptions_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]              DATETIME2          NULL,
    [CreatedBy]              UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]              UNIQUEIDENTIFIER   NULL,
    [Version]                INT                NOT NULL CONSTRAINT [DF_OwnerEventSubscriptions_Version] DEFAULT (0),
    CONSTRAINT [PK_OwnerEventSubscriptions] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_OwnerEventSubscriptions_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_OwnerEventSubscriptions_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_OwnerEventSubscriptions_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_OwnerEventSubscriptions_Channel] CHECK ([Channel] IN ('Email', 'Line', 'Webhook')),
    CONSTRAINT [CK_OwnerEventSubscriptions_MinSeverity] CHECK ([MinSeverity] IN ('Info', 'Success', 'Warning', 'Error'))
);
CREATE INDEX [IX_OwnerEventSubscriptions_Owner] ON [oms].[OwnerEventSubscriptions] ([OwnerId], [IsActive]);");
    }

    public override void Down()
    {
        Execute.Sql(@"IF OBJECT_ID(N'oms.OwnerEventSubscriptions', N'U') IS NOT NULL DROP TABLE [oms].[OwnerEventSubscriptions];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.OwnerEvents', N'U') IS NOT NULL DROP TABLE [oms].[OwnerEvents];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.DashboardLayouts', N'U') IS NOT NULL DROP TABLE [oms].[DashboardLayouts];");
        Execute.Sql(@"IF OBJECT_ID(N'oms.OwnerPortalUsers', N'U') IS NOT NULL DROP TABLE [oms].[OwnerPortalUsers];");
    }
}
