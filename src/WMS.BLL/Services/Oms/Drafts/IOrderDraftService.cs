using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms.Drafts;

public interface IOrderDraftService
{
    Task<Guid> StartAsync(Guid tenantId, Guid ownerId, string? headerJson, Guid? userId, CancellationToken ct = default);
    Task SaveHeaderAsync(Guid tenantId, Guid ownerId, Guid draftId, string? headerJson, Guid? userId, CancellationToken ct = default);
    Task DiscardAsync(Guid tenantId, Guid ownerId, Guid draftId, Guid? userId, CancellationToken ct = default);

    Task<OrderDraftLinePage> GetPageAsync(Guid tenantId, Guid ownerId, Guid draftId, string? search, bool newestFirst, int page, int pageSize, CancellationToken ct = default);
    Task<DraftChange> AddLineAsync(Guid tenantId, Guid ownerId, Guid draftId, DraftLineInput input, long? beforeLineId, Guid? userId, CancellationToken ct = default);
    Task<DraftEditResult> EditAsync(Guid tenantId, Guid ownerId, Guid draftId, IReadOnlyCollection<long> ids, DraftLinePatch patch, Guid? userId, CancellationToken ct = default);
    Task<DraftChange> RestoreValuesAsync(Guid tenantId, Guid ownerId, Guid draftId, IReadOnlyList<OrderDraftLineValues> values, Guid? userId, CancellationToken ct = default);
    Task<DraftChange> DuplicateAsync(Guid tenantId, Guid ownerId, Guid draftId, IReadOnlyCollection<long> ids, Guid? userId, CancellationToken ct = default);
    Task<DraftChange> SetDeletedAsync(Guid tenantId, Guid ownerId, Guid draftId, IReadOnlyCollection<long> ids, bool deleted, Guid? userId, CancellationToken ct = default);
    Task<DraftChange> MoveAsync(Guid tenantId, Guid ownerId, Guid draftId, long lineId, long? beforeLineId, Guid? userId, CancellationToken ct = default);

    Task<DraftSubmitResult> SubmitAsync(Guid tenantId, Guid ownerId, Guid draftId, OffPlatformOrderRequest header, Guid? userId, CancellationToken ct = default);
    Task<Guid> SaveDeliveryPointAsync(Guid tenantId, Guid ownerId, DeliveryPointInput input, Guid? userId, CancellationToken ct = default);
}

public sealed record DraftLineInput(Guid? ProductId, string? ProductCode, Guid? UomId, decimal Quantity, decimal? UnitPrice,
    decimal LineDiscount, Guid? DeliveryPointId, IReadOnlyDictionary<string, string?>? Lot = null);

// Null = keep. ClearDeliveryPoint sends the line back to the order's own address.
public sealed record DraftLinePatch(decimal? Quantity = null, Guid? UomId = null, string? UomCode = null, decimal? UnitPrice = null,
    decimal? LineDiscount = null, Guid? DeliveryPointId = null, bool ClearDeliveryPoint = false,
    // Lot match values to set: key = Attr01..10 / ExpiryDate..., blank value = clear that key. Other keys kept.
    IReadOnlyDictionary<string, string?>? Lot = null);

// Rows touched by the change (re-read, with their line numbers) and the draft's new totals.
public sealed record DraftChange(IReadOnlyList<OrderDraftLineRow> Rows, OrderDraftTotals Totals);

// Before = values to write back for undo. Skipped = lines the change did not fit (no such unit).
public sealed record DraftEditResult(DraftChange Change, IReadOnlyList<OrderDraftLineValues> Before, int Skipped);

public sealed record DraftProblem(string Field, string Message, long? LineId, int? LineNo);

public sealed record DraftCreatedOrder(Guid Id, string Number, string? DeliveryPoint, int Lines);

public sealed record DraftSubmitResult(bool Ok, IReadOnlyList<DraftCreatedOrder> Orders, IReadOnlyList<DraftProblem> Problems)
{
    public static DraftSubmitResult Fail(IReadOnlyList<DraftProblem> problems, IReadOnlyList<DraftCreatedOrder>? created = null) =>
        new(false, created ?? Array.Empty<DraftCreatedOrder>(), problems);
}

public sealed class DraftInputException(string message) : InvalidOperationException(message);

public sealed class DraftClosedException() : InvalidOperationException("ใบร่างนี้ถูกยืนยันหรือทิ้งไปแล้ว เปิดใบใหม่");
