using WMS.DAL.Common;
using WMS.DAL.Repositories.Oms;

namespace WMS.Web.ViewModels.Oms;

// /Oms/Orders/Dispatch: what happens when no single warehouse can fill an
// order, whether stock is reserved right away, and per-shop overrides.
public sealed class OmsDispatchSettingsViewModel
{
    public LookupItem Owner { get; init; } = null!;
    public DispatchSettings Settings { get; init; } = new();
    public bool CanEdit { get; init; }
}
