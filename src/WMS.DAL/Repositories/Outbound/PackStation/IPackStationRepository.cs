namespace WMS.DAL.Repositories.Outbound.PackStation;

// Data access for the scan-to-pack station. One connection per instance; BeginAsync/CommitAsync wrap
// a local SQL transaction (no TransactionScope → no MSDTC) so a scan, its carton line, serial movement
// and audit event land together or not at all.
public interface IPackStationRepository : IDisposable
{
    Task BeginAsync(CancellationToken ct = default);
    Task CommitAsync();
    void Rollback();

    // ---- order lookup ----
    Task<PackTaskRef?> FindPackTaskByScanAsync(string value, Guid warehouseId, CancellationToken ct = default);
    Task<SalesOrderRef?> FindSalesOrderByScanAsync(string value, Guid warehouseId, CancellationToken ct = default);
    Task<PackOrderHeader?> GetOrderHeaderAsync(Guid packTaskId, CancellationToken ct = default);
    Task<IReadOnlyList<PackLineRow>> GetLinesAsync(Guid packTaskId, CancellationToken ct = default);
    Task<IReadOnlyList<ScanLogRow>> GetScanLogAsync(Guid packTaskId, int take, CancellationToken ct = default);
    Task<Guid?> FindLatestPendingTaskAsync(Guid salesOrderId, CancellationToken ct = default);

    // ---- cartons ----
    Task<CartonRow?> GetOpenCartonAsync(Guid packTaskId, CancellationToken ct = default);
    Task<CartonRow?> GetCartonAsync(Guid cartonId, CancellationToken ct = default);
    Task<CartonRow?> FindCartonByNumberAsync(string number, CancellationToken ct = default);
    Task<IReadOnlyList<CartonRow>> GetCartonsAsync(Guid packTaskId, int? beforeSeq, int take, string? search, CancellationToken ct = default);
    Task<(int Count, int OpenCount, decimal Pieces)> GetCartonTotalsAsync(Guid packTaskId, CancellationToken ct = default);
    Task<IReadOnlyList<CartonItemRow>> GetCartonItemsAsync(Guid cartonId, CancellationToken ct = default);
    Task<CartonRow> OpenCartonAsync(Guid packTaskId, Guid? ownerId, Guid? boxTypeId, Guid? stationId, Guid? sessionId, Guid? userId, CancellationToken ct = default);
    Task<Guid> AddToCartonAsync(Guid cartonId, PackLineRow line, decimal delta, Guid? userId, CancellationToken ct = default);
    Task SetCartonBoxAsync(Guid cartonId, Guid? boxTypeId, Guid? userId, CancellationToken ct = default);
    Task CloseCartonAsync(Guid cartonId, decimal? weightKg, Guid? userId, CancellationToken ct = default);
    Task ReopenCartonAsync(Guid cartonId, Guid? userId, CancellationToken ct = default);
    Task VoidCartonAsync(Guid cartonId, Guid? userId, CancellationToken ct = default);
    Task IncrementPrintCountAsync(Guid cartonId, CancellationToken ct = default);
    Task AddPackMaterialActivityAsync(Guid cartonId, Guid? userId, CancellationToken ct = default);
    Task RemovePackMaterialActivityAsync(Guid cartonId, CancellationToken ct = default);

    // ---- items ----
    Task<ResolvedProduct?> ResolveProductAsync(Guid ownerId, string value, CancellationToken ct = default);
    Task<SerialRow?> FindSerialAsync(Guid ownerId, string serialNo, Guid? productId, CancellationToken ct = default);
    Task<SerialRow?> GetSerialByIdAsync(Guid serialId, CancellationToken ct = default);
    Task<IReadOnlyList<SerialRow>> FindSerialsAnyOwnerAsync(string serialNo, CancellationToken ct = default);
    Task<Guid> CreateSerialAsync(Guid ownerId, Guid productId, string serialNo, string status, Guid? userId, CancellationToken ct = default);
    Task SetSerialStateAsync(Guid serialId, string status, int cycleNo, Guid? cartonId, Guid? userId, CancellationToken ct = default);
    Task AddSerialMovementAsync(Guid serialId, int cycleNo, string action, string? from, string to, string? refType, Guid? refId, string? refNumber, Guid? userId, string? deviceId, string? reason, CancellationToken ct = default);
    Task AddCartonLineSerialAsync(Guid cartonLineId, Guid serialId, int cycleNo, CancellationToken ct = default);
    Task<IReadOnlyList<SerialRow>> GetCartonLineSerialsAsync(Guid cartonLineId, CancellationToken ct = default);
    Task RemoveCartonLineSerialAsync(Guid cartonLineId, Guid serialId, CancellationToken ct = default);
    Task<IReadOnlyList<SerialMovementRow>> GetSerialHistoryAsync(Guid serialId, CancellationToken ct = default);

    // ---- close order ----
    Task CompleteOrderAsync(Guid packTaskId, string? shortReason, Guid? userId, CancellationToken ct = default);
    Task AddOutboxAsync(string eventType, string aggregateType, Guid aggregateId, Guid? ownerId, string payloadJson, CancellationToken ct = default);

    // ---- audit ----
    Task AppendScanEventAsync(ScanEventEntry e, CancellationToken ct = default);

    // ---- stations ----
    Task<IReadOnlyList<PackStationRow>> GetStationsAsync(Guid warehouseId, CancellationToken ct = default);
    Task<IReadOnlyList<StationSetupRow>> GetStationSetupAsync(Guid warehouseId, CancellationToken ct = default);
    Task<Guid> UpsertStationAsync(Guid warehouseId, StationSetupRow s, Guid? userId, CancellationToken ct = default);
    Task<Guid> StartSessionAsync(Guid stationId, Guid userId, string? deviceInfo, CancellationToken ct = default);
    Task EndSessionAsync(Guid sessionId, CancellationToken ct = default);

    // ---- boxes + settings ----
    Task<IReadOnlyList<BoxOptionRow>> GetBoxesForOwnerAsync(Guid ownerId, bool allowedOnly, CancellationToken ct = default);
    Task<BoxOptionRow?> FindBoxByBarcodeAsync(Guid ownerId, string value, CancellationToken ct = default);
    Task<Guid> UpsertBoxTypeAsync(BoxOptionRow box, Guid? userId, CancellationToken ct = default);
    Task SaveOwnerBoxesAsync(Guid ownerId, IReadOnlyList<BoxOptionRow> allowed, Guid? userId, CancellationToken ct = default);
    Task<PackSettingsRow> GetSettingsAsync(Guid? ownerId, CancellationToken ct = default);
    Task SaveSettingsAsync(PackSettingsRow s, Guid? userId, CancellationToken ct = default);
    Task DeleteOwnerSettingsAsync(Guid ownerId, CancellationToken ct = default);
    Task<IReadOnlyList<OwnerRow>> GetOwnersAsync(CancellationToken ct = default);
}

public interface IPackStationRepositoryFactory
{
    IPackStationRepository For(Guid tenantId);
}
