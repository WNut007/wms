using System.Data;
using System.Text.Json;
using Dapper;
using FluentMigrator.Runner;
using FluentMigrator.Runner.Initialization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WMS.BLL.Services.Auth;
using WMS.BLL.Services.Email;
using WMS.BLL.Services.SuperAdmin;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Master;
using WMS.Domain.Entities.Security;

namespace WMS.Web.Services.SuperAdmin;

// Phase 27 — orchestrates the new-tenant provisioning chain. ~8 steps,
// each with rollback on failure of the next. Tries hard to leave the
// system in a consistent state: if migrations fail, the DB is dropped
// + the master.Tenants row deleted.
public sealed class TenantProvisioningService : ITenantProvisioningService
{
    private const string TenantTemplateKey = "TenantTemplate";

    private readonly IMasterConnectionFactory _masterFactory;
    private readonly ITenantModuleReader _moduleReader;
    private readonly IConfiguration _config;
    private readonly IAuthService _auth;
    private readonly ISystemAuditLogRepository _audit;
    private readonly IEmailService _email;
    private readonly EmailTemplateRenderer _templates;
    private readonly ILogger<TenantProvisioningService> _logger;

    public TenantProvisioningService(
        IMasterConnectionFactory masterFactory,
        IConfiguration config,
        IAuthService auth,
        ISystemAuditLogRepository audit,
        IEmailService email,
        EmailTemplateRenderer templates,
        ILogger<TenantProvisioningService> logger,
        ITenantModuleReader moduleReader)
    {
        _moduleReader = moduleReader;
        _masterFactory = masterFactory;
        _config = config;
        _auth = auth;
        _audit = audit;
        _email = email;
        _templates = templates;
        _logger = logger;
    }

    public async Task<TenantProvisioningResult> CreateTenantAsync(
        string code,
        string name,
        string adminEmail,
        string? adminFullName,
        Guid actorSuperAdminId,
        string? ipAddress,
        string? userAgent,
        CancellationToken ct = default,
        TenantModules? modules = null)
    {
        modules ??= TenantModules.All;
        if (!modules.Wms && !modules.Oms) throw new ArgumentException("Choose at least one module (OMS or WMS).", nameof(modules));
        ValidateCode(code);
        ValidateEmail(adminEmail);
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Name is required.", nameof(name));
        name = name.Trim();
        code = code.Trim().ToUpperInvariant();
        adminEmail = adminEmail.Trim().ToLowerInvariant();

        // Slug DB name: WMS_Tenant_<CODE> (uppercase, ASCII letters + digits only).
        var dbName = $"WMS_Tenant_{code}";

        await EnsureCodeAvailableAsync(code, dbName, ct);

        var tenantId = Guid.NewGuid();
        var tempPassword = TempPasswordGenerator.Generate();

        // Track which steps have been completed so we can selectively
        // roll back. Each step throws → catch + rollback in reverse.
        var step = "init";
        try
        {
            // Step 1 — insert master.Tenants row.
            step = "insert master.Tenants";
            await InsertTenantRowAsync(tenantId, code, name, dbName, actorSuperAdminId, modules, ct);

            // Step 2 — CREATE DATABASE.
            step = "CREATE DATABASE";
            await CreateDatabaseAsync(dbName, ct);

            // Step 3 — run Tenant migrations against the new DB.
            step = "apply tenant migrations";
            await ApplyTenantMigrationsAsync(dbName);

            // Step 4 — seed bootstrap ADMIN user + role + map.
            step = "seed bootstrap ADMIN";
            await SeedBootstrapAdminAsync(tenantId, dbName, adminEmail, adminFullName, tempPassword, ct);

            // Step 5 — audit.
            await _audit.AppendAsync(new SystemAuditLogEntry(
                Id: Guid.NewGuid(),
                EventType: SystemAuditEventTypes.TenantCreated,
                Severity: SystemAuditEventTypes.SeverityInfo,
                UserId: actorSuperAdminId,
                UserEmail: null,
                TenantId: tenantId,
                EntityType: SystemAuditEventTypes.EntityTenant,
                EntityId: tenantId,
                Details: JsonSerializer.Serialize(new { code, name, dbName, adminEmail }),
                IpAddress: ipAddress,
                Timestamp: DateTime.UtcNow), ct);

            _logger.LogInformation("Tenant '{Code}' ({TenantId}) provisioned by SuperAdmin {Actor}.",
                code, tenantId, actorSuperAdminId);

            // Step 6 — best-effort welcome email. Provisioning is already
            // committed at this point (DB created, ADMIN seeded, audit
            // appended). Email failure shouldn't undo any of that — the
            // operator can still display the temp password on the success
            // page and read it out manually if SMTP is down.
            await TrySendTenantCreatedEmailAsync(
                adminEmail, adminFullName, name, code, tempPassword, ct);

            return new TenantProvisioningResult(
                TenantId: tenantId,
                Code: code,
                Name: name,
                DatabaseName: dbName,
                AdminEmail: adminEmail,
                AdminTempPassword: tempPassword);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Tenant provisioning failed at step '{Step}' for code '{Code}'. Rolling back.",
                step, code);
            await SafeRollbackAsync(tenantId, dbName, completedThrough: step, ct);
            throw new InvalidOperationException(
                $"Tenant provisioning failed at step '{step}': {ex.Message}", ex);
        }
    }

    public async Task SuspendAsync(Guid tenantId, string reason, Guid actorSuperAdminId,
        string? ipAddress, string? userAgent, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length < 3)
            throw new ArgumentException("Suspension reason is required (3+ chars).", nameof(reason));

        await UpdateTenantStatusAsync(tenantId, fromStatus: "Active", toStatus: "Suspended", actorSuperAdminId, ct);

        await _audit.AppendAsync(new SystemAuditLogEntry(
            Id: Guid.NewGuid(),
            EventType: SystemAuditEventTypes.TenantSuspended,
            Severity: SystemAuditEventTypes.SeverityWarning,
            UserId: actorSuperAdminId, UserEmail: null,
            TenantId: tenantId, EntityType: SystemAuditEventTypes.EntityTenant, EntityId: tenantId,
            Details: JsonSerializer.Serialize(new { reason }),
            IpAddress: ipAddress, Timestamp: DateTime.UtcNow), ct);
    }

    public async Task SetModulesAsync(Guid tenantId, TenantModules modules, Guid actorSuperAdminId,
        string? ipAddress, string? userAgent, CancellationToken ct = default)
    {
        if (!modules.Wms && !modules.Oms)
            throw new ArgumentException("Choose at least one module (OMS or WMS).", nameof(modules));

        using (var conn = _masterFactory.CreateConnection())
        {
            var before = await conn.QuerySingleOrDefaultAsync<(bool Wms, bool Oms, bool Billing)?>(new CommandDefinition(
                "SELECT ModuleWms, ModuleOms, ModuleBilling FROM [master].[Tenants] WHERE Id = @tenantId",
                new { tenantId }, cancellationToken: ct))
                ?? throw new InvalidOperationException("Tenant not found.");
            if (before.Wms == modules.Wms && before.Oms == modules.Oms && before.Billing == modules.Billing) return;

            await conn.ExecuteAsync(new CommandDefinition(
                @"UPDATE [master].[Tenants] SET ModuleWms = @wms, ModuleOms = @oms, ModuleBilling = @billing, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @actorSuperAdminId
                  WHERE Id = @tenantId",
                new { tenantId, wms = modules.Wms, oms = modules.Oms, billing = modules.Billing, actorSuperAdminId }, cancellationToken: ct));

            await _audit.AppendAsync(new SystemAuditLogEntry(
                Id: Guid.NewGuid(),
                EventType: SystemAuditEventTypes.TenantModulesChanged,
                Severity: SystemAuditEventTypes.SeverityInfo,
                UserId: actorSuperAdminId, UserEmail: null,
                TenantId: tenantId, EntityType: SystemAuditEventTypes.EntityTenant, EntityId: tenantId,
                Details: JsonSerializer.Serialize(new { from = new { wms = before.Wms, oms = before.Oms, billing = before.Billing }, to = new { wms = modules.Wms, oms = modules.Oms, billing = modules.Billing } }),
                IpAddress: ipAddress, Timestamp: DateTime.UtcNow), ct);
        }
        _moduleReader.Invalidate(tenantId);
    }

    public async Task ReactivateAsync(Guid tenantId, Guid actorSuperAdminId,
        string? ipAddress, string? userAgent, CancellationToken ct = default)
    {
        await UpdateTenantStatusAsync(tenantId, fromStatus: "Suspended", toStatus: "Active", actorSuperAdminId, ct);

        await _audit.AppendAsync(new SystemAuditLogEntry(
            Id: Guid.NewGuid(),
            EventType: SystemAuditEventTypes.TenantReactivated,
            Severity: SystemAuditEventTypes.SeverityInfo,
            UserId: actorSuperAdminId, UserEmail: null,
            TenantId: tenantId, EntityType: SystemAuditEventTypes.EntityTenant, EntityId: tenantId,
            Details: null,
            IpAddress: ipAddress, Timestamp: DateTime.UtcNow), ct);
    }

    public async Task<string> ResetTenantAdminPasswordAsync(
        Guid tenantId, Guid actorSuperAdminId,
        string? ipAddress, string? userAgent, CancellationToken ct = default)
    {
        // Resolve tenant DB name + canonical admin email from master.
        // master.UserTenantMap is the authoritative source for "who is
        // this tenant's primary admin" — IsDefault=1 marks the bootstrap
        // admin set up by SuperAdmin onboarding (Phase 27). This avoids
        // the P0 #1 / #5 bug where a leaked dev-seed admin (from
        // Migration_041 pre-gate) was treated as "first ADMIN".
        using var masterConn = _masterFactory.CreateConnection();
        var tenantInfo = await masterConn.QuerySingleOrDefaultAsync<(string DatabaseName, string? AdminEmail)?>(
            new CommandDefinition(@"
SELECT
    t.DatabaseName,
    (SELECT TOP 1 m.UserEmail
       FROM [master].[UserTenantMap] m
       WHERE m.TenantId = t.Id AND m.IsDefault = 1
       ORDER BY m.CreatedAt ASC) AS AdminEmail
FROM [master].[Tenants] t
WHERE t.Id = @tenantId",
                new { tenantId }, cancellationToken: ct));

        if (tenantInfo is null)
            throw new InvalidOperationException($"Tenant '{tenantId}' not found.");

        var (dbName, adminEmail) = (tenantInfo.Value.DatabaseName, tenantInfo.Value.AdminEmail);
        if (string.IsNullOrEmpty(adminEmail))
            throw new InvalidOperationException(
                $"Tenant '{tenantId}' has no IsDefault=1 admin in master.UserTenantMap — " +
                "cannot determine target admin for reset.");

        var tempPassword = TempPasswordGenerator.Generate();
        var newHash = _auth.HashPassword(tempPassword);

        // Update by email (deterministic). OUTPUT clause captures the
        // user's FullName for the reset email; Email is already known.
        string? adminFullName = null;
        var tenantConn = BuildTenantConnection(dbName);
        using (var conn = new SqlConnection(tenantConn))
        {
            await conn.OpenAsync(ct);
            var row = await conn.QuerySingleOrDefaultAsync<(string? FullName, int Dummy)?>(
                new CommandDefinition(@"
UPDATE u
SET PasswordHash = @newHash,
    MustChangePassword = 1,
    FailedLoginAttempts = 0,
    LockedUntil = NULL,
    UpdatedAt = SYSUTCDATETIME(),
    UpdatedBy = NULL
OUTPUT inserted.FullName, 1 AS Dummy
FROM security.Users u
WHERE u.Email = @adminEmail AND u.IsActive = 1;",
                new { newHash, adminEmail }, cancellationToken: ct));

            if (row is null)
                throw new InvalidOperationException(
                    $"Tenant '{tenantId}' admin '{adminEmail}' not found (or inactive) in '{dbName}'.");

            adminFullName = row.Value.FullName;
        }

        await _audit.AppendAsync(new SystemAuditLogEntry(
            Id: Guid.NewGuid(),
            EventType: SystemAuditEventTypes.TenantAdminPasswordReset,
            Severity: SystemAuditEventTypes.SeverityWarning,
            UserId: actorSuperAdminId, UserEmail: adminEmail,
            TenantId: tenantId, EntityType: SystemAuditEventTypes.EntityTenant, EntityId: tenantId,
            Details: null,
            IpAddress: ipAddress, Timestamp: DateTime.UtcNow), ct);

        // Best-effort reset email. Reset is committed by this point — if
        // SMTP fails, operator can still read the temp password off the
        // confirmation page.
        await TrySendPasswordResetEmailAsync(adminEmail, adminFullName, tempPassword, ct);

        return tempPassword;
    }

    private async Task TrySendTenantCreatedEmailAsync(
        string adminEmail, string? adminFullName, string tenantName, string tenantCode,
        string tempPassword, CancellationToken ct)
    {
        try
        {
            var loginUrl = _config["Email:LoginUrl"] ?? "/Auth/Login";
            var nowUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");
            var rendered = _templates.Render(EmailTemplateType.TenantCreated,
                new Dictionary<string, string>
                {
                    ["UserName"] = adminFullName ?? adminEmail,
                    ["UserEmail"] = adminEmail,
                    ["TenantName"] = tenantName,
                    ["TenantCode"] = tenantCode,
                    ["TempPassword"] = tempPassword,
                    ["LoginUrl"] = loginUrl,
                    ["KickoffDate"] = "your scheduled kickoff",
                    ["IssuedAtUtc"] = nowUtc,
                });

            await _email.SendAsync(new EmailMessage
            {
                To = new[] { adminEmail },
                Subject = $"Your WMS workspace '{tenantName}' is ready",
                HtmlBody = rendered.HtmlBody,
                TextBody = rendered.TextBody,
                CorrelationId = $"tenant-created:{tenantCode}",
            }, ct);
        }
        catch (Exception ex)
        {
            // Swallow — provisioning already succeeded. Operator has the
            // temp password on the success page either way.
            _logger.LogWarning(ex,
                "TenantCreated email to {AdminEmail} for tenant '{TenantCode}' failed; provisioning succeeded.",
                adminEmail, tenantCode);
        }
    }

    private async Task TrySendPasswordResetEmailAsync(
        string adminEmail, string? adminFullName, string tempPassword, CancellationToken ct)
    {
        try
        {
            var loginUrl = _config["Email:LoginUrl"] ?? "/Auth/Login";
            var nowUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");
            var rendered = _templates.Render(EmailTemplateType.PasswordReset,
                new Dictionary<string, string>
                {
                    ["UserName"] = adminFullName ?? adminEmail,
                    ["TempPassword"] = tempPassword,
                    ["LoginUrl"] = loginUrl,
                    ["IssuedAtUtc"] = nowUtc,
                    ["ActorName"] = "your administrator",
                });

            await _email.SendAsync(new EmailMessage
            {
                To = new[] { adminEmail },
                Subject = "Your WMS password has been reset",
                HtmlBody = rendered.HtmlBody,
                TextBody = rendered.TextBody,
                CorrelationId = $"pw-reset:{adminEmail}",
            }, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "PasswordReset email to {AdminEmail} failed; reset itself succeeded.",
                adminEmail);
        }
    }

    // ── Internals ──────────────────────────────────────────────────────

    private static void ValidateCode(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
            throw new ArgumentException("Code is required.", nameof(code));
        if (code.Length is < 2 or > 20)
            throw new ArgumentException("Code must be 2-20 characters.", nameof(code));
        foreach (var c in code)
        {
            if (!char.IsLetterOrDigit(c))
                throw new ArgumentException(
                    "Code must be alphanumeric only (no spaces, hyphens, etc.). Used in DB name.",
                    nameof(code));
        }
    }

    private static void ValidateEmail(string email)
    {
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@') || email.Length > 100)
            throw new ArgumentException("Valid admin email required.", nameof(email));
    }

    private async Task EnsureCodeAvailableAsync(string code, string dbName, CancellationToken ct)
    {
        using var conn = _masterFactory.CreateConnection();
        var existingByCode = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM [master].[Tenants] WHERE Code = @code",
            new { code }, cancellationToken: ct));
        if (existingByCode > 0)
            throw new InvalidOperationException($"Tenant code '{code}' already exists.");

        // Also verify the DB name isn't already in use at the SQL Server
        // instance level — sys.databases catches name collisions before
        // CREATE DATABASE fails noisily.
        var dbExists = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM sys.databases WHERE name = @dbName",
            new { dbName }, cancellationToken: ct));
        if (dbExists > 0)
            throw new InvalidOperationException(
                $"Database '{dbName}' already exists on the SQL Server instance. " +
                "Pick a different tenant code or drop the stray DB first.");
    }

    private async Task InsertTenantRowAsync(
        Guid tenantId, string code, string name, string dbName,
        Guid actorSuperAdminId, TenantModules modules, CancellationToken ct)
    {
        using var conn = _masterFactory.CreateConnection();
        await conn.ExecuteAsync(new CommandDefinition(@"
INSERT INTO [master].[Tenants]
    (Id, Code, Name, DatabaseName, Status, ModuleWms, ModuleOms, ModuleBilling, CreatedAt, CreatedBy)
VALUES
    (@tenantId, @code, @name, @dbName, 'Active', @wms, @oms, @billing, SYSUTCDATETIME(), @actorSuperAdminId);",
            new { tenantId, code, name, dbName, actorSuperAdminId, wms = modules.Wms, oms = modules.Oms, billing = modules.Billing }, cancellationToken: ct));
    }

    private async Task CreateDatabaseAsync(string dbName, CancellationToken ct)
    {
        // CREATE DATABASE can't run inside a transaction; uses the master
        // DB connection. Bracket-escape the DB name to prevent injection
        // — Validate guarantees alphanumeric only, but defense in depth.
        if (dbName.Any(c => c == '[' || c == ']'))
            throw new InvalidOperationException($"Invalid DB name (contains brackets): {dbName}");

        using var conn = _masterFactory.CreateConnection();
        await conn.ExecuteAsync(new CommandDefinition(
            $"CREATE DATABASE [{dbName}];",
            commandTimeout: 60,
            cancellationToken: ct));
    }

    private Task ApplyTenantMigrationsAsync(string dbName)
    {
        // Build an isolated DI scope with FluentMigrator pointed at the
        // new tenant DB. Tag='Tenant' so only Tenant-tagged migrations
        // run (Master-tagged stay in master.* DB).
        var tenantConn = BuildTenantConnection(dbName);

        var services = new ServiceCollection()
            .AddLogging(lb => lb.AddConsole().SetMinimumLevel(LogLevel.Warning))
            .AddFluentMigratorCore()
            .ConfigureRunner(rb => rb
                .AddSqlServer()
                .WithGlobalConnectionString(tenantConn)
                // Reference the WMS.Migrate assembly explicitly — migrations
                // live there.
                .ScanIn(typeof(WMS.Migrate.Migrations.Tenant.Migration_20260504_034_CreateUsersTable).Assembly)
                .For.Migrations())
            .Configure<RunnerOptions>(opts =>
            {
                opts.Tags = new[] { "Tenant" };
            })
            .BuildServiceProvider(validateScopes: false);

        using var scope = services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IMigrationRunner>().MigrateUp();
        return Task.CompletedTask;
    }

    private async Task SeedBootstrapAdminAsync(
        Guid tenantId,
        string dbName,
        string adminEmail,
        string? adminFullName,
        string tempPassword,
        CancellationToken ct)
    {
        var tenantConn = BuildTenantConnection(dbName);
        using var conn = new SqlConnection(tenantConn);
        await conn.OpenAsync(ct);

        var userId = Guid.NewGuid();
        var passwordHash = _auth.HashPassword(tempPassword);

        // Insert User with MustChangePassword=true so first login forces
        // a rotation. ApprovalLimit null — caller can adjust later.
        await conn.ExecuteAsync(new CommandDefinition(@"
INSERT INTO security.Users
    (Id, Email, PasswordHash, FullName, IsActive,
     FailedLoginAttempts, MustChangePassword, CreatedAt)
VALUES
    (@userId, @email, @passwordHash, @fullName, 1,
     0, 1, SYSUTCDATETIME());",
            new { userId, email = adminEmail, passwordHash, fullName = adminFullName },
            cancellationToken: ct));

        // Grant ADMIN role (seeded by Migration_040 in every tenant DB).
        await conn.ExecuteAsync(new CommandDefinition(@"
INSERT INTO security.UserRoles
    (Id, UserId, RoleId, AssignedBy, CreatedAt)
SELECT NEWID(), @userId, r.Id, @userId, SYSUTCDATETIME()
FROM security.Roles r
WHERE r.Code = 'ADMIN';",
            new { userId },
            cancellationToken: ct));

        // Map the admin email to this tenant in master.UserTenantMap
        // (IsDefault=1 so 3-step login resolves it as their primary
        // tenant). Master DB write.
        using var masterConn = _masterFactory.CreateConnection();
        await masterConn.ExecuteAsync(new CommandDefinition(@"
IF NOT EXISTS (
    SELECT 1 FROM [master].[UserTenantMap]
    WHERE UserEmail = @email AND TenantId = @tenantId)
INSERT INTO [master].[UserTenantMap]
    (Id, UserEmail, TenantId, IsDefault, CreatedAt)
VALUES (NEWID(), @email, @tenantId, 1, SYSUTCDATETIME());",
            new { email = adminEmail, tenantId },
            cancellationToken: ct));
    }

    private async Task UpdateTenantStatusAsync(
        Guid tenantId, string fromStatus, string toStatus,
        Guid actorSuperAdminId, CancellationToken ct)
    {
        using var conn = _masterFactory.CreateConnection();
        var rowsAffected = await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE [master].[Tenants]
SET Status = @toStatus,
    UpdatedAt = SYSUTCDATETIME(),
    UpdatedBy = @actorSuperAdminId
WHERE Id = @tenantId AND Status = @fromStatus;",
            new { tenantId, fromStatus, toStatus, actorSuperAdminId },
            cancellationToken: ct));

        if (rowsAffected == 0)
            throw new InvalidOperationException(
                $"Tenant '{tenantId}' could not transition {fromStatus} → {toStatus} " +
                "(either not found or already at target state).");
    }

    private async Task SafeRollbackAsync(
        Guid tenantId, string dbName, string completedThrough, CancellationToken ct)
    {
        // Roll back in reverse order. Each cleanup wrapped in try so
        // partial-failure of one rollback step doesn't mask the original
        // exception.
        try
        {
            using var conn = _masterFactory.CreateConnection();
            // Drop DB if it was created (steps 2+).
            await conn.ExecuteAsync(new CommandDefinition(
                $"IF DB_ID(@dbName) IS NOT NULL " +
                $"BEGIN " +
                $"  ALTER DATABASE [{dbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; " +
                $"  DROP DATABASE [{dbName}]; " +
                $"END",
                new { dbName },
                commandTimeout: 60,
                cancellationToken: ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Rollback step 'drop DB {DbName}' failed.", dbName);
        }

        try
        {
            using var conn = _masterFactory.CreateConnection();
            await conn.ExecuteAsync(new CommandDefinition(
                "DELETE FROM [master].[Tenants] WHERE Id = @tenantId",
                new { tenantId },
                cancellationToken: ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Rollback step 'delete master.Tenants row {TenantId}' failed.", tenantId);
        }
    }

    private string BuildTenantConnection(string dbName)
    {
        var template = _config.GetConnectionString(TenantTemplateKey)
            ?? throw new InvalidOperationException("ConnectionStrings:TenantTemplate not configured.");

        if (template.Contains("{0}", StringComparison.Ordinal))
            return string.Format(template, dbName);
        if (template.Contains("WMS_TenantTemplate", StringComparison.OrdinalIgnoreCase))
            return template.Replace("WMS_TenantTemplate", dbName, StringComparison.OrdinalIgnoreCase);

        var b = new SqlConnectionStringBuilder(template) { InitialCatalog = dbName };
        return b.ConnectionString;
    }
}
