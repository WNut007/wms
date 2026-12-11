using System.Transactions;
using Microsoft.Extensions.Logging;
using WMS.Common.Inventory;
using WMS.DAL.Repositories.Inventory;
using WMS.DAL.Repositories.Outbound;

namespace WMS.BLL.Services.Outbound;

// Cancels a sales order whose stock has already been picked (Picked /
// PartiallyPicked / Packed) by putting the picked quantities back on the
// locations they were picked from. Before picking, SalesOrderService.CancelAsync
// is enough and this service simply delegates to it. Shipped orders are refused:
// the goods have left the building and come back through a return instead.
public interface ISalesOrderReturnToStockService
{
    Task<ReturnToStockResult> CancelAsync(
        Guid tenantId, Guid salesOrderId, string reason, Guid? currentUserId, CancellationToken ct = default);
}

public sealed record ReturnToStockResult(bool Cancelled, int LinesReturned, decimal QuantityReturned);

public sealed class SalesOrderReturnToStockService : ISalesOrderReturnToStockService
{
    public const string ReferenceType = "SalesOrderCancel";

    private readonly ISalesOrderRepositoryFactory _soRepos;
    private readonly IPickTaskRepositoryFactory _pickRepos;
    private readonly IPackTaskRepositoryFactory _packRepos;
    private readonly IShipmentRepositoryFactory _shipRepos;
    private readonly IStockRepositoryFactory _stockRepos;
    private readonly ISalesOrderService _salesOrders;
    private readonly IAllocationService _allocation;
    private readonly ILogger<SalesOrderReturnToStockService> _logger;

    public SalesOrderReturnToStockService(
        ISalesOrderRepositoryFactory soRepos,
        IPickTaskRepositoryFactory pickRepos,
        IPackTaskRepositoryFactory packRepos,
        IShipmentRepositoryFactory shipRepos,
        IStockRepositoryFactory stockRepos,
        ISalesOrderService salesOrders,
        IAllocationService allocation,
        ILogger<SalesOrderReturnToStockService> logger)
    {
        _soRepos = soRepos;
        _pickRepos = pickRepos;
        _packRepos = packRepos;
        _shipRepos = shipRepos;
        _stockRepos = stockRepos;
        _salesOrders = salesOrders;
        _allocation = allocation;
        _logger = logger;
    }

    public async Task<ReturnToStockResult> CancelAsync(
        Guid tenantId, Guid salesOrderId, string reason, Guid? currentUserId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("A reason is required.", nameof(reason));
        reason = reason.Trim();
        if (reason.Length > 200) reason = reason[..200];

        var soRepo = _soRepos.For(tenantId);
        var so = await soRepo.GetByIdAsync(salesOrderId, ct)
            ?? throw new InvalidOperationException($"SalesOrder {salesOrderId} not found.");
        var status = so.Header.Status;

        if (status == "Cancelled") return new(false, 0, 0);
        if (status == "Shipped")
            throw new InvalidOperationException(
                $"Sales order {so.Header.SoNumber} has shipped; it can only come back as a return.");
        if (status is not ("Picked" or "PartiallyPicked" or "Packed"))
        {
            // Nothing has left a location yet.
            var changed = await _salesOrders.CancelAsync(tenantId, salesOrderId, currentUserId, ct);
            return new(changed, 0, 0);
        }

        using var scope = new TransactionScope(
            TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted, Timeout = TimeSpan.FromSeconds(60) },
            TransactionScopeAsyncFlowOption.Enabled);

        // Work queued after picking stops first: an open pack task and a
        // shipment not yet dispatched.
        var packRepo = _packRepos.For(tenantId);
        if (await packRepo.GetActiveBySalesOrderAsync(salesOrderId, ct) is { } pack)
            await packRepo.SetCancelledAsync(pack.Id, "Sales order cancelled: " + reason, currentUserId, ct);
        var shipRepo = _shipRepos.For(tenantId);
        if (await shipRepo.GetActiveBySalesOrderAsync(salesOrderId, ct) is { } ship)
            await shipRepo.SetCancelledAsync(ship.Id, "Sales order cancelled: " + reason, currentUserId, ct);

        // Every picked quantity goes back to the exact stock key it came from
        // (location, lot, pallet, owner, UOM), with a Return movement.
        var lines = await _pickRepos.For(tenantId).GetPickedLinesBySalesOrderAsync(salesOrderId, ct);
        var stock = _stockRepos.For(tenantId);
        var note = $"Cancelled {so.Header.SoNumber}: {reason}";
        if (note.Length > 500) note = note[..500];
        decimal total = 0;
        foreach (var l in lines)
        {
            var qty = l.PickedQuantity!.Value;
            await stock.UpsertOnHandAsync(
                new StockKey(l.LocationId, l.ProductId, l.LotId, l.PalletId, l.OwnerId, l.UomId),
                qty,
                new StockMovementContext(StockMovementType.Return, currentUserId, ReferenceType, salesOrderId, note),
                ct);
            total += qty;
        }

        // Short-picked lines may still hold reservations; free them.
        await _allocation.ReleaseAllForSalesOrderAsync(tenantId, salesOrderId, "SO cancelled", currentUserId ?? Guid.Empty, ct);

        var flipped =
               await soRepo.SetStatusAsync(salesOrderId, "Picked", "Cancelled", currentUserId, ct)
            || await soRepo.SetStatusAsync(salesOrderId, "PartiallyPicked", "Cancelled", currentUserId, ct)
            || await soRepo.SetStatusAsync(salesOrderId, "Packed", "Cancelled", currentUserId, ct);
        if (!flipped)
            throw new InvalidOperationException(
                $"Sales order {so.Header.SoNumber} changed while cancelling; reload and try again.");

        scope.Complete();
        _logger.LogInformation("SO {SoNumber} cancelled after picking; {Lines} lines ({Qty}) returned to stock",
            so.Header.SoNumber, lines.Count, total);
        return new(true, lines.Count, total);
    }
}
