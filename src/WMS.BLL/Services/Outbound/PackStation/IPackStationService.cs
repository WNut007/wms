using WMS.DAL.Repositories.Outbound.PackStation;

namespace WMS.BLL.Services.Outbound.PackStation;

// Scan-to-pack station (multi-carton). Every action returns the full screen state + a feedback line.
public interface IPackStationService
{
    Task<PackScreenState> LoadAsync(PackContext ctx, Guid packTaskId, Guid? viewCartonId, PackFeedback? feedback = null, CancellationToken ct = default);
    Task<PackScreenState> ScanAsync(PackContext ctx, Guid? packTaskId, Guid? viewCartonId, string raw, Guid? serialForProductId, CancellationToken ct = default);
    Task<PackScreenState> OpenCartonAsync(PackContext ctx, Guid packTaskId, Guid? boxTypeId, CancellationToken ct = default);
    Task<PackScreenState> ChangeBoxAsync(PackContext ctx, Guid cartonId, Guid boxTypeId, CancellationToken ct = default);
    Task<PackScreenState> CloseCartonAsync(PackContext ctx, Guid cartonId, decimal? weightKg, CancellationToken ct = default);
    Task<PackScreenState> ReopenCartonAsync(PackContext ctx, Guid cartonId, CancellationToken ct = default);
    Task<PackScreenState> AdjustItemAsync(PackContext ctx, Guid cartonId, Guid packTaskLineId, decimal delta, Guid? serialId, CancellationToken ct = default);
    Task<PackScreenState> CloseOrderAsync(PackContext ctx, Guid packTaskId, string? shortReason, CancellationToken ct = default);
    Task<PackScreenState> ReactivateSerialAsync(PackContext ctx, Guid packTaskId, Guid serialId, string kind, string reason, bool canDataFix, CancellationToken ct = default);
    Task MarkPrintedAsync(PackContext ctx, Guid cartonId, string what, CancellationToken ct = default);

    Task<IReadOnlyList<CartonRow>> GetCartonsAsync(Guid tenantId, Guid packTaskId, int? beforeSeq, string? search, CancellationToken ct = default);
    Task<(SerialRow? Serial, IReadOnlyList<SerialMovementRow> History, IReadOnlyList<SerialRow> Others)> GetSerialHistoryAsync(Guid tenantId, string serialNo, CancellationToken ct = default);
}
