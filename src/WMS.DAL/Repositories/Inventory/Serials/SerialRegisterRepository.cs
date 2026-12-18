using System.Data;
using System.Text.Json;
using Dapper;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Inventory.Serials;

// Register serials for stock that was on hand before serial tracking was switched on (Storer / SKU set
// SerialLegacy = 'Scan'). One "slot" = Owner + Product + Location + Lot in a warehouse (stock rows of different
// pallets / UoM rows are summed); the slot is addressed by the smallest inventory.Stock Id in it.
// Index path:
// - list: policies with SerialLegacy='Scan' (tiny) -> IX_Stock_Owner / IX_Stock_Product -> Locations PK (warehouse) ->
//   registered count per slot: IX_SerialNumbers_Location (CurrentLocationId, ProductId) INCLUDE (OwnerId, LotId, Status).
// - scan: UX_SerialNumbers_Owner_Product_Serial (exists?) + UX_ReceivingSerialDrafts_Serial (drafted on a receipt?).
public sealed class SerialSlotRow
{
    public Guid StockId { get; set; }
    public Guid OwnerId { get; set; }
    public string OwnerCode { get; set; } = "";
    public Guid ProductId { get; set; }
    public string ProductCode { get; set; } = "";
    public string? ProductName { get; set; }
    public Guid LocationId { get; set; }
    public string LocationCode { get; set; } = "";
    public Guid? LotId { get; set; }
    public string? LotNumber { get; set; }
    public decimal OnHand { get; set; }
    public int Registered { get; set; }
}

public sealed class SerialSlotSerial
{
    public string SerialNo { get; set; } = "";
    public DateTime At { get; set; }
    public string? By { get; set; }
    public bool Removable { get; set; }
}

public interface ISerialRegisterRepository
{
    Task<IReadOnlyList<SerialSlotRow>> ListSlotsAsync(Guid warehouseId, string? q, CancellationToken ct = default);
    Task<SerialSlotRow?> GetSlotAsync(Guid stockId, CancellationToken ct = default);
    Task<IReadOnlyList<SerialSlotSerial>> ListSerialsAsync(SerialSlotRow slot, CancellationToken ct = default);
    Task<SerialScanResult> RegisterAsync(SerialSlotRow slot, IReadOnlyList<SerialIn> serials, string? deviceId, Guid? userId, CancellationToken ct = default);
    // Only serials registered here that have no other history (never picked / moved) can be taken back.
    Task<int> RemoveAsync(SerialSlotRow slot, IReadOnlyList<string>? serials, CancellationToken ct = default);
}

public interface ISerialRegisterRepositoryFactory
{
    ISerialRegisterRepository For(Guid tenantId);
}

public sealed class SerialRegisterRepositoryFactory : ISerialRegisterRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public SerialRegisterRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public ISerialRegisterRepository For(Guid tenantId) => new SerialRegisterRepository(_cf.CreateConnection(tenantId));
}

internal sealed class SerialRegisterRepository : ISerialRegisterRepository
{
    private readonly IDbConnection _db;
    public SerialRegisterRepository(IDbConnection db) => _db = db;
    private static CommandDefinition Cmd(string sql, object args, CancellationToken ct) => new(sql, args, commandTimeout: 120, cancellationToken: ct);

    // Effective SerialLegacy per (owner, product): SKU of Storer > SKU > Storer > default.
    private const string SlotSql = @"
SELECT MIN(CAST(s.Id AS BINARY(16))) AS StockBin, s.OwnerId, o.Code AS OwnerCode, s.ProductId, p.Code AS ProductCode, p.Name AS ProductName,
       s.LocationId, loc.Code AS LocationCode, s.LotId, lot.LotNumber, SUM(s.QuantityOnHand) AS OnHand
INTO #slot
FROM inventory.Stock s
JOIN master.Locations loc ON loc.Id = s.LocationId
JOIN master.Products p ON p.Id = s.ProductId
JOIN master.Owners o ON o.Id = s.OwnerId
LEFT JOIN inventory.Lots lot ON lot.Id = s.LotId
CROSS APPLY (SELECT TOP (1) ip.SerialLegacy FROM master.InventoryPolicies ip
             WHERE ip.SerialLegacy IS NOT NULL AND (ip.OwnerId = s.OwnerId OR ip.OwnerId IS NULL) AND (ip.ProductId = s.ProductId OR ip.ProductId IS NULL)
             ORDER BY CASE WHEN ip.ProductId IS NULL THEN 1 ELSE 0 END, CASE WHEN ip.OwnerId IS NULL THEN 1 ELSE 0 END) pol
WHERE s.QuantityOnHand > 0 AND pol.SerialLegacy = 'Scan' {0}
GROUP BY s.OwnerId, o.Code, s.ProductId, p.Code, p.Name, s.LocationId, loc.Code, s.LotId, lot.LotNumber;
SELECT CAST(x.StockBin AS UNIQUEIDENTIFIER) AS StockId, x.OwnerId, x.OwnerCode, x.ProductId, x.ProductCode, x.ProductName,
       x.LocationId, x.LocationCode, x.LotId, x.LotNumber, x.OnHand,
       (SELECT COUNT(*) FROM inventory.SerialNumbers sn
        WHERE sn.CurrentLocationId = x.LocationId AND sn.ProductId = x.ProductId AND sn.OwnerId = x.OwnerId
          AND (sn.LotId = x.LotId OR (sn.LotId IS NULL AND x.LotId IS NULL)) AND sn.Status = 'InStock') AS Registered
FROM #slot x {1};
DROP TABLE #slot;";

    public async Task<IReadOnlyList<SerialSlotRow>> ListSlotsAsync(Guid warehouseId, string? q, CancellationToken ct = default)
    {
        var where = @"AND loc.WarehouseId = @wh
  AND (s.OwnerId IN (SELECT OwnerId FROM master.InventoryPolicies WHERE SerialLegacy = 'Scan' AND OwnerId IS NOT NULL AND ProductId IS NULL)
       OR s.ProductId IN (SELECT ProductId FROM master.InventoryPolicies WHERE SerialLegacy = 'Scan' AND ProductId IS NOT NULL)
       OR EXISTS (SELECT 1 FROM master.InventoryPolicies WHERE SerialLegacy = 'Scan' AND OwnerId IS NULL AND ProductId IS NULL))
  AND (@q IS NULL OR p.Code LIKE @q + '%' OR loc.Code LIKE @q + '%' OR o.Code LIKE @q + '%' OR lot.LotNumber LIKE @q + '%')";
        var sql = string.Format(SlotSql, where, "ORDER BY x.LocationCode, x.ProductCode, x.LotNumber");
        return (await _db.QueryAsync<SerialSlotRow>(Cmd(sql, new { wh = warehouseId, q = string.IsNullOrWhiteSpace(q) ? null : q.Trim() }, ct))).AsList();
    }

    public async Task<SerialSlotRow?> GetSlotAsync(Guid stockId, CancellationToken ct = default)
    {
        var where = @"AND EXISTS (SELECT 1 FROM inventory.Stock k WHERE k.Id = @id AND k.OwnerId = s.OwnerId AND k.ProductId = s.ProductId
                  AND k.LocationId = s.LocationId AND (k.LotId = s.LotId OR (k.LotId IS NULL AND s.LotId IS NULL)))
  AND s.LocationId = (SELECT LocationId FROM inventory.Stock WHERE Id = @id)";
        return await _db.QueryFirstOrDefaultAsync<SerialSlotRow>(Cmd(string.Format(SlotSql, where, ""), new { id = stockId }, ct));
    }

    private const string SlotFilter = @"sn.CurrentLocationId = @loc AND sn.ProductId = @p AND sn.OwnerId = @o
  AND (sn.LotId = @lot OR (sn.LotId IS NULL AND @lot IS NULL)) AND sn.Status = 'InStock'";

    private static object Args(SerialSlotRow s, object? extra = null)
    {
        var d = new DynamicParameters(new { loc = s.LocationId, p = s.ProductId, o = s.OwnerId, lot = s.LotId, sid = s.StockId });
        if (extra is not null) d.AddDynamicParams(extra);
        return d;
    }

    public async Task<IReadOnlyList<SerialSlotSerial>> ListSerialsAsync(SerialSlotRow slot, CancellationToken ct = default) =>
        (await _db.QueryAsync<SerialSlotSerial>(Cmd(@"
SELECT TOP (5000) sn.SerialNo, sn.CreatedAt AS [At], u.FullName AS [By],
       CAST(CASE WHEN sn.ReceivedVia = 'Import' AND NOT EXISTS (SELECT 1 FROM inventory.SerialMovements mv WHERE mv.SerialId = sn.Id AND mv.Action <> 'Adjust')
                 THEN 1 ELSE 0 END AS BIT) AS Removable
FROM inventory.SerialNumbers sn LEFT JOIN security.Users u ON u.Id = sn.CreatedBy
WHERE " + SlotFilter + " ORDER BY sn.CreatedAt DESC, sn.SerialNo;", Args(slot), ct))).AsList();

    public async Task<SerialScanResult> RegisterAsync(SerialSlotRow slot, IReadOnlyList<SerialIn> serials, string? deviceId, Guid? userId,
        CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(serials.Select(x => x.SerialNo));
        using var grid = await _db.QueryMultipleAsync(Cmd(@"
SET XACT_ABORT ON; SET NOCOUNT ON;
BEGIN TRAN;
CREATE TABLE #in (SerialNo NVARCHAR(100) COLLATE DATABASE_DEFAULT NOT NULL PRIMARY KEY, Seq INT NOT NULL, Done BIT NOT NULL DEFAULT 0,
                  Err NVARCHAR(200) NULL, SerialId UNIQUEIDENTIFIER NULL);
INSERT #in (SerialNo, Seq) SELECT j.value, MIN(CAST(j.[key] AS INT)) FROM OPENJSON(@json) j GROUP BY j.value;
-- already registered here = no-op; anywhere else / other status = error
UPDATE i SET Done = CASE WHEN s.Status = 'InStock' AND s.CurrentLocationId = @loc AND (s.LotId = @lot OR (s.LotId IS NULL AND @lot IS NULL)) THEN 1 ELSE 0 END,
             Err = CASE WHEN s.Status = 'InStock' AND s.CurrentLocationId = @loc AND (s.LotId = @lot OR (s.LotId IS NULL AND @lot IS NULL)) THEN NULL
                        ELSE N'มีในระบบแล้ว (สถานะ ' + s.Status + ISNULL(N' · ช่อง ' + l.Code, N'') + N')' END
FROM #in i
JOIN inventory.SerialNumbers s WITH (UPDLOCK, HOLDLOCK) ON s.OwnerId = @o AND s.ProductId = @p AND s.SerialNo = i.SerialNo
LEFT JOIN master.Locations l ON l.Id = s.CurrentLocationId;
UPDATE i SET Err = N'ยิงแล้วในใบรับ ' + ISNULL(h.ReceivingNumber, N'ที่ยังไม่โพสต์')
FROM #in i
JOIN inbound.ReceivingSerialDrafts d ON d.OwnerId = @o AND d.ProductId = @p AND d.SerialNo = i.SerialNo
LEFT JOIN inbound.ReceivingHeaders h ON h.Id = d.ReceiptKey
WHERE i.Done = 0 AND i.Err IS NULL;
DECLARE @onHand DECIMAL(18,4) = (SELECT SUM(QuantityOnHand) FROM inventory.Stock WITH (UPDLOCK, HOLDLOCK)
    WHERE LocationId = @loc AND ProductId = @p AND OwnerId = @o AND (LotId = @lot OR (LotId IS NULL AND @lot IS NULL)));
DECLARE @have INT = (SELECT COUNT(*) FROM inventory.SerialNumbers sn WITH (UPDLOCK, HOLDLOCK) WHERE " + SlotFilter + @");
DECLARE @room INT = CASE WHEN ISNULL(@onHand, 0) - @have < 0 THEN 0 ELSE CAST(FLOOR(ISNULL(@onHand, 0) - @have) AS INT) END;
WITH n AS (SELECT SerialNo, ROW_NUMBER() OVER (ORDER BY Seq) rn FROM #in WHERE Done = 0 AND Err IS NULL)
UPDATE i SET Err = N'เกินยอดคงเหลือในช่องนี้ (' + CAST(CAST(ISNULL(@onHand, 0) AS INT) AS NVARCHAR(20)) + N')'
FROM #in i JOIN n ON n.SerialNo = i.SerialNo WHERE n.rn > @room;
UPDATE #in SET SerialId = NEWID() WHERE Done = 0 AND Err IS NULL;
INSERT inventory.SerialNumbers (Id, OwnerId, ProductId, SerialNo, Status, CycleNo, LotId, CurrentLocationId, ReceivedVia, CreatedBy)
SELECT SerialId, @o, @p, SerialNo, 'InStock', 1, @lot, @loc, 'Import', @u FROM #in WHERE SerialId IS NOT NULL;
INSERT inventory.SerialMovements (SerialId, CycleNo, Action, FromStatus, ToStatus, RefType, RefId, LocationId, UserId, DeviceId, Reason)
SELECT SerialId, 1, 'Adjust', NULL, 'InStock', 'SerialRegister', @sid, @loc, @u, @dev, N'ลงทะเบียน Serial ของเดิม' FROM #in WHERE SerialId IS NOT NULL;
COMMIT;
SELECT (SELECT COUNT(*) FROM #in WHERE SerialId IS NOT NULL) AS Saved, (SELECT COUNT(*) FROM #in WHERE Done = 1) AS Already,
       (SELECT COUNT(*) FROM inventory.SerialNumbers sn WHERE " + SlotFilter + @") AS [Count];
SELECT SerialNo, Err AS Error FROM #in WHERE Err IS NOT NULL ORDER BY Seq;",
            Args(slot, new { json, u = userId, dev = deviceId }), ct));
        var r = await grid.ReadFirstAsync<SerialScanResult>();
        r.Rejected = (await grid.ReadAsync<(string SerialNo, string Error)>()).Select(x => new SerialReject(x.SerialNo, x.Error)).ToList();
        return r;
    }

    public Task<int> RemoveAsync(SerialSlotRow slot, IReadOnlyList<string>? serials, CancellationToken ct = default) =>
        _db.ExecuteScalarAsync<int>(Cmd(@"
SET XACT_ABORT ON; SET NOCOUNT ON;
BEGIN TRAN;
SELECT sn.Id INTO #del FROM inventory.SerialNumbers sn WITH (UPDLOCK, HOLDLOCK)
WHERE " + SlotFilter + @" AND sn.ReceivedVia = 'Import'
  AND (@json IS NULL OR sn.SerialNo IN (SELECT value FROM OPENJSON(@json)))
  AND NOT EXISTS (SELECT 1 FROM inventory.SerialMovements mv WHERE mv.SerialId = sn.Id AND mv.Action <> 'Adjust');
DELETE mv FROM inventory.SerialMovements mv JOIN #del d ON d.Id = mv.SerialId;
DELETE sn FROM inventory.SerialNumbers sn JOIN #del d ON d.Id = sn.Id;
COMMIT;
SELECT COUNT(*) FROM #del;", Args(slot, new { json = serials is null ? null : JsonSerializer.Serialize(serials) }), ct));
}
