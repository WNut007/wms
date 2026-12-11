using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Billing;

// Billing is its own module (any plan with the Billing entitlement): rate cards, runs, invoices and
// credit notes in schema billing.*. WMS and OMS only feed it activities (see BillingSources).
public interface IBillingRepositoryFactory
{
    IBillingRepository Billing(Guid tenantId);
}

public sealed class BillingRepositoryFactory : IBillingRepositoryFactory
{
    private readonly ITenantConnectionFactory _connections;
    public BillingRepositoryFactory(ITenantConnectionFactory connections) => _connections = connections;
    public IBillingRepository Billing(Guid tenantId) => new BillingRepository(_connections.CreateConnection(tenantId));
}

// Which product modules feed activities into billing for a tenant.
[Flags]
public enum BillingSources
{
    None = 0,
    Warehouse = 1,   // WMS: receiving, pick/pack of shipped sales orders, daily storage count
    Orders = 2,      // OMS: order handling per fulfillment order, parcels (shipping, COD), returns
    All = Warehouse | Orders,
}

public interface IBillingRepository
{
    Task<BillingCollectResult> CollectAsync(DateTime sinceUtc, DateTime snapshotDate, BillingSources sources, CancellationToken ct = default);
    Task<IReadOnlyList<UnbilledSummaryRow>> GetUnbilledSummaryAsync(Guid ownerId, DateTime from, DateTime to, CancellationToken ct = default);

    Task<IReadOnlyList<RateCardRow>> GetRateCardsAsync(Guid ownerId, CancellationToken ct = default);
    Task<RateCardSet?> GetRateCardAsync(Guid ownerId, Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<RateCardSet>> GetCardsForPricingAsync(Guid ownerId, DateTime from, DateTime to, CancellationToken ct = default);
    Task<Guid?> SaveRateCardAsync(Guid ownerId, RateCardHeaderInput header, Guid? userId, CancellationToken ct = default);
    Task<bool> SetRateCardStatusAsync(Guid ownerId, Guid id, string from, string to, Guid? userId, CancellationToken ct = default);
    Task<bool> DeleteRateCardAsync(Guid ownerId, Guid id, CancellationToken ct = default);
    Task<bool> SaveRateLineAsync(Guid ownerId, Guid cardId, RateCardLineInput line, Guid? userId, CancellationToken ct = default);
    Task<bool> DeleteRateLineAsync(Guid ownerId, Guid cardId, Guid lineId, CancellationToken ct = default);
    Task<bool> SaveSurchargeAsync(Guid ownerId, Guid cardId, SurchargeInput rule, Guid? userId, CancellationToken ct = default);
    Task<bool> DeleteSurchargeAsync(Guid ownerId, Guid cardId, Guid ruleId, CancellationToken ct = default);

    Task<IReadOnlyList<BillingRunRow>> GetRunsAsync(Guid ownerId, CancellationToken ct = default);
    Task<BillingRunDetail?> GetRunAsync(Guid ownerId, Guid runId, int topCharges, CancellationToken ct = default);
    Task<IReadOnlyList<ChargeLineRow>> GetChargeLinesAsync(Guid ownerId, Guid runId, int skip, int take, CancellationToken ct = default);
    Task<Guid> GetOrCreateRunAsync(Guid ownerId, DateTime from, DateTime to, Guid? userId, CancellationToken ct = default);
    Task<BillingCalcOutcome?> CalculateAsync(Guid ownerId, Guid runId, Guid? userId, BillingPricer price, CancellationToken ct = default);
    Task<bool> ConfirmRunAsync(Guid ownerId, Guid runId, Guid? userId, CancellationToken ct = default);
    Task<bool> VoidRunAsync(Guid ownerId, Guid runId, Guid? userId, CancellationToken ct = default);
    Task<bool> AddManualChargeAsync(Guid ownerId, Guid runId, string description, decimal quantity, decimal unitPrice, Guid? userId,
        CancellationToken ct = default);
    Task<bool> DeleteManualChargeAsync(Guid ownerId, Guid runId, long chargeId, CancellationToken ct = default);

    Task<Guid?> CreateInvoiceAsync(Guid ownerId, Guid runId, InvoiceInput input, Guid? userId, InvoiceGrouper group,
        CancellationToken ct = default);
    Task<bool> SetInvoiceStatusAsync(Guid ownerId, Guid invoiceId, string from, string to, Guid? userId, CancellationToken ct = default);
    Task<bool> VoidInvoiceAsync(Guid ownerId, Guid invoiceId, Guid? userId, CancellationToken ct = default);
    Task<InvoiceDetail?> GetInvoiceAsync(Guid ownerId, Guid invoiceId, CancellationToken ct = default);

    Task<IReadOnlyList<BillingCreditNoteRow>> GetCreditNotesAsync(Guid ownerId, Guid invoiceId, CancellationToken ct = default);
    Task<BillingCreditNoteRow?> GetCreditNoteAsync(Guid ownerId, Guid creditNoteId, CancellationToken ct = default);
    Task<(Guid Id, string Number)?> CreateCreditNoteAsync(Guid ownerId, Guid invoiceId, NewBillingCreditNote note, Guid? userId,
        CancellationToken ct = default);
    Task<bool> VoidCreditNoteAsync(Guid ownerId, Guid creditNoteId, string reason, Guid? userId, CancellationToken ct = default);
}

