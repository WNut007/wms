using System.Data;
using Dapper;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Security;

// Employee code / badge / PIN columns on security.Users (tenant migration _035).
// Kept apart from IUserRepository on purpose: the shared User SELECT never touches
// these columns, so email login works even before the migration runs.
public sealed record BadgeUserRow(
    Guid Id,
    string Email,
    string? FullName,
    bool IsActive,
    int FailedLoginAttempts,
    DateTime? LockedUntil,
    bool MustChangePassword,
    string? EmployeeCode,
    string? PinHash);

public sealed record UserBadgeInfo(string? EmployeeCode, string? BadgeCode, bool HasPin, DateTime? PinSetAt);

public interface IUserBadgeRepository
{
    Task<BadgeUserRow?> GetByBadgeAsync(string badgeCode, CancellationToken ct = default);
    Task<BadgeUserRow?> GetByEmployeeCodeAsync(string employeeCode, CancellationToken ct = default);
    Task<BadgeUserRow?> GetByIdAsync(Guid userId, CancellationToken ct = default);
    Task<UserBadgeInfo?> GetInfoAsync(Guid userId, CancellationToken ct = default);
    // True when another user already holds this employee code or badge code.
    Task<bool> EmployeeCodeTakenAsync(string employeeCode, Guid exceptUserId, CancellationToken ct = default);
    Task<bool> BadgeCodeTakenAsync(string badgeCode, Guid exceptUserId, CancellationToken ct = default);
    Task SetCodesAsync(Guid userId, string? employeeCode, string? badgeCode, Guid? actorId, CancellationToken ct = default);
    Task SetPinHashAsync(Guid userId, string? pinHash, Guid? actorId, CancellationToken ct = default);
}

public interface IUserBadgeRepositoryFactory
{
    IUserBadgeRepository For(Guid tenantId);
}

public sealed class UserBadgeRepositoryFactory : IUserBadgeRepositoryFactory
{
    private readonly ITenantConnectionFactory _connections;
    public UserBadgeRepositoryFactory(ITenantConnectionFactory connections) => _connections = connections;
    public IUserBadgeRepository For(Guid tenantId) => new UserBadgeRepository(_connections.CreateConnection(tenantId));
}

internal sealed class UserBadgeRepository : IUserBadgeRepository
{
    private const string Select = @"
        SELECT Id, Email, FullName, IsActive, FailedLoginAttempts, LockedUntil,
               MustChangePassword, EmployeeCode, PinHash
        FROM security.Users";

    private readonly IDbConnection _c;
    public UserBadgeRepository(IDbConnection connection) => _c = connection;

    public Task<BadgeUserRow?> GetByBadgeAsync(string badgeCode, CancellationToken ct = default) =>
        _c.QuerySingleOrDefaultAsync<BadgeUserRow?>(new CommandDefinition(
            Select + " WHERE BadgeCode = @badgeCode", new { badgeCode }, cancellationToken: ct));

    public Task<BadgeUserRow?> GetByEmployeeCodeAsync(string employeeCode, CancellationToken ct = default) =>
        _c.QuerySingleOrDefaultAsync<BadgeUserRow?>(new CommandDefinition(
            Select + " WHERE EmployeeCode = @employeeCode", new { employeeCode }, cancellationToken: ct));

    public Task<BadgeUserRow?> GetByIdAsync(Guid userId, CancellationToken ct = default) =>
        _c.QuerySingleOrDefaultAsync<BadgeUserRow?>(new CommandDefinition(
            Select + " WHERE Id = @userId", new { userId }, cancellationToken: ct));

    public Task<UserBadgeInfo?> GetInfoAsync(Guid userId, CancellationToken ct = default) =>
        _c.QuerySingleOrDefaultAsync<UserBadgeInfo?>(new CommandDefinition(
            @"SELECT EmployeeCode, BadgeCode, CAST(CASE WHEN PinHash IS NULL THEN 0 ELSE 1 END AS BIT) AS HasPin, PinSetAt
              FROM security.Users WHERE Id = @userId", new { userId }, cancellationToken: ct));

    public Task<bool> EmployeeCodeTakenAsync(string employeeCode, Guid exceptUserId, CancellationToken ct = default) =>
        _c.ExecuteScalarAsync<bool>(new CommandDefinition(
            @"SELECT CAST(CASE WHEN EXISTS (SELECT 1 FROM security.Users WHERE EmployeeCode = @employeeCode AND Id <> @exceptUserId)
                  THEN 1 ELSE 0 END AS BIT)", new { employeeCode, exceptUserId }, cancellationToken: ct));

    public Task<bool> BadgeCodeTakenAsync(string badgeCode, Guid exceptUserId, CancellationToken ct = default) =>
        _c.ExecuteScalarAsync<bool>(new CommandDefinition(
            @"SELECT CAST(CASE WHEN EXISTS (SELECT 1 FROM security.Users WHERE BadgeCode = @badgeCode AND Id <> @exceptUserId)
                  THEN 1 ELSE 0 END AS BIT)", new { badgeCode, exceptUserId }, cancellationToken: ct));

    public Task SetCodesAsync(Guid userId, string? employeeCode, string? badgeCode, Guid? actorId, CancellationToken ct = default) =>
        _c.ExecuteAsync(new CommandDefinition(
            @"UPDATE security.Users SET EmployeeCode = @employeeCode, BadgeCode = @badgeCode,
                  UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @actorId
              WHERE Id = @userId", new { userId, employeeCode, badgeCode, actorId }, cancellationToken: ct));

    public Task SetPinHashAsync(Guid userId, string? pinHash, Guid? actorId, CancellationToken ct = default) =>
        _c.ExecuteAsync(new CommandDefinition(
            @"UPDATE security.Users SET PinHash = @pinHash, PinSetAt = CASE WHEN @pinHash IS NULL THEN NULL ELSE SYSUTCDATETIME() END,
                  UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @actorId
              WHERE Id = @userId", new { userId, pinHash, actorId }, cancellationToken: ct));
}
