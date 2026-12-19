namespace WMS.DAL.Repositories.Master.Parties;

public interface IPartyRepository
{
    Task<IReadOnlyList<OwnerPick>> GetStorerPicksAsync(CancellationToken ct = default);

    Task<PartyPage<StorerListRow>> GetStorersAsync(PartyFilter f, CancellationToken ct = default);
    Task<StorerDetail?> GetStorerAsync(Guid id, CancellationToken ct = default);
    Task<Guid> SaveStorerAsync(StorerDetail body, Guid? userId, CancellationToken ct = default);

    Task<PartyPage<ConsigneeListRow>> GetConsigneesAsync(PartyFilter f, CancellationToken ct = default);
    Task<ConsigneeDetail?> GetConsigneeAsync(Guid id, CancellationToken ct = default);
    Task<Guid> SaveConsigneeAsync(ConsigneeDetail body, Guid? userId, CancellationToken ct = default);

    Task<PartyPage<SupplierListRow>> GetSuppliersAsync(PartyFilter f, CancellationToken ct = default);
    Task<SupplierDetail?> GetSupplierAsync(Guid id, CancellationToken ct = default);
    Task<Guid> SaveSupplierAsync(SupplierDetail body, Guid? userId, CancellationToken ct = default);
}

public interface IPartyRepositoryFactory
{
    IPartyRepository For(Guid tenantId);
}
