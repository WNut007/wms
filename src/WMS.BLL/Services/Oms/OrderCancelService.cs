using System.Transactions;
using Microsoft.Extensions.Logging;
using WMS.BLL.Services.Outbound;
using WMS.DAL.Repositories.Oms;
using S = WMS.Domain.Entities.Oms.ChannelOrderStatus;

namespace WMS.BLL.Services.Oms;

// Two-step cancel between OMS and WMS. Step 1 (OMS asks): the order is
// CancelRequested, every warehouse part (fulfilment order) becomes
// CancelRequested. Step 2 (WMS answers, per part):
//   - nothing picked yet  → the sales order is cancelled right away (Stopped);
//   - shipped already     → AlreadyShipped, the part carries on as shipped;
//   - picked / packed     → waits for a person in the warehouse: put the goods back
//                           where they were picked from and cancel (ReturnedToStock),
//                           or refuse and ship it (Refused).
// When no part is waiting any more the order becomes Cancelled (every part
// stopped) or goes back to InFulfillment (something ships anyway).
public interface IOrderCancelService
{
    Task<CancelProgress> ProcessAsync(Guid tenantId, Guid ownerId, Guid orderId, Guid? userId, CancellationToken ct = default);

    // Job: every CancelRequested order with something the system can do now.
    Task<int> ProcessPendingAsync(Guid tenantId, CancellationToken ct = default);

    Task<CancelProgress> ReturnToStockAsync(Guid tenantId, Guid ownerId, Guid fulfillmentOrderId, Guid? userId, CancellationToken ct = default);
    Task<CancelProgress> RefuseAsync(Guid tenantId, Guid ownerId, Guid fulfillmentOrderId, Guid? userId, CancellationToken ct = default);

    // A customer's own warehouse system answered the cancel of a part it had taken:
    // Stopped / ReturnedToStock (cancelled), Refused (carries on), AlreadyShipped.
    Task<CancelProgress> ApplyExternalResultAsync(Guid tenantId, Guid ownerId, Guid fulfillmentOrderId, string result, CancellationToken ct = default);
}

public sealed record CancelProgress(string OrderStatus, int Stopped, int Waiting, int Shipping)
{
    public string Message => OrderStatus switch
    {
        S.Cancelled => "ยกเลิกแล้ว คลังหยุดงานทุกพัสดุ",
        S.CancelRequested when Waiting > 0 => $"ส่งคำขอยกเลิกแล้ว · รอคลังตัดสิน {Waiting} พัสดุที่หยิบไปแล้ว",
        S.CancelRequested => "ส่งคำขอยกเลิกแล้ว",
        _ when Shipping > 0 => $"ยกเลิกไม่ได้ทั้งหมด · คลังส่ง {Shipping} พัสดุต่อ",
        _ => "บันทึกแล้ว",
    };
}

public sealed class OrderCancelService : IOrderCancelService
{
    public static bool IsPicked(string? soStatus) => soStatus is "Picked" or "PartiallyPicked" or "Packed";

    private readonly IOmsRepositoryFactory _repos;
    private readonly ISalesOrderService _salesOrders;
    private readonly ISalesOrderReturnToStockService _returnToStock;
    private readonly IChannelOrderService _orders;
    private readonly ILogger<OrderCancelService> _logger;

    public OrderCancelService(
        IOmsRepositoryFactory repos,
        ISalesOrderService salesOrders,
        ISalesOrderReturnToStockService returnToStock,
        IChannelOrderService orders,
        ILogger<OrderCancelService> logger)
    {
        _repos = repos;
        _salesOrders = salesOrders;
        _returnToStock = returnToStock;
        _orders = orders;
        _logger = logger;
    }

    public async Task<CancelProgress> ProcessAsync(Guid tenantId, Guid ownerId, Guid orderId, Guid? userId, CancellationToken ct = default)
    {
        var order = await _repos.Fulfillment(tenantId).GetRoutingOrderAsync(ownerId, orderId, ct)
            ?? throw new KeyNotFoundException("ไม่พบออเดอร์");
        if (order.Status != S.CancelRequested) return new(order.Status, 0, 0, 0);

        var dispatch = _repos.Dispatch(tenantId);
        await dispatch.MarkCancelRequestedAsync(ownerId, orderId, userId, ct);
        var parts = await dispatch.GetCancelPartsAsync(ownerId, orderId, ct);
        if (parts.Count == 0) return new(order.Status, 0, 0, 0);   // nothing in the warehouse; a person decides
        // Parts a customer's own warehouse system has taken: tell it (webhook) and wait for its answer.
        await _repos.ExternalWms(tenantId).QueueCancelEventsAsync(ownerId, orderId, ct);

        foreach (var part in parts.Where(p => p.Status == "CancelRequested" && p.WmsCancelResult is null))
        {
            if (part.WaitsForExternal || IsPicked(part.SoStatus)) continue;
            try
            {
                if (part.SoStatus == "Shipped")
                {
                    await dispatch.SetCancelResultAsync(ownerId, part.Id, "Shipped", "AlreadyShipped", userId, ct);
                    continue;
                }
                using var scope = NewScope();
                if (part.SalesOrderId is Guid soId && part.SoStatus != "Cancelled")
                    await _salesOrders.CancelAsync(tenantId, soId, userId, ct);
                await dispatch.SetCancelResultAsync(ownerId, part.Id, "Cancelled", "Stopped", userId, ct);
                scope.Complete();
            }
            catch (InvalidOperationException ex)
            {
                // Typically the picker submitted meanwhile; the next run sees it as picked.
                _logger.LogInformation(ex, "OMS cancel: could not stop {Fulfillment} yet", part.FulfillmentNumber);
            }
        }
        return await FinishAsync(tenantId, ownerId, orderId, userId, ct);
    }

    public async Task<int> ProcessPendingAsync(Guid tenantId, CancellationToken ct = default)
    {
        var done = 0;
        foreach (var (ownerId, orderId) in await _repos.Dispatch(tenantId).GetCancelQueueAsync(200, ct))
        {
            try
            {
                if ((await ProcessAsync(tenantId, ownerId, orderId, null, ct)).OrderStatus != S.CancelRequested) done++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "OMS cancel processing failed for order {OrderId}", orderId);
            }
        }
        return done;
    }

    public async Task<CancelProgress> ReturnToStockAsync(Guid tenantId, Guid ownerId, Guid fulfillmentOrderId, Guid? userId, CancellationToken ct = default)
    {
        var dispatch = _repos.Dispatch(tenantId);
        var part = await WaitingPartAsync(dispatch, ownerId, fulfillmentOrderId, ct);
        using (var scope = NewScope())
        {
            var picked = IsPicked(part.SoStatus);
            if (part.SalesOrderId is Guid soId)
                await _returnToStock.CancelAsync(tenantId, soId, "OMS cancel " + part.FulfillmentNumber, userId, ct);
            if (!await dispatch.SetCancelResultAsync(ownerId, part.Id, "Cancelled", picked ? "ReturnedToStock" : "Stopped", userId, ct))
                throw new InvalidOperationException(ChannelOrderService.ConcurrencyMessage);
            scope.Complete();
        }
        return await FinishAsync(tenantId, ownerId, part.ChannelOrderId, userId, ct);
    }

    public async Task<CancelProgress> RefuseAsync(Guid tenantId, Guid ownerId, Guid fulfillmentOrderId, Guid? userId, CancellationToken ct = default)
    {
        var dispatch = _repos.Dispatch(tenantId);
        var part = await WaitingPartAsync(dispatch, ownerId, fulfillmentOrderId, ct);
        var back = part.SoStatus switch
        {
            "Allocating" or "Allocated" => "Allocated",
            "Picking" or "Picked" or "PartiallyPicked" => "Picking",
            "Packed" => "Packed",
            "Shipped" => "Shipped",
            _ => "SentToWms",
        };
        if (!await dispatch.SetCancelResultAsync(ownerId, part.Id, back, back == "Shipped" ? "AlreadyShipped" : "Refused", userId, ct))
            throw new InvalidOperationException(ChannelOrderService.ConcurrencyMessage);
        return await FinishAsync(tenantId, ownerId, part.ChannelOrderId, userId, ct);
    }

    public async Task<CancelProgress> ApplyExternalResultAsync(
        Guid tenantId, Guid ownerId, Guid fulfillmentOrderId, string result, CancellationToken ct = default)
    {
        var dispatch = _repos.Dispatch(tenantId);
        var part = await dispatch.GetCancelPartAsync(ownerId, fulfillmentOrderId, ct) ?? throw new KeyNotFoundException("ไม่พบพัสดุ");
        if (part.Status != "CancelRequested" || part.WmsCancelResult is not null || !part.WaitsForExternal)
            throw new InvalidOperationException("พัสดุนี้ไม่ได้รอคลังตัดสินเรื่องยกเลิก");
        // Refused: the part carries on; the external system reports its progress again from there.
        var status = result switch
        {
            "Stopped" or "ReturnedToStock" => "Cancelled",
            "Refused" => "SentToWms",
            "AlreadyShipped" => "Shipped",
            _ => throw new ArgumentException("ผลการยกเลิกไม่ถูกต้อง", nameof(result)),
        };
        if (!await dispatch.SetCancelResultAsync(ownerId, part.Id, status, result, null, ct))
            throw new InvalidOperationException(ChannelOrderService.ConcurrencyMessage);
        return await FinishAsync(tenantId, ownerId, part.ChannelOrderId, null, ct);
    }

    private static async Task<CancelPartRow> WaitingPartAsync(IDispatchRepository dispatch, Guid ownerId, Guid id, CancellationToken ct)
    {
        var part = await dispatch.GetCancelPartAsync(ownerId, id, ct) ?? throw new KeyNotFoundException("ไม่พบพัสดุ");
        if (part.Status != "CancelRequested" || part.WmsCancelResult is not null)
            throw new InvalidOperationException("พัสดุนี้ไม่ได้รอคลังตัดสินเรื่องยกเลิก");
        if (part.WaitsForExternal)
            throw new InvalidOperationException("พัสดุนี้อยู่ที่คลังภายนอก รอระบบคลังนั้นตอบเรื่องยกเลิก");
        return part;
    }

    private async Task<CancelProgress> FinishAsync(Guid tenantId, Guid ownerId, Guid orderId, Guid? userId, CancellationToken ct)
    {
        var parts = await _repos.Dispatch(tenantId).GetCancelPartsAsync(ownerId, orderId, ct);
        var waiting = parts.Count(p => p.Status == "CancelRequested");
        var stopped = parts.Count(p => p.Status == "Cancelled");
        var shipping = parts.Count - waiting - stopped;
        if (waiting > 0) return new(S.CancelRequested, stopped, waiting, shipping);

        var order = await _repos.Fulfillment(tenantId).GetRoutingOrderAsync(ownerId, orderId, ct)
            ?? throw new KeyNotFoundException("ไม่พบออเดอร์");
        if (order.Status != S.CancelRequested) return new(order.Status, stopped, 0, shipping);

        var orders = _repos.Orders(tenantId);
        var source = userId is null ? "System" : "User";
        string to;
        using (var scope = NewScope())
        {
            to = shipping == 0 ? S.Cancelled : S.InFulfillment;
            var note = shipping == 0 ? "คลังยืนยันยกเลิกแล้ว" : $"ยกเลิกไม่ได้ทั้งหมด: คลังส่ง {shipping} พัสดุต่อ";
            if (!await orders.ChangeStatusAsync(ownerId, orderId, S.CancelRequested, to, order.Version, source, note, userId, ct))
                throw new InvalidOperationException(ChannelOrderService.ConcurrencyMessage);
            if (to == S.Cancelled)
                await orders.CloseOpenHoldsAsync(ownerId, orderId, "Dismissed", "Cancelled", userId, ct);
            scope.Complete();
        }
        // Parts that ship anyway: bring the order up to date now rather than in a minute.
        if (to == S.InFulfillment) await _repos.Fulfillment(tenantId).SyncFromWmsAsync(ct);
        _orders.InvalidateCounts(tenantId, ownerId);
        _logger.LogInformation("OMS cancel finished for order {OrderId}: {Status} ({Stopped} stopped, {Shipping} shipping)",
            orderId, to, stopped, shipping);
        return new(to, stopped, 0, shipping);
    }

    private static TransactionScope NewScope() => new(
        TransactionScopeOption.Required,
        new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted, Timeout = TimeSpan.FromSeconds(60) },
        TransactionScopeAsyncFlowOption.Enabled);
}
