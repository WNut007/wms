using Microsoft.Extensions.Logging;
using WMS.Common.Inventory;
using WMS.DAL.Repositories.Inventory;
using WMS.DAL.Repositories.Oms;

namespace WMS.BLL.Services.Oms.Returns;

public sealed record ReturnReceiveRequest(Guid RequestId, string? ScannedCode, IReadOnlyList<ReturnReceiveLine> Lines);
public sealed record ReturnRunResult(int RtsCreated, int Restocked, int Completed);

public interface IReturnService
{
    // Every minute: parcels coming back become RTS requests; received lines go into stock; done requests complete.
    Task<ReturnRunResult> RunAsync(Guid tenantId, CancellationToken ct = default);
    // Receive returned goods for one request, then put them into stock at once.
    Task<Guid> ReceiveAsync(Guid tenantId, Guid ownerId, ReturnReceiveRequest request, Guid? userId, CancellationToken ct = default);
}

// Returns: RTS (parcel back to sender) and buyer returns. Receiving records grade +
// disposition + location per line; stock is then written line by line through the WMS
// stock repository (movement type Return, reference = the receipt line), and the line is
// marked. No distributed transaction: a crash between the two is finished by the next run,
// which sees the movement already written and only marks the line.
public sealed class ReturnService : IReturnService
{
    public static readonly string[] Grades = { "Sellable", "Repack", "Damaged", "Mismatch" };
    public static readonly string[] Dispositions = { "Restock", "RepackArea", "DamagedHold", "Quarantine" };

    // Where each disposition may be put. Only Storage/Picking count as sellable stock (stock push
    // ignores the rest), so anything that cannot be sold must stay out of them.
    public static IReadOnlyCollection<string> AllowedZones(string disposition) => disposition switch
    {
        "Restock" => SellableZones,
        "RepackArea" => new[] { "Returns", "Quarantine", "Packing" },
        _ => new[] { "Returns", "Quarantine" },
    };

    private static readonly string[] SellableZones = { "Storage", "Picking" };
    private const int RestockBatch = 200;

    private readonly IOmsRepositoryFactory _repos;
    private readonly IStockRepositoryFactory _stock;
    private readonly ILogger<ReturnService> _logger;

    public ReturnService(IOmsRepositoryFactory repos, IStockRepositoryFactory stock, ILogger<ReturnService> logger)
    {
        _repos = repos;
        _stock = stock;
        _logger = logger;
    }

    public async Task<ReturnRunResult> RunAsync(Guid tenantId, CancellationToken ct = default)
    {
        var rts = await _repos.Returns(tenantId).CreateRtsRequestsAsync(ct);
        var restocked = await RestockAsync(tenantId, ct);
        var completed = await _repos.Returns(tenantId).CompleteAsync(ct);
        return new ReturnRunResult(rts, restocked, completed);
    }

    public async Task<Guid> ReceiveAsync(Guid tenantId, Guid ownerId, ReturnReceiveRequest r, Guid? userId, CancellationToken ct = default)
    {
        var repo = _repos.Returns(tenantId);
        var detail = await repo.GetDetailAsync(ownerId, r.RequestId, ct) ?? throw new KeyNotFoundException();
        if (detail.Header.Status is not ("Requested" or "InTransit" or "Received"))
            throw new InvalidOperationException("ใบคืนนี้รับเข้าครบหรือยกเลิกไปแล้ว");
        if (detail.WarehouseId is not { } warehouseId)
            throw new InvalidOperationException("ใบคืนนี้ไม่ได้ระบุคลังที่รับคืน");

        var lines = r.Lines.Where(l => l.Quantity > 0).ToList();
        if (lines.Count == 0) throw new InvalidOperationException("กรอกจำนวนที่ได้รับคืนอย่างน้อย 1 รายการ");
        var zones = (await repo.GetLocationsAsync(warehouseId, ct)).ToDictionary(x => x.Id, x => x.ZoneType);
        foreach (var l in lines)
        {
            if (!Grades.Contains(l.Grade)) throw new InvalidOperationException("เลือกสภาพสินค้าให้ครบ");
            if (!Dispositions.Contains(l.Disposition)) throw new InvalidOperationException("เลือกการจัดการสินค้าให้ครบ");
            if (l.LocationId == Guid.Empty) throw new InvalidOperationException("เลือกตำแหน่งจัดเก็บให้ครบ");
            if (!zones.TryGetValue(l.LocationId, out var zone)) throw new InvalidOperationException("ตำแหน่งจัดเก็บไม่อยู่ในคลังที่รับคืน");
            if (!AllowedZones(l.Disposition).Contains(zone))
                throw new InvalidOperationException(l.Disposition == "Restock"
                    ? "สินค้าสภาพดีต้องเก็บในโซนจัดเก็บหรือโซนหยิบ"
                    : "สินค้าที่ขายไม่ได้ต้องเก็บในโซนรับคืนหรือโซนกักกัน ไม่ให้ปนกับสต็อกขาย");
            if (l.Note is { Length: > 500 }) throw new InvalidOperationException("หมายเหตุยาวเกิน 500 ตัวอักษร");
            var expected = detail.Lines.FirstOrDefault(x => x.Id == l.ReturnRequestLineId)
                ?? throw new InvalidOperationException("รายการไม่ตรงกับใบคืน");
            if (l.Quantity > expected.ExpectedQuantity - expected.ReceivedQuantity)
                throw new InvalidOperationException($"{expected.ProductCode}: รับคืนได้ไม่เกิน {expected.ExpectedQuantity - expected.ReceivedQuantity:0.##} {expected.UomCode}");
        }

        var receiptId = await repo.ReceiveAsync(ownerId, r.RequestId, warehouseId, r.ScannedCode, lines, userId, ct)
            ?? throw new InvalidOperationException("ใบคืนนี้รับเข้าครบหรือยกเลิกไปแล้ว");
        await RestockAsync(tenantId, ct);
        await _repos.Returns(tenantId).CompleteAsync(ct);
        return receiptId;
    }

    private async Task<int> RestockAsync(Guid tenantId, CancellationToken ct)
    {
        var repo = _repos.Returns(tenantId);
        var pending = await repo.GetLinesToRestockAsync(RestockBatch, ct);
        var done = 0;
        foreach (var l in pending)
        {
            try
            {
                if (!l.HasMovement)
                    await _stock.For(tenantId).UpsertOnHandAsync(
                        new StockKey(l.LocationId, l.ProductId, null, null, l.OwnerId, l.UomId), l.Quantity,
                        new StockMovementContext(StockMovementType.Return, l.ReceivedBy, "ReturnReceiptLine", l.Id, "รับคืน " + l.ReceiptNumber), ct);
                await repo.MarkRestockedAsync(l.Id, ct);
                done++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Return restock failed for receipt line {LineId}", l.Id);
            }
        }
        return done;
    }
}
