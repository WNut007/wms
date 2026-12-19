using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS module (docs/oms/OMS_Schema_v1.2.sql). Section 12: AI chat core (5 tables).
// Raw T-SQL on purpose: the script is the reviewed source of truth (CHECKs, filtered and
// INCLUDE indexes, named constraints) and FluentMigrator has no fluent form for most of it.
[Migration(20261210016L)]
[Tags("Tenant")]
public class Migration_20261210_016_CreateAiChatTables : MigrationBase
{
    public override void Up()
    {
        Execute.Sql(@"-- ai.Assistants
--   A configured assistant (e.g. operations helper, portal helper). Prompt text lives in code/config and is versioned here.
CREATE TABLE [ai].[Assistants] (
    [Id]                UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_Assistants_Id] DEFAULT (NEWID()),
    [AssistantKey]      VARCHAR(40)        NOT NULL,
    [Name]              NVARCHAR(100)      NOT NULL,
    [ModelName]         VARCHAR(60)        NOT NULL,
    [PromptVersion]     VARCHAR(20)        NOT NULL,
    [AllowedToolsCsv]   VARCHAR(1000)      NULL,
    [Audience]          VARCHAR(10)        NOT NULL CONSTRAINT [DF_Assistants_Audience] DEFAULT ('Operator'),
    [IsActive]          BIT                NOT NULL CONSTRAINT [DF_Assistants_IsActive] DEFAULT (1),
    [CreatedAt]         DATETIME2          NOT NULL CONSTRAINT [DF_Assistants_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]         DATETIME2          NULL,
    [CreatedBy]         UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]         UNIQUEIDENTIFIER   NULL,
    [Version]           INT                NOT NULL CONSTRAINT [DF_Assistants_Version] DEFAULT (0),
    CONSTRAINT [PK_Assistants] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [UQ_Assistants_AssistantKey] UNIQUE ([AssistantKey]),
    CONSTRAINT [FK_Assistants_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_Assistants_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_Assistants_Audience] CHECK ([Audience] IN ('Operator', 'Portal', 'Both'))
);");

        Execute.Sql(@"-- ai.Conversations
--   One chat thread of one user. Optional context = the record the user was looking at when asking.
CREATE TABLE [ai].[Conversations] (
    [Id]                  UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_Conversations_Id] DEFAULT (NEWID()),
    [AssistantId]         UNIQUEIDENTIFIER   NOT NULL,
    [UserId]              UNIQUEIDENTIFIER   NOT NULL,
    [OwnerId]             UNIQUEIDENTIFIER   NULL,  -- set for portal users: hard scope for every tool call
    [Title]               NVARCHAR(200)      NULL,
    [ContextEntityType]   VARCHAR(40)        NULL,
    [ContextEntityId]     UNIQUEIDENTIFIER   NULL,
    [Status]              VARCHAR(10)        NOT NULL CONSTRAINT [DF_Conversations_Status] DEFAULT ('Open'),
    [LastMessageAt]       DATETIME2          NULL,
    [CreatedAt]           DATETIME2          NOT NULL CONSTRAINT [DF_Conversations_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    [UpdatedAt]           DATETIME2          NULL,
    [CreatedBy]           UNIQUEIDENTIFIER   NULL,
    [UpdatedBy]           UNIQUEIDENTIFIER   NULL,
    [Version]             INT                NOT NULL CONSTRAINT [DF_Conversations_Version] DEFAULT (0),
    CONSTRAINT [PK_Conversations] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_Conversations_Assistant] FOREIGN KEY ([AssistantId]) REFERENCES [ai].[Assistants] ([Id]),
    CONSTRAINT [FK_Conversations_User] FOREIGN KEY ([UserId]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_Conversations_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [master].[Owners] ([Id]),
    CONSTRAINT [FK_Conversations_CreatedBy] FOREIGN KEY ([CreatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [FK_Conversations_UpdatedBy] FOREIGN KEY ([UpdatedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_Conversations_Status] CHECK ([Status] IN ('Open', 'Archived'))
);
CREATE INDEX [IX_Conversations_User] ON [ai].[Conversations] ([UserId], [LastMessageAt] DESC);");

        Execute.Sql(@"-- ai.Messages
--   Messages in order. Content may be purged by retention without losing the audit of tool calls.
CREATE TABLE [ai].[Messages] (
    [Id]               BIGINT             IDENTITY(1,1) NOT NULL,
    [ConversationId]   UNIQUEIDENTIFIER   NOT NULL,
    [Role]             VARCHAR(10)        NOT NULL,
    [Content]          NVARCHAR(MAX)      NULL,
    [TokensIn]         INT                NULL,
    [TokensOut]        INT                NULL,
    [CreatedAt]        DATETIME2          NOT NULL CONSTRAINT [DF_Messages_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_Messages] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_Messages_Conversation] FOREIGN KEY ([ConversationId]) REFERENCES [ai].[Conversations] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [CK_Messages_Role] CHECK ([Role] IN ('User', 'Assistant', 'Tool', 'System'))
);
CREATE INDEX [IX_Messages_Conversation] ON [ai].[Messages] ([ConversationId], [Id]);");

        Execute.Sql(@"-- ai.ToolCalls
--   Every tool the assistant asked to run: arguments, result, who confirmed. Read tools run directly; write tools wait for confirmation.
CREATE TABLE [ai].[ToolCalls] (
    [Id]              BIGINT             IDENTITY(1,1) NOT NULL,
    [MessageId]       BIGINT             NOT NULL,
    [ToolName]        VARCHAR(80)        NOT NULL,
    [ArgumentsJson]   NVARCHAR(MAX)      NULL,
    [IsWrite]         BIT                NOT NULL CONSTRAINT [DF_ToolCalls_IsWrite] DEFAULT (0),
    [Status]          VARCHAR(12)        NOT NULL CONSTRAINT [DF_ToolCalls_Status] DEFAULT ('Proposed'),
    [ConfirmedBy]     UNIQUEIDENTIFIER   NULL,
    [ConfirmedAt]     DATETIME2          NULL,
    [ResultSummary]   NVARCHAR(1000)     NULL,
    [EntityType]      VARCHAR(40)        NULL,
    [EntityId]        UNIQUEIDENTIFIER   NULL,
    [DurationMs]      INT                NULL,
    [CreatedAt]       DATETIME2          NOT NULL CONSTRAINT [DF_ToolCalls_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_ToolCalls] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_ToolCalls_Message] FOREIGN KEY ([MessageId]) REFERENCES [ai].[Messages] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_ToolCalls_ConfirmedBy] FOREIGN KEY ([ConfirmedBy]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_ToolCalls_Status] CHECK ([Status] IN ('Proposed', 'Confirmed', 'Executed', 'Rejected', 'Failed'))
);
CREATE INDEX [IX_ToolCalls_Message] ON [ai].[ToolCalls] ([MessageId]);
CREATE INDEX [IX_ToolCalls_Entity] ON [ai].[ToolCalls] ([EntityType], [EntityId]);");

        Execute.Sql(@"-- ai.MessageFeedback
--   Thumbs up/down on an answer, for improving prompts and tools.
CREATE TABLE [ai].[MessageFeedback] (
    [Id]          UNIQUEIDENTIFIER   NOT NULL CONSTRAINT [DF_MessageFeedback_Id] DEFAULT (NEWID()),
    [MessageId]   BIGINT             NOT NULL,
    [UserId]      UNIQUEIDENTIFIER   NOT NULL,
    [Rating]      VARCHAR(5)         NOT NULL,
    [Note]        NVARCHAR(500)      NULL,
    [CreatedAt]   DATETIME2          NOT NULL CONSTRAINT [DF_MessageFeedback_CreatedAt] DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT [PK_MessageFeedback] PRIMARY KEY CLUSTERED ([Id]),
    CONSTRAINT [FK_MessageFeedback_Message] FOREIGN KEY ([MessageId]) REFERENCES [ai].[Messages] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_MessageFeedback_User] FOREIGN KEY ([UserId]) REFERENCES [security].[Users] ([Id]),
    CONSTRAINT [CK_MessageFeedback_Rating] CHECK ([Rating] IN ('Up', 'Down'))
);
CREATE UNIQUE INDEX [UX_MessageFeedback_Message_User] ON [ai].[MessageFeedback] ([MessageId], [UserId]);");
    }

    public override void Down()
    {
        Execute.Sql(@"IF OBJECT_ID(N'ai.MessageFeedback', N'U') IS NOT NULL DROP TABLE [ai].[MessageFeedback];");
        Execute.Sql(@"IF OBJECT_ID(N'ai.ToolCalls', N'U') IS NOT NULL DROP TABLE [ai].[ToolCalls];");
        Execute.Sql(@"IF OBJECT_ID(N'ai.Messages', N'U') IS NOT NULL DROP TABLE [ai].[Messages];");
        Execute.Sql(@"IF OBJECT_ID(N'ai.Conversations', N'U') IS NOT NULL DROP TABLE [ai].[Conversations];");
        Execute.Sql(@"IF OBJECT_ID(N'ai.Assistants', N'U') IS NOT NULL DROP TABLE [ai].[Assistants];");
    }
}
