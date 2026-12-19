using WMS.Common.Auditing;
using WMS.Common.Inventory;
using WMS.DAL.Repositories.Inventory;

namespace WMS.BLL.Services.Inventory;

// Phase 1b (Nut007, 2026-12-15): work on chosen balance records and LPNs.
//   - Move part / all of a balance record (product + bin + lot + LPN + owner + UoM) to another
//     bin and/or LPN; bin limits (qty / weight / volume / SKU / ID count) are checked.
//   - Move a whole LPN (scan once) with everything nested in it.
//   - Split lot: take N off a record into a new child lot with identical data, optionally
//     straight onto Hold / Quarantine (e.g. 8 damaged out of 100).
//   - Hold / release an LPN.
// Each repository call is one SQL batch on one connection, so no ambient transaction is needed.
public interface IStockMoveService
{
    Task<StockMoveResult> MoveAsync(Guid tenantId, MoveBalanceRequest request, string? note, Guid? userId, CancellationToken ct = default,
        string referenceType = "Move", Guid? referenceId = null);
    Task<int> MoveLpnAsync(Guid tenantId, Guid palletId, Guid toLocationId, string? note, Guid? userId, CancellationToken ct = default,
        string referenceType = "Move", Guid? referenceId = null);
    Task<LotSplitResult> SplitLotAsync(Guid tenantId, Guid fromStockId, decimal quantity, string? newLotNumber,
        string newLotStatus, string? reason, Guid? userId, CancellationToken ct = default);
    Task<bool> SetLpnStatusAsync(Guid tenantId, Guid palletId, string status, string? reason, Guid? userId, CancellationToken ct = default);
}

public static class LpnStatuses
{
    public const string Active = "Active", Hold = "Hold", Damaged = "Damaged", Retired = "Retired";
    // Statuses a person may set; Empty / Shipped are set by the system.
    public static readonly string[] Settable = { Active, Hold, Damaged, Retired };
}

public sealed class StockMoveService : IStockMoveService
{
    private readonly IStockRepositoryFactory _stock;
    private readonly IPalletRepositoryFactory _lpns;

    public StockMoveService(IStockRepositoryFactory stock, IPalletRepositoryFactory lpns)
    {
        _stock = stock;
        _lpns = lpns;
    }

    public async Task<StockMoveResult> MoveAsync(Guid tenantId, MoveBalanceRequest request, string? note, Guid? userId, CancellationToken ct = default,
        string referenceType = "Move", Guid? referenceId = null)
    {
        if (request.Quantity <= 0) throw new ArgumentException("Quantity must be greater than zero.", nameof(request));
        if (request.PalletMode == LpnPalletMode.Target && request.ToPalletId is null)
            throw new ArgumentException("Choose the target LPN.", nameof(request));
        if (request.ToLocationId is null && request.PalletMode == LpnPalletMode.Keep)
            throw new ArgumentException("Choose a destination bin or LPN.", nameof(request));

        using var _ = AuditScope.WithReason(Clean(note));
        return await _stock.For(tenantId).MoveBalanceAsync(request, Ctx(note, userId, referenceType, referenceId), ct);
    }

    public async Task<int> MoveLpnAsync(Guid tenantId, Guid palletId, Guid toLocationId, string? note, Guid? userId, CancellationToken ct = default,
        string referenceType = "Move", Guid? referenceId = null)
    {
        using var _ = AuditScope.WithReason(Clean(note));
        return await _stock.For(tenantId).MoveLpnAsync(palletId, toLocationId, Ctx(note, userId, referenceType, referenceId), ct);
    }

    public async Task<LotSplitResult> SplitLotAsync(Guid tenantId, Guid fromStockId, decimal quantity, string? newLotNumber,
        string newLotStatus, string? reason, Guid? userId, CancellationToken ct = default)
    {
        if (quantity <= 0) throw new ArgumentException("Quantity must be greater than zero.", nameof(quantity));
        if (!LotStatuses.All.Contains(newLotStatus)) throw new ArgumentException($"Unknown lot status '{newLotStatus}'.", nameof(newLotStatus));
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("A reason is required to split a lot.", nameof(reason));
        if (newLotNumber is { Length: > 50 }) throw new ArgumentException("Lot number is at most 50 characters.", nameof(newLotNumber));

        var why = Clean(reason);
        using var _ = AuditScope.WithReason(why);
        return await _stock.For(tenantId).SplitLotAsync(fromStockId, quantity, Clean(newLotNumber), newLotStatus,
            newLotStatus == LotStatuses.Active ? null : why,
            new StockMovementContext(StockMovementType.LotSplit, userId, "LotSplit", null, why), ct);
    }

    public async Task<bool> SetLpnStatusAsync(Guid tenantId, Guid palletId, string status, string? reason, Guid? userId, CancellationToken ct = default)
    {
        if (!LpnStatuses.Settable.Contains(status)) throw new ArgumentException($"Unknown LPN status '{status}'.", nameof(status));
        if (status != LpnStatuses.Active && string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("A reason is required to hold / mark an LPN.", nameof(reason));

        var why = Clean(reason);
        using var _ = AuditScope.WithReason(why);
        return await _lpns.For(tenantId).SetStatusAsync(palletId, status, status == LpnStatuses.Active ? null : why, userId, ct);
    }

    private static StockMovementContext Ctx(string? note, Guid? userId, string referenceType, Guid? referenceId) =>
        new(StockMovementType.Move, userId, referenceType, referenceId, Clean(note), EnforceLocationCapacity: true);

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
