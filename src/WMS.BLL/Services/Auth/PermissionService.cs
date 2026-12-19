using Microsoft.Extensions.Caching.Memory;
using WMS.Common.Auth;
using WMS.DAL.Repositories.Security;

namespace WMS.BLL.Services.Auth;

// IMemoryCache-backed wrapper around IPermissionRepositoryFactory.
//
// Cache window — 15 minutes sliding (matches the Auth Architecture
// decision in CLAUDE.md). Worst-case staleness when an admin grants
// or revokes a permission is one window; explicit invalidation on
// role-management actions is a separate concern (admin chunk).
//
// Cache key shape: "perms:{tenantId:N}:{userId:N}". Tenant included
// so two tenants sharing a user email never collide on cache.
public sealed class PermissionService : IPermissionService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(15);

    private readonly IPermissionRepositoryFactory _repoFactory;
    private readonly IMemoryCache _cache;
    private readonly ICurrentUser? _currentUser;

    // currentUser (optional): when the request runs inside a warehouse (WMS), only roles whose org-chart
    // scope covers that warehouse count (migration 20261217_060). Without it every role counts.
    public PermissionService(
        IPermissionRepositoryFactory repoFactory,
        IMemoryCache cache,
        ICurrentUser? currentUser = null)
    {
        _repoFactory = repoFactory;
        _cache = cache;
        _currentUser = currentUser;
    }

    /// <summary>Drops every cached permission set of a tenant (after a role, scope or org-chart change).</summary>
    public static void InvalidateTenant(IMemoryCache cache, Guid tenantId)
    {
        var key = GenKey(tenantId);
        cache.Set(key, (cache.TryGetValue(key, out long g) ? g : 0) + 1,
            new MemoryCacheEntryOptions { Priority = CacheItemPriority.NeverRemove });
    }

    private static string GenKey(Guid tenantId) => $"permgen:{tenantId:N}";

    public async Task<IReadOnlyList<UserPermission>> GetForUserAsync(
        Guid userId,
        Guid tenantId,
        CancellationToken ct = default)
    {
        // only the signed-in user's own checks are warehouse-scoped; asking about someone else = all roles
        var wh = _currentUser is { } cu && cu.UserId == userId ? cu.WarehouseId : null;
        var gen = _cache.TryGetValue(GenKey(tenantId), out long g) ? g : 0;
        var cached = await _cache.GetOrCreateAsync(
            CacheKey(tenantId, userId) + $":{wh:N}:{gen}",
            async entry =>
            {
                entry.SlidingExpiration = CacheTtl;
                var repo = _repoFactory.For(tenantId);
                return wh is null
                    ? await repo.GetForUserAsync(userId, ct)
                    : await repo.GetForUserAtAsync(userId, wh, ct);
            });
        return cached ?? Array.Empty<UserPermission>();
    }

    public async Task<bool> HasPermissionAsync(
        Guid userId,
        Guid tenantId,
        string functionCode,
        string action,
        CancellationToken ct = default)
    {
        var perms = await GetForUserAsync(userId, tenantId, ct);
        for (var i = 0; i < perms.Count; i++)
        {
            var p = perms[i];
            if (p.FunctionCode == functionCode && p.Action == action)
                return true;
        }
        return false;
    }

    private static string CacheKey(Guid tenantId, Guid userId) =>
        $"perms:{tenantId:N}:{userId:N}";
}
