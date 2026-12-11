namespace WMS.Common.Multitenancy;

// Which product modules a tenant has licensed. A customer may have OMS only,
// WMS only, or both; plans are just combinations of these flags (stored on
// master.Tenants), so selling a bundle only is configuration.
//
// Rule of thumb for what goes where:
//   * Wms  — everything that happens inside the warehouse: stock locations,
//            receive, putaway, pick, pack, ship, counts, labels at packing.
//   * Oms  — order capture, checks, routing and hand-off; with OMS only the
//            hand-off goes to the customer's own WMS over an API.
//   * Both — the interface between our OMS and our WMS: sending orders to
//            our warehouse, allocation, two-step cancel, status sync,
//            returns put back into our stock.
//   * Billing — the shared 3PL billing module (rate cards, runs, invoices,
//            credit notes). An add-on to OMS, WMS or both: WMS feeds it
//            warehouse activities, OMS feeds it order activities.
public enum ProductModule
{
    Wms,
    Oms,
    Both,
    Billing,
}

public sealed record TenantModules(bool Wms, bool Oms, bool Billing)
{
    public static readonly TenantModules All = new(true, true, true);
    public static readonly TenantModules None = new(false, false, false);

    public bool Both => Wms && Oms;

    // Billing needs something to bill: it rides on OMS and/or WMS.
    public bool HasBilling => Billing && (Wms || Oms);

    public bool Has(ProductModule module) => module switch
    {
        ProductModule.Wms => Wms,
        ProductModule.Oms => Oms,
        ProductModule.Both => Both,
        ProductModule.Billing => HasBilling,
        _ => false,
    };

    public string Label => (Wms, Oms) switch
    {
        (true, true) => "OMS + WMS",
        (true, false) => "WMS",
        (false, true) => "OMS",
        _ => "-",
    } + (HasBilling ? " + Billing" : "");
}

// Read on every request by the module gate, so implementations cache.
public interface ITenantModuleReader
{
    Task<TenantModules> GetAsync(Guid tenantId, CancellationToken ct = default);

    // Call after changing a tenant's modules so the change applies right away
    // on this instance (other instances pick it up within the cache window).
    void Invalidate(Guid tenantId);
}
