using WMS.Common.Auth;
using WMS.DAL.Repositories.Oms;

namespace WMS.Web.Models.Auth;

// Login v2 select page (2026-12-13): one page after the password / badge step where the user
// picks the company (workspace) and then a warehouse (WMS) or an owner (OMS).
public sealed class SelectContextViewModel
{
    public string Mode { get; init; } = "wms";                  // "wms" → warehouses, "oms" → owners
    public string App { get; init; } = "wms";                   // brand colour of the page
    public string? ReturnUrl { get; init; }
    public string UserName { get; init; } = "";
    public string UserEmail { get; init; } = "";
    public bool WorkspaceLocked { get; init; }                  // badge login: company fixed
    public Guid CurrentTenantId { get; init; }
    public IReadOnlyList<UserTenantInfo> Workspaces { get; init; } = Array.Empty<UserTenantInfo>();
    public IReadOnlyList<WarehousePickerItem> Warehouses { get; init; } = Array.Empty<WarehousePickerItem>();
    public IReadOnlyList<OwnerPickerRow> Owners { get; init; } = Array.Empty<OwnerPickerRow>();
    public IReadOnlyList<RecentPick> Recent { get; init; } = Array.Empty<RecentPick>();
    public string? Error { get; init; }

    public UserTenantInfo? Current => Workspaces.FirstOrDefault(w => w.TenantId == CurrentTenantId);
}

// One entry of the per-device "used last" list (cookie wms.recent).
public sealed record RecentPick(Guid T, string W, string K, Guid I, string C, string N);

// Kept for the POST binding of the warehouse form.
public sealed class SelectPickForm
{
    public Guid? SelectedWarehouseId { get; set; }
    public Guid? SelectedOwnerId { get; set; }
}
