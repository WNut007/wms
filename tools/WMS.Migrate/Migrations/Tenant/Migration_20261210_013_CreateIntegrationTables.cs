using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS module (docs/oms/OMS_Schema_v1.2.sql). Section 10: Integration plumbing: apps, tokens, inbox, outbox, jobs, cursors, blackouts, logs (9 tables).
// Raw T-SQL on purpose: the script is the reviewed source of truth (CHECKs, filtered and
// INCLUDE indexes, named constraints) and FluentMigrator has no fluent form for most of it.
[Migration(20261210013L)]
[Tags("Tenant")]
public class Migration_20261210_013_CreateIntegrationTables : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"-- integration.PlatformApps
--   Our developer app per platform (one app, many shops authorise it).
CREATE TABLE [integration].[PlatformApps] (
    [Id]                          UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_PlatformApps_Id] DEFAULT (NEWID()),
    [ChannelId]                   UNIQUEIDENTIFIER   NOT NULL,
    [Environment]                 VARCHAR(12)        NOT NULL CONSTRAINT [DF_PlatformApps_Environment] DEFAULT ('Production'),
    [AppKey]                      VARCHAR(200)       NOT NULL,
    [AppSecretEncrypted]          VARBINARY(MAX)     NOT NULL,
    [WebhookSecretEncrypted]      VARBINARY(MAX)     NULL,
    [ApiBaseUrl]                  VARCHAR(500)       NOT NULL,
    [RateLimitPerMinutePerShop]   INT                NOT NULL CONSTRAINT [DF_PlatformApps_RateLimitPerMinutePerShop] DEFAULT (600),
    [IsActive]                    BIT                NOT NULL CONSTRAINT [DF_PlatformApps_IsActive] DEFAULT (1),
    [CreatedAt]                   DATETIME2          NOT NULL CONSTRAINT [DF_PlatformApps_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]                   DATETIME2          NULL,
    [CreatedBy]                   UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]                   UNIQUEIDENTIFIER   NULL,
    [Version]                     INT                NOT NULL CONSTRAINT [DF_PlatformApps_Version] DEFAULT (0),
    CONSTRAINT [PK_PlatformApps] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_PlatformApps_Channel] FOREIGN KEY ([ChannelId]) REFERENCES [master].[Channels] ([Id]),
    CONSTRAINT [FK_PlatformApps_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_PlatformApps_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_PlatformApps_Environment] CHECK ([Environment] IN ('Sandbox', 'Production'))
);
CREATE UNIQUE INDEX [UX_PlatformApps_Channel_Env] ON [integration].[PlatformApps] ([ChannelId], [Environment]);");

        Execute.Sql(@"-- integration.ShopCredentials
--   OAuth tokens per shop. Encrypted; never written to logs.
CREATE TABLE [integration].[ShopCredentials] (
    [Id]                      UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_ShopCredentials_Id] DEFAULT (NEWID()),
    [ShopId]                  UNIQUEIDENTIFIER   NOT NULL,
    [AccessTokenEncrypted]    VARBINARY(MAX)     NULL,
    [RefreshTokenEncrypted]   VARBINARY(MAX)     NULL,
    [AccessTokenExpiresAt]    DATETIME2          NULL,
    [RefreshTokenExpiresAt]   DATETIME2          NULL,
    [Status]                  VARCHAR(15)        NOT NULL CONSTRAINT [DF_ShopCredentials_Status] DEFAULT ('Valid'),
    [LastRefreshedAt]         DATETIME2          NULL,
    [RefreshFailCount]        INT                NOT NULL CONSTRAINT [DF_ShopCredentials_RefreshFailCount] DEFAULT (0),
    [LastRefreshError]        NVARCHAR(500)      NULL,
    [CreatedAt]               DATETIME2          NOT NULL CONSTRAINT [DF_ShopCredentials_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]               DATETIME2          NULL,
    [CreatedBy]               UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]               UNIQUEIDENTIFIER   NULL,
    [Version]                 INT                NOT NULL CONSTRAINT [DF_ShopCredentials_Version] DEFAULT (0),
    CONSTRAINT [PK_ShopCredentials] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_ShopCredentials_ShopId] UNIQUE ([ShopId]),
    CONSTRAINT [FK_ShopCredentials_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_ShopCredentials_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_ShopCredentials_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_ShopCredentials_Status] CHECK ([Status] IN ('Valid', 'RefreshFailed', 'Revoked'))
);
CREATE INDEX [IX_ShopCredentials_Expiry] ON [integration].[ShopCredentials] ([AccessTokenExpiresAt]);");

        Execute.Sql(@"-- integration.ApiClients
--   API keys for Owners who push orders into us (off-platform API intake).
CREATE TABLE [integration].[ApiClients] (
    [Id]                   UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_ApiClients_Id] DEFAULT (NEWID()),
    [OwnerId]              UNIQUEIDENTIFIER   NOT NULL,
    [ShopId]               UNIQUEIDENTIFIER   NOT NULL,  -- the API-type shop orders land in
    [Name]                 NVARCHAR(100)      NOT NULL,
    [KeyPrefix]            VARCHAR(12)        NOT NULL,
    [KeyHash]              VARBINARY(64)      NOT NULL,
    [RateLimitPerMinute]   INT                NOT NULL CONSTRAINT [DF_ApiClients_RateLimitPerMinute] DEFAULT (120),
    [IsActive]             BIT                NOT NULL CONSTRAINT [DF_ApiClients_IsActive] DEFAULT (1),
    [ExpiresAt]            DATETIME2          NULL,
    [LastUsedAt]           DATETIME2          NULL,
    [CreatedAt]            DATETIME2          NOT NULL CONSTRAINT [DF_ApiClients_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]            DATETIME2          NULL,
    [CreatedBy]            UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]            UNIQUEIDENTIFIER   NULL,
    [Version]              INT                NOT NULL CONSTRAINT [DF_ApiClients_Version] DEFAULT (0),
    CONSTRAINT [PK_ApiClients] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_ApiClients_KeyPrefix] UNIQUE ([KeyPrefix]),
    CONSTRAINT [FK_ApiClients_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_ApiClients_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]),
    CONSTRAINT [FK_ApiClients_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_ApiClients_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id])
);");

        Execute.Sql(@"-- integration.InboundMessages
--   Raw inbox. Receive fast (store + ACK), process later. DedupKey makes webhook + polling duplicates harmless.
CREATE TABLE [integration].[InboundMessages] (
    [Id]                  BIGINT             IDENTITY(1,1) NOT NULL,
    [ChannelId]           UNIQUEIDENTIFIER   NOT NULL,
    [ShopId]              UNIQUEIDENTIFIER   NULL,
    [Source]              VARCHAR(10)        NOT NULL,
    [MessageType]         VARCHAR(50)        NOT NULL,  -- OrderCreated / OrderUpdated / OrderCancelled / ReturnRequested / TrackingUpdate / ...
    [ExternalRef]         VARCHAR(100)       NULL,
    [PlatformTimestamp]   DATETIME2          NULL,
    [DedupKey]            VARCHAR(250)       NOT NULL,  -- channel:shop:type:ref:platformTimestamp
    [Payload]             NVARCHAR(MAX)      NULL,  -- purged with buyer data
    [ContainsBuyerData]   BIT                NOT NULL CONSTRAINT [DF_InboundMessages_ContainsBuyerData] DEFAULT (1),
    [PayloadPurgedAt]     DATETIME2          NULL,
    [Status]              VARCHAR(12)        NOT NULL CONSTRAINT [DF_InboundMessages_Status] DEFAULT ('Pending'),
    [AttemptCount]        INT                NOT NULL CONSTRAINT [DF_InboundMessages_AttemptCount] DEFAULT (0),
    [NextAttemptAt]       DATETIME2          NULL,
    [LastError]           NVARCHAR(1000)     NULL,
    [ReceivedAt]          DATETIME2          NOT NULL CONSTRAINT [DF_InboundMessages_ReceivedAt] DEFAULT (SYSUTCDATETIME()),
    [ProcessedAt]         DATETIME2          NULL,
    CONSTRAINT [PK_InboundMessages] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_InboundMessages_DedupKey] UNIQUE ([DedupKey]),
    CONSTRAINT [FK_InboundMessages_Channel] FOREIGN KEY ([ChannelId]) REFERENCES [master].[Channels] ([Id]),
    CONSTRAINT [FK_InboundMessages_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]),
    CONSTRAINT [CK_InboundMessages_Source] CHECK ([Source] IN ('Webhook', 'Polling', 'Import', 'Api')),
    CONSTRAINT [CK_InboundMessages_Status] CHECK ([Status] IN ('Pending', 'Processing', 'Processed', 'Skipped', 'Failed', 'DeadLetter'))
);
CREATE INDEX [IX_InboundMessages_Queue] ON [integration].[InboundMessages] ([Status], [NextAttemptAt]) WHERE [Status] IN ('Pending','Failed');
CREATE INDEX [IX_InboundMessages_Ref] ON [integration].[InboundMessages] ([ShopId], [ExternalRef]);
CREATE INDEX [IX_InboundMessages_Purge] ON [integration].[InboundMessages] ([ReceivedAt]) WHERE [PayloadPurgedAt] IS NULL AND [ContainsBuyerData] = 1;");

        Execute.Sql(@"-- integration.OutboundJobs
--   Every call we owe a platform/carrier. Retried with backoff; failure kinds never mix: Transient (retry), Blackout (wait), Permanent (human).
CREATE TABLE [integration].[OutboundJobs] (
    [Id]                 BIGINT             IDENTITY(1,1) NOT NULL,
    [ShopId]             UNIQUEIDENTIFIER   NULL,
    [CarrierAccountId]   UNIQUEIDENTIFIER   NULL,
    [JobType]            VARCHAR(40)        NOT NULL,  -- PushStock / PushPrice / PushPromotion / ConfirmShipment / RequestLabel / CancelLabel / AckCancel / UploadInvoice / CreateParcel / ...
    [EntityType]         VARCHAR(40)        NULL,
    [EntityId]           UNIQUEIDENTIFIER   NULL,
    [IdempotencyKey]     VARCHAR(200)       NOT NULL,
    [Payload]            NVARCHAR(MAX)      NULL,
    [Priority]           INT                NOT NULL CONSTRAINT [DF_OutboundJobs_Priority] DEFAULT (100),
    [Status]             VARCHAR(16)        NOT NULL CONSTRAINT [DF_OutboundJobs_Status] DEFAULT ('Pending'),
    [FailureKind]        VARCHAR(10)        NULL,
    [AttemptCount]       INT                NOT NULL CONSTRAINT [DF_OutboundJobs_AttemptCount] DEFAULT (0),
    [MaxAttempts]        INT                NOT NULL CONSTRAINT [DF_OutboundJobs_MaxAttempts] DEFAULT (8),
    [NextAttemptAt]      DATETIME2          NULL,
    [LastError]          NVARCHAR(1000)     NULL,
    [LockedBy]           VARCHAR(100)       NULL,
    [LockedAt]           DATETIME2          NULL,
    [CreatedAt]          DATETIME2          NOT NULL CONSTRAINT [DF_OutboundJobs_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [CompletedAt]        DATETIME2          NULL,
    CONSTRAINT [PK_OutboundJobs] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_OutboundJobs_IdempotencyKey] UNIQUE ([IdempotencyKey]),
    CONSTRAINT [FK_OutboundJobs_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]),
    CONSTRAINT [FK_OutboundJobs_CarrierAccount] FOREIGN KEY ([CarrierAccountId]) REFERENCES [shipping].[CarrierAccounts] ([Id]),
    CONSTRAINT [CK_OutboundJobs_Status] CHECK ([Status] IN ('Pending', 'InProgress', 'Succeeded', 'RetryScheduled', 'WaitingBlackout', 'DeadLetter', 'Cancelled')),
    CONSTRAINT [CK_OutboundJobs_FailureKind] CHECK ([FailureKind] IS NULL OR [FailureKind] IN ('Transient', 'Blackout', 'Permanent'))
);
CREATE INDEX [IX_OutboundJobs_Queue] ON [integration].[OutboundJobs] ([Status], [Priority], [NextAttemptAt]) WHERE [Status] IN ('Pending','RetryScheduled','WaitingBlackout');
CREATE INDEX [IX_OutboundJobs_Shop] ON [integration].[OutboundJobs] ([ShopId], [Status]);
CREATE INDEX [IX_OutboundJobs_Entity] ON [integration].[OutboundJobs] ([EntityType], [EntityId]);");

        Execute.Sql(@"-- integration.OutboxEvents
--   WMS -> OMS events, written in the SAME transaction as the ledger/SO change (StockChanged, SoAllocated, SoPacked, SoShipped, SoCancelConfirmed, ReturnReceived...).
CREATE TABLE [integration].[OutboxEvents] (
    [Id]              BIGINT             IDENTITY(1,1) NOT NULL,
    [EventType]       VARCHAR(60)        NOT NULL,
    [AggregateType]   VARCHAR(40)        NOT NULL,
    [AggregateId]     UNIQUEIDENTIFIER   NOT NULL,
    [OwnerId]         UNIQUEIDENTIFIER   NULL,
    [ProductId]       UNIQUEIDENTIFIER   NULL,
    [WarehouseId]     UNIQUEIDENTIFIER   NULL,
    [Payload]         NVARCHAR(MAX)      NULL,
    [OccurredAt]      DATETIME2          NOT NULL CONSTRAINT [DF_OutboxEvents_OccurredAt] DEFAULT (SYSUTCDATETIME()),
    [ProcessedAt]     DATETIME2          NULL,
    [AttemptCount]    INT                NOT NULL CONSTRAINT [DF_OutboxEvents_AttemptCount] DEFAULT (0),
    [LastError]       NVARCHAR(1000)     NULL,
    CONSTRAINT [PK_OutboxEvents] PRIMARY KEY CLUSTERED ([Id])
);
CREATE INDEX [IX_OutboxEvents_Unprocessed] ON [integration].[OutboxEvents] ([Id]) WHERE [ProcessedAt] IS NULL;
CREATE INDEX [IX_OutboxEvents_Stock] ON [integration].[OutboxEvents] ([OwnerId], [ProductId]) WHERE [ProcessedAt] IS NULL AND [EventType] = 'StockChanged';");

        Execute.Sql(@"-- integration.SyncCursors
--   Where polling got to, per shop + resource. Windows overlap slightly so nothing falls through.
CREATE TABLE [integration].[SyncCursors] (
    [Id]               UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_SyncCursors_Id] DEFAULT (NEWID()),
    [ShopId]           UNIQUEIDENTIFIER   NOT NULL,
    [Resource]         VARCHAR(40)        NOT NULL,  -- Orders / Returns / Items / Settlements / InvoiceRequests
    [CursorValue]      NVARCHAR(400)      NULL,
    [LastWindowFrom]   DATETIME2          NULL,
    [LastWindowTo]     DATETIME2          NULL,
    [LastRunAt]        DATETIME2          NULL,
    [LastRunStatus]    VARCHAR(12)        NULL,
    [LastError]        NVARCHAR(500)      NULL,
    CONSTRAINT [PK_SyncCursors] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_SyncCursors_Shop] FOREIGN KEY ([ShopId]) REFERENCES [oms].[Shops] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [CK_SyncCursors_LastRunStatus] CHECK ([LastRunStatus] IS NULL OR [LastRunStatus] IN ('Ok', 'Failed', 'Skipped'))
);
CREATE UNIQUE INDEX [UX_SyncCursors_Shop_Resource] ON [integration].[SyncCursors] ([ShopId], [Resource]);");

        Execute.Sql(@"-- integration.PlatformBlackouts
--   Announced windows when a platform disables APIs (e.g. Lazada stock/price/listing APIs around 11.11). Jobs wait instead of failing.
CREATE TABLE [integration].[PlatformBlackouts] (
    [Id]          UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_PlatformBlackouts_Id] DEFAULT (NEWID()),
    [ChannelId]   UNIQUEIDENTIFIER   NOT NULL,
    [Region]      VARCHAR(2)         NOT NULL CONSTRAINT [DF_PlatformBlackouts_Region] DEFAULT ('TH'),
    [ApiGroup]    VARCHAR(12)        NOT NULL,
    [StartsAt]    DATETIME2          NOT NULL,
    [EndsAt]      DATETIME2          NOT NULL,
    [Title]       NVARCHAR(200)      NOT NULL,
    [SourceUrl]   VARCHAR(500)       NULL,
    [CreatedAt]   DATETIME2          NOT NULL CONSTRAINT [DF_PlatformBlackouts_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]   DATETIME2          NULL,
    [CreatedBy]   UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]   UNIQUEIDENTIFIER   NULL,
    [Version]     INT                NOT NULL CONSTRAINT [DF_PlatformBlackouts_Version] DEFAULT (0),
    CONSTRAINT [PK_PlatformBlackouts] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_PlatformBlackouts_Channel] FOREIGN KEY ([ChannelId]) REFERENCES [master].[Channels] ([Id]),
    CONSTRAINT [FK_PlatformBlackouts_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_PlatformBlackouts_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_PlatformBlackouts_ApiGroup] CHECK ([ApiGroup] IN ('Stock', 'Price', 'Listing', 'Image', 'All')),
    CONSTRAINT [CK_PlatformBlackouts_Window] CHECK ([EndsAt] > [StartsAt])
);
CREATE INDEX [IX_PlatformBlackouts_Window] ON [integration].[PlatformBlackouts] ([ChannelId], [StartsAt], [EndsAt]);");

        Execute.Sql(@"-- integration.ApiCallLog
--   Short-retention call log (no payloads, no tokens).
CREATE TABLE [integration].[ApiCallLog] (
    [Id]              BIGINT             IDENTITY(1,1) NOT NULL,
    [ChannelId]       UNIQUEIDENTIFIER   NULL,
    [CarrierId]       UNIQUEIDENTIFIER   NULL,
    [ShopId]          UNIQUEIDENTIFIER   NULL,
    [Direction]       VARCHAR(10)        NOT NULL,
    [Endpoint]        VARCHAR(200)       NOT NULL,
    [HttpStatus]      INT                NULL,
    [DurationMs]      INT                NULL,
    [ErrorCode]       VARCHAR(60)        NULL,
    [RequestId]       VARCHAR(100)       NULL,
    [OutboundJobId]   BIGINT             NULL,
    [CreatedAt]       DATETIME2          NOT NULL CONSTRAINT [DF_ApiCallLog_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_ApiCallLog] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [CK_ApiCallLog_Direction] CHECK ([Direction] IN ('Outbound', 'Inbound'))
);
CREATE INDEX [IX_ApiCallLog_CreatedAt] ON [integration].[ApiCallLog] ([CreatedAt]);
CREATE INDEX [IX_ApiCallLog_Shop] ON [integration].[ApiCallLog] ([ShopId], [CreatedAt] DESC);");
    }

    public override void Down()
    {
        Execute.Sql(@"IF OBJECT_ID(N'integration.ApiCallLog', N'U') IS NOT NULL DROP TABLE [integration].[ApiCallLog];");
        Execute.Sql(@"IF OBJECT_ID(N'integration.PlatformBlackouts', N'U') IS NOT NULL DROP TABLE [integration].[PlatformBlackouts];");
        Execute.Sql(@"IF OBJECT_ID(N'integration.SyncCursors', N'U') IS NOT NULL DROP TABLE [integration].[SyncCursors];");
        Execute.Sql(@"IF OBJECT_ID(N'integration.OutboxEvents', N'U') IS NOT NULL DROP TABLE [integration].[OutboxEvents];");
        Execute.Sql(@"IF OBJECT_ID(N'integration.OutboundJobs', N'U') IS NOT NULL DROP TABLE [integration].[OutboundJobs];");
        Execute.Sql(@"IF OBJECT_ID(N'integration.InboundMessages', N'U') IS NOT NULL DROP TABLE [integration].[InboundMessages];");
        Execute.Sql(@"IF OBJECT_ID(N'integration.ApiClients', N'U') IS NOT NULL DROP TABLE [integration].[ApiClients];");
        Execute.Sql(@"IF OBJECT_ID(N'integration.ShopCredentials', N'U') IS NOT NULL DROP TABLE [integration].[ShopCredentials];");
        Execute.Sql(@"IF OBJECT_ID(N'integration.PlatformApps', N'U') IS NOT NULL DROP TABLE [integration].[PlatformApps];");
    }
}
