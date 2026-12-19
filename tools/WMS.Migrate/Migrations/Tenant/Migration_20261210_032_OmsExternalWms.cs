using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// Hand-off to a customer's own warehouse system (external WMS) over an API, for
// tenants on the OMS-only plan (and for any tenant with a warehouse we do not run).
//   - oms.ExternalWmsConnections: one per external system. The API key is stored
//     only as a SHA-256 hash; the webhook secret is encrypted (ISecretProtector).
//   - oms.ExternalWmsWarehouses: which of our warehouse rows that system runs,
//     with its own code for each.
//   - oms.ExternalStock: free stock the external system reports, used for routing.
//   - oms.ExternalWmsOutbox: events pushed to the system's webhook (retried).
//   - oms.ExternalWmsCalls: log of calls the system made to us (support / audit).
//   - oms.FulfillmentOrders: which connection a part went to, when it was taken
//     (acknowledged), the system's own reference, carrier and tracking number.
//   - permission OMS.EXTERNAL_WMS.
[Migration(20261210032L)]
[Tags("Tenant")]
public class Migration_20261210_032_OmsExternalWms : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"
CREATE TABLE [oms].[ExternalWmsConnections] (
    [Id]                  UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_ExternalWmsConnections_Id] DEFAULT (NEWID()),
    [Name]                NVARCHAR(100)      NOT NULL,
    [ApiKeyHash]          VARBINARY(32)      NOT NULL,
    [ApiKeyLast4]         VARCHAR(4)         NOT NULL,
    [WebhookUrl]          NVARCHAR(500)      NULL,
    [WebhookSecretEnc]    VARBINARY(1024)    NULL,
    [IsActive]            BIT                NOT NULL CONSTRAINT [DF_ExternalWmsConnections_IsActive] DEFAULT (1),
    [LastCallAt]          DATETIME2          NULL,
    [CreatedAt]           DATETIME2          NOT NULL CONSTRAINT [DF_ExternalWmsConnections_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]           DATETIME2          NULL,
    [CreatedBy]           UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]           UNIQUEIDENTIFIER   NULL,
    [Version]             INT                NOT NULL CONSTRAINT [DF_ExternalWmsConnections_Version] DEFAULT (0),
    CONSTRAINT [PK_ExternalWmsConnections] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ExternalWmsConnections_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_ExternalWmsConnections_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id])
);
CREATE UNIQUE INDEX [UX_ExternalWmsConnections_ApiKeyHash] ON [oms].[ExternalWmsConnections] ([ApiKeyHash]);

CREATE TABLE [oms].[ExternalWmsWarehouses] (
    [ConnectionId]   UNIQUEIDENTIFIER   NOT NULL,
    [WarehouseId]    UNIQUEIDENTIFIER   NOT NULL,
    [ExternalCode]   VARCHAR(50)        NOT NULL,
    CONSTRAINT [PK_ExternalWmsWarehouses] PRIMARY KEY CLUSTERED ([ConnectionId], [WarehouseId]),
    CONSTRAINT [FK_ExternalWmsWarehouses_Connection] FOREIGN KEY ([ConnectionId]) REFERENCES [oms].[ExternalWmsConnections] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_ExternalWmsWarehouses_Warehouse] FOREIGN KEY ([WarehouseId]) REFERENCES [master].[Warehouses] ([Id])
);
-- A warehouse is run by one external system at most.
CREATE UNIQUE INDEX [UX_ExternalWmsWarehouses_Warehouse] ON [oms].[ExternalWmsWarehouses] ([WarehouseId]);
CREATE UNIQUE INDEX [UX_ExternalWmsWarehouses_Code] ON [oms].[ExternalWmsWarehouses] ([ConnectionId], [ExternalCode]);

CREATE TABLE [oms].[ExternalStock] (
    [WarehouseId]   UNIQUEIDENTIFIER   NOT NULL,
    [OwnerId]       UNIQUEIDENTIFIER   NOT NULL,
    [ProductId]     UNIQUEIDENTIFIER   NOT NULL,
    [UomId]         UNIQUEIDENTIFIER   NOT NULL,
    [Available]     DECIMAL(18,4)      NOT NULL,
    [ReportedAt]    DATETIME2          NOT NULL CONSTRAINT [DF_ExternalStock_ReportedAt] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_ExternalStock] PRIMARY KEY CLUSTERED ([WarehouseId], [OwnerId], [ProductId], [UomId]),
    CONSTRAINT [FK_ExternalStock_Warehouse] FOREIGN KEY ([WarehouseId]) REFERENCES [master].[Warehouses] ([Id]),
    CONSTRAINT [FK_ExternalStock_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_ExternalStock_Product] FOREIGN KEY ([ProductId]) REFERENCES [master].[Products] ([Id]),
    CONSTRAINT [FK_ExternalStock_Uom] FOREIGN KEY ([UomId]) REFERENCES [master].[UnitsOfMeasure] ([Id]),
    CONSTRAINT [CK_ExternalStock_Available] CHECK ([Available] >= 0)
);
CREATE INDEX [IX_ExternalStock_Owner_Product] ON [oms].[ExternalStock] ([OwnerId], [ProductId]) INCLUDE ([Available], [ReportedAt]);

CREATE TABLE [oms].[ExternalWmsOutbox] (
    [Id]                   BIGINT             NOT NULL IDENTITY(1,1),
    [ConnectionId]         UNIQUEIDENTIFIER   NOT NULL,
    [FulfillmentOrderId]   UNIQUEIDENTIFIER   NOT NULL,
    [EventType]            VARCHAR(40)        NOT NULL,
    [CreatedAt]            DATETIME2          NOT NULL CONSTRAINT [DF_ExternalWmsOutbox_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [Attempts]             INT                NOT NULL CONSTRAINT [DF_ExternalWmsOutbox_Attempts] DEFAULT (0),
    [NextAttemptAt]        DATETIME2          NOT NULL CONSTRAINT [DF_ExternalWmsOutbox_NextAttemptAt] DEFAULT (SYSUTCDATETIME()),
    [SentAt]               DATETIME2          NULL,
    [GaveUpAt]             DATETIME2          NULL,
    [LastError]            NVARCHAR(500)      NULL,
    CONSTRAINT [PK_ExternalWmsOutbox] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ExternalWmsOutbox_Connection] FOREIGN KEY ([ConnectionId]) REFERENCES [oms].[ExternalWmsConnections] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_ExternalWmsOutbox_FulfillmentOrder] FOREIGN KEY ([FulfillmentOrderId]) REFERENCES [oms].[FulfillmentOrders] ([Id]),
    CONSTRAINT [CK_ExternalWmsOutbox_EventType] CHECK ([EventType] IN ('order.created', 'order.cancel_requested'))
);
CREATE INDEX [IX_ExternalWmsOutbox_Due] ON [oms].[ExternalWmsOutbox] ([NextAttemptAt]) INCLUDE ([ConnectionId])
    WHERE [SentAt] IS NULL AND [GaveUpAt] IS NULL;

CREATE TABLE [oms].[ExternalWmsCalls] (
    [Id]             BIGINT             NOT NULL IDENTITY(1,1),
    [ConnectionId]   UNIQUEIDENTIFIER   NOT NULL,
    [Operation]      VARCHAR(40)        NOT NULL,
    [Reference]      VARCHAR(100)       NULL,
    [StatusCode]     INT                NOT NULL,
    [Message]        NVARCHAR(500)      NULL,
    [CalledAt]       DATETIME2          NOT NULL CONSTRAINT [DF_ExternalWmsCalls_CalledAt] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_ExternalWmsCalls] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ExternalWmsCalls_Connection] FOREIGN KEY ([ConnectionId]) REFERENCES [oms].[ExternalWmsConnections] ([Id]) ON DELETE CASCADE
);
CREATE INDEX [IX_ExternalWmsCalls_Connection] ON [oms].[ExternalWmsCalls] ([ConnectionId], [CalledAt] DESC);");

        Execute.Sql(@"
ALTER TABLE [oms].[FulfillmentOrders] ADD
    [ExternalConnectionId]   UNIQUEIDENTIFIER   NULL,
    [ExternalAckedAt]        DATETIME2          NULL,
    [ExternalReference]      VARCHAR(100)       NULL,
    [CarrierName]            NVARCHAR(100)      NULL,
    [TrackingNumber]         VARCHAR(100)       NULL;");
        Execute.Sql(@"
ALTER TABLE [oms].[FulfillmentOrders] ADD CONSTRAINT [FK_FulfillmentOrders_ExternalConnection]
    FOREIGN KEY ([ExternalConnectionId]) REFERENCES [oms].[ExternalWmsConnections] ([Id]);
CREATE INDEX [IX_FulfillmentOrders_External] ON [oms].[FulfillmentOrders] ([ExternalConnectionId], [Status])
    INCLUDE ([ExternalAckedAt], [FulfillmentNumber]) WHERE [ExternalConnectionId] IS NOT NULL;");

        Execute.Sql(@"
INSERT INTO [security].[Functions] (Id, Code, Name, Module, DisplayOrder, IsActive, CreatedAt)
SELECT NEWID(), 'OMS.EXTERNAL_WMS', N'OMS external WMS connections', 'Oms', 12, 1, SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM [security].[Functions] f WHERE f.Code = 'OMS.EXTERNAL_WMS');
INSERT INTO [security].[RoleFunctionPermissions]
    (Id, RoleId, FunctionId, CanView, CanAdd, CanEdit, CanDelete, CanApprove, CreatedAt)
SELECT NEWID(), r.Id, f.Id, 1, 0, 0, 0, 0, SYSUTCDATETIME()
FROM [security].[Roles] r
CROSS JOIN [security].[Functions] f
WHERE r.Code = 'MANAGER' AND f.Code = 'OMS.EXTERNAL_WMS'
  AND NOT EXISTS (SELECT 1 FROM [security].[RoleFunctionPermissions] rfp WHERE rfp.RoleId = r.Id AND rfp.FunctionId = f.Id);");
    }

    public override void Down()
    {
        Execute.Sql(@"
DELETE rfp FROM [security].[RoleFunctionPermissions] rfp
JOIN [security].[Functions] f ON f.Id = rfp.FunctionId WHERE f.Code = 'OMS.EXTERNAL_WMS';
DELETE FROM [security].[Functions] WHERE Code = 'OMS.EXTERNAL_WMS';
DROP INDEX [IX_FulfillmentOrders_External] ON [oms].[FulfillmentOrders];
ALTER TABLE [oms].[FulfillmentOrders] DROP CONSTRAINT [FK_FulfillmentOrders_ExternalConnection];
ALTER TABLE [oms].[FulfillmentOrders] DROP COLUMN [ExternalConnectionId], [ExternalAckedAt], [ExternalReference], [CarrierName], [TrackingNumber];
DROP TABLE [oms].[ExternalWmsCalls];
DROP TABLE [oms].[ExternalWmsOutbox];
DROP TABLE [oms].[ExternalStock];
DROP TABLE [oms].[ExternalWmsWarehouses];
DROP TABLE [oms].[ExternalWmsConnections];");
    }
}
