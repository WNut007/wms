using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;
using WMS.BLL.Services.Auth;
using WMS.BLL.Services.Security;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Security;
using WMS.Domain.Entities.Security;

namespace WMS.Web.Services.Auth;

public sealed record WorkspaceInfo(Guid TenantId, string Code, string Name);

public sealed record BadgeStartResult(bool Ok, string? Error, WorkspaceInfo? Workspace, BadgeUserRow? User)
{
    public static BadgeStartResult Fail(string error) => new(false, error, null, null);
}

public sealed record BadgePinResult(bool Ok, string? Error, BadgeUserRow? User, int? AttemptsLeft = null, DateTime? LockedUntil = null)
{
    public static BadgePinResult Fail(string error, int? attemptsLeft = null, DateTime? lockedUntil = null) =>
        new(false, error, null, attemptsLeft, lockedUntil);
}

// Shared-login helpers for the workspace code, employee-code login and the badge + PIN flow.
// Badge flow: StartAsync (badge → user, no session yet) then VerifyPinAsync (PIN → session).
// Lockout reuses security.Users FailedLoginAttempts / LockedUntil and AuthService's threshold, so
// wrong PINs and wrong passwords count toward the same 5-strike, 30-minute lock.
public sealed class BadgeLoginService
{
    public const int PinMinLength = 4;
    public const int PinMaxLength = 6;
    private static readonly Regex PinPattern = new(@"^\d{4,6}$", RegexOptions.Compiled);

    private readonly IMasterConnectionFactory _master;
    private readonly IUserBadgeRepositoryFactory _badgeRepos;
    private readonly IUserRepositoryFactory _userRepos;
    private readonly IAuditLogRepositoryFactory _auditRepos;
    private readonly ILoginRateLimiter _rateLimiter;
    private readonly IAuthService _auth;
    private readonly ILogger<BadgeLoginService> _logger;

    public BadgeLoginService(IMasterConnectionFactory master, IUserBadgeRepositoryFactory badgeRepos,
        IUserRepositoryFactory userRepos, IAuditLogRepositoryFactory auditRepos, ILoginRateLimiter rateLimiter,
        IAuthService auth, ILogger<BadgeLoginService> logger)
    {
        _master = master;
        _badgeRepos = badgeRepos;
        _userRepos = userRepos;
        _auditRepos = auditRepos;
        _rateLimiter = rateLimiter;
        _auth = auth;
        _logger = logger;
    }

    public static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public async Task<WorkspaceInfo?> FindWorkspaceAsync(string? code, CancellationToken ct = default)
    {
        code = Clean(code);
        if (code is null) return null;
        using var conn = _master.CreateConnection();
        return await conn.QuerySingleOrDefaultAsync<WorkspaceInfo?>(new CommandDefinition(
            "SELECT Id AS TenantId, Code, Name FROM master.Tenants WHERE Code = @code AND Status = 'Active'",
            new { code }, cancellationToken: ct));
    }

    // Employee code typed in the login form → the email AuthService authenticates with.
    // Null when unknown or the tenant DB hasn't run migration _035 yet.
    public async Task<string?> EmailForEmployeeCodeAsync(Guid tenantId, string employeeCode, CancellationToken ct = default)
    {
        try
        {
            var row = await _badgeRepos.For(tenantId).GetByEmployeeCodeAsync(employeeCode.Trim(), ct);
            return row?.Email;
        }
        catch (SqlException ex) when (ex.Number == 207) // invalid column: migration _035 not applied
        {
            _logger.LogWarning("Employee-code login used on tenant {TenantId} before migration _035", tenantId);
            return null;
        }
    }

    public async Task<BadgeStartResult> StartAsync(string? workspace, string? badge, string? ip, CancellationToken ct = default)
    {
        if (!_rateLimiter.TryRegisterAttempt(ip))
            return BadgeStartResult.Fail("rate_limited");
        var ws = await FindWorkspaceAsync(workspace, ct);
        if (ws is null) return BadgeStartResult.Fail("workspace");
        badge = Clean(badge);
        if (badge is null) return BadgeStartResult.Fail("badge");

        BadgeUserRow? user;
        try
        {
            var repo = _badgeRepos.For(ws.TenantId);
            // The badge may carry the badge code (RFID UID / printed code) or simply the employee code.
            user = await repo.GetByBadgeAsync(badge, ct) ?? await repo.GetByEmployeeCodeAsync(badge, ct);
        }
        catch (SqlException ex) when (ex.Number == 207)
        {
            _logger.LogWarning("Badge login used on tenant {Tenant} before migration _035", ws.Code);
            return BadgeStartResult.Fail("badge");
        }

        if (user is null || !user.IsActive) return BadgeStartResult.Fail("badge");
        if (user.PinHash is null) return BadgeStartResult.Fail("no_pin");
        if (user.LockedUntil is { } lu && lu > DateTime.UtcNow)
            return new BadgeStartResult(false, "locked", ws, user);
        return new BadgeStartResult(true, null, ws, user);
    }

    public async Task<BadgePinResult> VerifyPinAsync(Guid tenantId, Guid userId, string? pin, string? ip, string? ua,
        CancellationToken ct = default)
    {
        if (!_rateLimiter.TryRegisterAttempt(ip)) return BadgePinResult.Fail("rate_limited");
        var repo = _badgeRepos.For(tenantId);
        var user = await repo.GetByIdAsync(userId, ct);
        if (user is null || !user.IsActive || user.PinHash is null) return BadgePinResult.Fail("expired");
        if (user.LockedUntil is { } lu && lu > DateTime.UtcNow) return BadgePinResult.Fail("locked", 0, lu);

        var users = _userRepos.For(tenantId);
        if (pin is null || !PinPattern.IsMatch(pin) || !BCrypt.Net.BCrypt.Verify(pin, user.PinHash))
        {
            await users.IncrementFailedLoginAsync(userId, ct);
            var failed = user.FailedLoginAttempts + 1;
            DateTime? lockedUntil = null;
            if (failed >= AuthService.LockoutThreshold)
            {
                lockedUntil = DateTime.UtcNow + AuthService.LockoutDuration;
                await users.SetLockedUntilAsync(userId, lockedUntil.Value, ct);
                await AuditAsync(tenantId, userId, AuditEventTypes.AccountLockout, ip, ua,
                    new { lockedUntil, failedAttempts = failed, method = "BadgePin" }, ct);
            }
            await AuditAsync(tenantId, userId, AuditEventTypes.LoginFailure, ip, ua,
                new { reason = "InvalidPin", failedAttempts = failed, method = "BadgePin" }, ct);
            return lockedUntil is not null
                ? BadgePinResult.Fail("locked", 0, lockedUntil)
                : BadgePinResult.Fail("pin", Math.Max(0, AuthService.LockoutThreshold - failed));
        }

        await users.UpdateLastLoginAsync(userId, DateTime.UtcNow, ct);
        _rateLimiter.Clear(ip);
        await AuditAsync(tenantId, userId, AuditEventTypes.LoginSuccess, ip, ua, new { method = "BadgePin" }, ct);
        return new BadgePinResult(true, null, user);
    }

    // ── Admin (Users → Detail) ───────────────────────────────────────────
    public async Task<UserBadgeInfo?> GetInfoAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
    {
        try { return await _badgeRepos.For(tenantId).GetInfoAsync(userId, ct); }
        catch (SqlException ex) when (ex.Number == 207) { return null; }
    }

    public async Task SetCodesAsync(Guid tenantId, Guid userId, string? employeeCode, string? badgeCode, Guid? actorId,
        string? ip, string? ua, CancellationToken ct = default)
    {
        employeeCode = Clean(employeeCode);
        badgeCode = Clean(badgeCode);
        if (employeeCode is { Length: > 50 }) throw new ArgumentException("รหัสพนักงานยาวได้ไม่เกิน 50 ตัวอักษร");
        if (badgeCode is { Length: > 100 }) throw new ArgumentException("รหัสบัตรยาวได้ไม่เกิน 100 ตัวอักษร");
        if (employeeCode is not null && employeeCode.Contains('@')) throw new ArgumentException("รหัสพนักงานต้องไม่มีเครื่องหมาย @");
        var repo = _badgeRepos.For(tenantId);
        if (employeeCode is not null && await repo.EmployeeCodeTakenAsync(employeeCode, userId, ct))
            throw new ArgumentException($"รหัสพนักงาน {employeeCode} มีผู้ใช้อื่นใช้อยู่แล้ว");
        if (badgeCode is not null && await repo.BadgeCodeTakenAsync(badgeCode, userId, ct))
            throw new ArgumentException("รหัสบัตรนี้ผูกกับผู้ใช้อื่นอยู่แล้ว");
        await repo.SetCodesAsync(userId, employeeCode, badgeCode, actorId, ct);
        await AuditAsync(tenantId, actorId, AuditEventTypes.BadgeCodesChangedAdmin, ip, ua,
            new { targetUserId = userId, employeeCode, badgeSet = badgeCode is not null }, ct, entityId: userId);
    }

    public async Task SetPinAsync(Guid tenantId, Guid userId, string? pin, Guid? actorId, string? ip, string? ua,
        CancellationToken ct = default)
    {
        string? hash = null;
        if (!string.IsNullOrEmpty(pin))
        {
            if (!PinPattern.IsMatch(pin)) throw new ArgumentException("PIN ต้องเป็นตัวเลข 4–6 หลัก");
            if (pin.Distinct().Count() == 1 || "0123456789".Contains(pin) || "9876543210".Contains(pin))
                throw new ArgumentException("PIN เดาง่ายเกินไป (เลขซ้ำหรือเรียงกัน) กรุณาตั้งใหม่");
            hash = _auth.HashPassword(pin);
        }
        await _badgeRepos.For(tenantId).SetPinHashAsync(userId, hash, actorId, ct);
        await AuditAsync(tenantId, actorId, AuditEventTypes.PinSetAdmin, ip, ua,
            new { targetUserId = userId, cleared = hash is null }, ct, entityId: userId);
    }

    private async Task AuditAsync(Guid tenantId, Guid? userId, string eventType, string? ip, string? ua, object details,
        CancellationToken ct, Guid? entityId = null)
    {
        try
        {
            await _auditRepos.For(tenantId).AppendAsync(new AuditLogEntry
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                EventType = eventType,
                EntityType = AuditEventTypes.EntityUser,
                EntityId = entityId ?? userId,
                IpAddress = ip,
                UserAgent = ua,
                Details = JsonSerializer.Serialize(details),
            }, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Audit {Event} failed", eventType);
        }
    }
}
