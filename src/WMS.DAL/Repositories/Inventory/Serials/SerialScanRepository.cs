using System.Data;
using System.Text.Json;
using Dapper;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Inventory.Serials;

// Serial scans saved on the server per scan (Nut007 2026-12-18: 1,000 serials must survive a timeout / device swap).
// Receive: inbound.ReceivingSerialDrafts until the receipt posts, then one set-based confirm.
// Pick: outbound.PickTaskLineSerials, serial reserved (Status 'Picked') at scan time.
// Every write is idempotent: re-sending the same serial for the same line is a no-op that returns the current count.

public sealed record SerialIn(string SerialNo, string? Warning = null);
public sealed record SerialReject(string SerialNo, string Error);

public sealed class SerialScanResult
{
    public int Saved { get; set; }                     // new rows written by this call
    public int Already { get; set; }                   // already on this line (re-send)
    public int Count { get; set; }                     // serials on the line now (server truth)
    public List<SerialReject> Rejected { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

public sealed class SerialDraftRow
{
    public Guid LineKey { get; set; }
    public string SerialNo { get; set; } = "";
    public string? Warning { get; set; }
    public DateTime ScannedAt { get; set; }
    public string? ScannedByName { get; set; }
}

public sealed class PickLineInfo
{
    public Guid Id { get; set; }
    public Guid PickTaskId { get; set; }
    public string PickNumber { get; set; } = "";
    public string TaskStatus { get; set; } = "";
    public Guid OwnerId { get; set; }
    public Guid ProductId { get; set; }
    public string ProductCode { get; set; } = "";
    public string? ProductName { get; set; }
    public Guid LocationId { get; set; }
    public string? LocationCode { get; set; }
    public Guid? LotId { get; set; }
    public string? LotNumber { get; set; }
    public decimal ExpectedQuantity { get; set; }
    public int LineNumber { get; set; }
    public int SerialCount { get; set; }
}

public sealed class PickSerialRow
{
    public Guid PickTaskLineId { get; set; }
    public Guid SerialId { get; set; }
    public string SerialNo { get; set; } = "";
    public string? Warning { get; set; }
    public DateTime ScannedAt { get; set; }
}

public sealed record ReceiveConfirmLine(Guid LineKey, int LineNumber);

public sealed class ReceiptLineInfo
{
    public Guid HeaderId { get; set; }
    public string ReceivingNumber { get; set; } = "";
    public string Status { get; set; } = "";
    public Guid OwnerId { get; set; }
    public Guid ProductId { get; set; }
    public string ProductCode { get; set; } = "";
    public string? ProductName { get; set; }
    public Guid LineKey { get; set; }
    public int LineNumber { get; set; }
    public decimal ReceivedQuantity { get; set; }
    public string? LocationCode { get; set; }
}

public interface ISerialScanRepository
{
    // ---- receive ----
    Task<IReadOnlyList<ReceiptLineInfo>> GetReceiptLinesAsync(Guid receiptId, CancellationToken ct = default);
    Task<Guid?> FindDraftReceiptAsync(string receivingNumber, CancellationToken ct = default);
    Task<SerialScanResult> AddReceiveDraftsAsync(Guid receiptKey, Guid lineKey, Guid ownerId, Guid productId,
        IReadOnlyList<SerialIn> serials, string? deviceId, Guid? userId, CancellationToken ct = default);
    Task<int> RemoveReceiveDraftsAsync(Guid receiptKey, Guid lineKey, IReadOnlyList<string>? serials, CancellationToken ct = default);
    Task<IReadOnlyList<SerialDraftRow>> ListReceiveDraftsAsync(Guid receiptKey, Guid? lineKey, CancellationToken ct = default);
    Task<IReadOnlyDictionary<Guid, int>> CountReceiveDraftsAsync(Guid receiptKey, CancellationToken ct = default);
    Task DiscardReceiptAsync(Guid receiptKey, CancellationToken ct = default);
    // Drafts of lines that are no longer on the receipt (line deleted / product changed).
    Task<int> PruneReceiptAsync(Guid receiptKey, IReadOnlyList<(Guid LineKey, Guid ProductId)> keep, CancellationToken ct = default);
    // Post: drafts -> SerialNumbers InStock (new, or a shipped/returned serial coming back = next cycle) +
    // ReceivingLineSerials + SerialMovements(Receive). Runs inside the caller's TransactionScope.
    Task<int> ConfirmReceiveAsync(Guid receiptKey, Guid postedHeaderId, string receivingNumber,
        IReadOnlyList<ReceiveConfirmLine> lines, Guid? userId, CancellationToken ct = default);
    Task<IReadOnlyList<SerialDraftRow>> ListPostedReceiveAsync(Guid headerId, CancellationToken ct = default);

    // ---- pick ----
    Task<PickLineInfo?> GetPickLineAsync(Guid pickTaskLineId, CancellationToken ct = default);
    Task<IReadOnlyList<PickLineInfo>> GetPickLinesAsync(Guid pickTaskId, CancellationToken ct = default);
    // Every line of a pick job (wave): IX_PickTasks_Wave + IX_PickTaskLines_Task.
    Task<IReadOnlyList<PickLineInfo>> GetPickLinesByWaveAsync(Guid waveId, CancellationToken ct = default);
    // legacyExempt: units on hand before serials were required may carry serials never received -> warn + register.
    Task<SerialScanResult> AddPickAsync(PickLineInfo line, IReadOnlyList<SerialIn> serials, string check, bool checkLocation,
        bool checkLot, bool legacyExempt, string? deviceId, Guid? userId, CancellationToken ct = default);
    Task<int> RemovePickAsync(Guid pickTaskLineId, IReadOnlyList<string>? serials, Guid? userId, CancellationToken ct = default);
    Task<IReadOnlyList<PickSerialRow>> ListPickAsync(Guid pickTaskId, CancellationToken ct = default);
    // Pick task cancelled: release every live serial of the task back to InStock.
    Task<int> ReleasePickTaskAsync(Guid pickTaskId, Guid? userId, CancellationToken ct = default);
    // Serial picked (live) for this sales order? Pack station accepts only those when pick scanned serials.
    Task<bool> IsPickedForOrderAsync(Guid salesOrderId, Guid serialId, CancellationToken ct = default);
    Task<int> CountPickedForOrderAsync(Guid salesOrderId, Guid productId, CancellationToken ct = default);
    Task MarkPickPackedAsync(Guid serialId, CancellationToken ct = default);
    // Returns 1 when the serial had been picked for an order (so unpacking puts it back to Picked, not InStock).
    Task<int> UnmarkPickPackedAsync(Guid serialId, CancellationToken ct = default);
}

public interface ISerialScanRepositoryFactory
{
    ISerialScanRepository For(Guid tenantId);
}

public sealed class SerialScanRepositoryFactory : ISerialScanRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public SerialScanRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public ISerialScanRepository For(Guid tenantId) => new SerialScanRepository(_cf.CreateConnection(tenantId));
}

internal sealed class SerialScanRepository : ISerialScanRepository
{
    private readonly IDbConnection _db;
    public SerialScanRepository(IDbConnection db) => _db = db;

    private static string Json(IEnumerable<SerialIn> s) =>
        JsonSerializer.Serialize(s.Select(x => new { s = x.SerialNo, w = x.Warning }));

    private CommandDefinition Cmd(string sql, object args, CancellationToken ct) => new(sql, args, commandTimeout: 120, cancellationToken: ct);

    // Lines by header: UX_ReceivingLines_Header_LineNumber.
    public async Task<IReadOnlyList<ReceiptLineInfo>> GetReceiptLinesAsync(Guid receiptId, CancellationToken ct = default) =>
        (await _db.QueryAsync<ReceiptLineInfo>(Cmd(@"
SELECT h.Id AS HeaderId, h.ReceivingNumber, h.Status, rl.OwnerId, rl.ProductId, p.Code AS ProductCode, p.Name AS ProductName,
       COALESCE(rl.LineKey, rl.Id) AS LineKey, rl.LineNumber, rl.ReceivedQuantity, loc.Code AS LocationCode
FROM inbound.ReceivingHeaders h
JOIN inbound.ReceivingLines rl ON rl.ReceivingHeaderId = h.Id
JOIN master.Products p ON p.Id = rl.ProductId
LEFT JOIN master.Locations loc ON loc.Id = rl.LocationId
WHERE h.Id = @receiptId ORDER BY rl.LineNumber;", new { receiptId }, ct))).AsList();

    public Task<Guid?> FindDraftReceiptAsync(string receivingNumber, CancellationToken ct = default) =>
        _db.ExecuteScalarAsync<Guid?>(Cmd("SELECT Id FROM inbound.ReceivingHeaders WHERE ReceivingNumber = @n AND Status = 'Draft';",
            new { n = new DbString { Value = receivingNumber.Trim(), IsAnsi = true, Length = 50 } }, ct));

    // One round trip for the whole batch. Seeks: PK drafts (same line), UX_ReceivingSerialDrafts_Serial (other line /
    // receipt), UX_SerialNumbers_Owner_Product_Serial (already in stock).
    public async Task<SerialScanResult> AddReceiveDraftsAsync(Guid receiptKey, Guid lineKey, Guid ownerId, Guid productId,
        IReadOnlyList<SerialIn> serials, string? deviceId, Guid? userId, CancellationToken ct = default)
    {
        using var grid = await _db.QueryMultipleAsync(Cmd(@"
SET NOCOUNT ON; SET XACT_ABORT ON;
CREATE TABLE #in (SerialNo NVARCHAR(100) NOT NULL PRIMARY KEY, Warning NVARCHAR(200) NULL, Err NVARCHAR(200) NULL, Done BIT NOT NULL DEFAULT 0);
INSERT #in (SerialNo, Warning)
SELECT j.s, MAX(j.w) FROM OPENJSON(@json) WITH (s NVARCHAR(100) '$.s', w NVARCHAR(200) '$.w') j GROUP BY j.s;

BEGIN TRAN;
UPDATE i SET Done = 1 FROM #in i
JOIN inbound.ReceivingSerialDrafts d WITH (UPDLOCK, HOLDLOCK) ON d.ReceiptKey = @receiptKey AND d.LineKey = @lineKey AND d.SerialNo = i.SerialNo;

UPDATE i SET Err = N'ยิงแล้วในใบรับ ' + COALESCE(h.ReceivingNumber, N'อื่น') + CASE WHEN d.ReceiptKey = @receiptKey THEN N' (คนละบรรทัด)' ELSE N'' END
FROM #in i
JOIN inbound.ReceivingSerialDrafts d WITH (UPDLOCK, HOLDLOCK) ON d.OwnerId = @ownerId AND d.ProductId = @productId AND d.SerialNo = i.SerialNo
LEFT JOIN inbound.ReceivingHeaders h ON h.Id = d.ReceiptKey
WHERE i.Done = 0;

UPDATE i SET
    Err = CASE WHEN s.Status IN ('Shipped','Returned') THEN NULL ELSE N'มีในสต็อกแล้ว (สถานะ ' + s.Status + N')' END,
    Warning = CASE WHEN s.Status IN ('Shipped','Returned') THEN N'เคยส่งออกแล้ว รับกลับเป็นรอบที่ ' + CAST(s.CycleNo + 1 AS NVARCHAR(10)) ELSE i.Warning END
FROM #in i
JOIN inventory.SerialNumbers s ON s.OwnerId = @ownerId AND s.ProductId = @productId AND s.SerialNo = i.SerialNo
WHERE i.Done = 0 AND i.Err IS NULL;

INSERT inbound.ReceivingSerialDrafts (ReceiptKey, LineKey, SerialNo, OwnerId, ProductId, DeviceId, Warning, ScannedBy)
SELECT @receiptKey, @lineKey, i.SerialNo, @ownerId, @productId, @deviceId, i.Warning, @userId
FROM #in i WHERE i.Done = 0 AND i.Err IS NULL;
DECLARE @saved INT = @@ROWCOUNT;
COMMIT;

SELECT @saved AS Saved, (SELECT COUNT(*) FROM #in WHERE Done = 1) AS Already,
       (SELECT COUNT(*) FROM inbound.ReceivingSerialDrafts WHERE ReceiptKey = @receiptKey AND LineKey = @lineKey) AS [Count];
SELECT SerialNo, Err FROM #in WHERE Err IS NOT NULL;
SELECT SerialNo + N': ' + Warning FROM #in WHERE Done = 0 AND Err IS NULL AND Warning IS NOT NULL;",
            new { json = Json(serials), receiptKey, lineKey, ownerId, productId, deviceId, userId }, ct));
        var r = await grid.ReadSingleAsync<SerialScanResult>();
        r.Rejected = (await grid.ReadAsync<(string SerialNo, string Err)>()).Select(x => new SerialReject(x.SerialNo, x.Err)).ToList();
        r.Warnings = (await grid.ReadAsync<string>()).ToList();
        return r;
    }

    public Task<int> RemoveReceiveDraftsAsync(Guid receiptKey, Guid lineKey, IReadOnlyList<string>? serials, CancellationToken ct = default) =>
        serials is null
            ? _db.ExecuteAsync(Cmd("DELETE inbound.ReceivingSerialDrafts WHERE ReceiptKey = @receiptKey AND LineKey = @lineKey;",
                new { receiptKey, lineKey }, ct))
            : _db.ExecuteAsync(Cmd(@"DELETE d FROM inbound.ReceivingSerialDrafts d
JOIN OPENJSON(@json) WITH (s NVARCHAR(100) '$') j ON j.s = d.SerialNo
WHERE d.ReceiptKey = @receiptKey AND d.LineKey = @lineKey;", new { receiptKey, lineKey, json = JsonSerializer.Serialize(serials) }, ct));

    public async Task<IReadOnlyList<SerialDraftRow>> ListReceiveDraftsAsync(Guid receiptKey, Guid? lineKey, CancellationToken ct = default) =>
        (await _db.QueryAsync<SerialDraftRow>(Cmd(@"
SELECT d.LineKey, d.SerialNo, d.Warning, d.ScannedAt, COALESCE(u.FullName, u.Email) AS ScannedByName
FROM inbound.ReceivingSerialDrafts d LEFT JOIN security.Users u ON u.Id = d.ScannedBy
WHERE d.ReceiptKey = @receiptKey AND (@lineKey IS NULL OR d.LineKey = @lineKey)
ORDER BY d.ScannedAt DESC, d.SerialNo;", new { receiptKey, lineKey }, ct))).AsList();

    public async Task<IReadOnlyDictionary<Guid, int>> CountReceiveDraftsAsync(Guid receiptKey, CancellationToken ct = default) =>
        (await _db.QueryAsync<(Guid LineKey, int N)>(Cmd(
            "SELECT LineKey, COUNT(*) FROM inbound.ReceivingSerialDrafts WHERE ReceiptKey = @receiptKey GROUP BY LineKey;",
            new { receiptKey }, ct))).ToDictionary(x => x.LineKey, x => x.N);

    public Task DiscardReceiptAsync(Guid receiptKey, CancellationToken ct = default) =>
        _db.ExecuteAsync(Cmd("DELETE inbound.ReceivingSerialDrafts WHERE ReceiptKey = @receiptKey;", new { receiptKey }, ct));

    public Task<int> PruneReceiptAsync(Guid receiptKey, IReadOnlyList<(Guid LineKey, Guid ProductId)> keep, CancellationToken ct = default) =>
        _db.ExecuteAsync(Cmd(@"
DELETE d FROM inbound.ReceivingSerialDrafts d
WHERE d.ReceiptKey = @receiptKey AND NOT EXISTS (
    SELECT 1 FROM OPENJSON(@json) WITH (k UNIQUEIDENTIFIER '$.k', p UNIQUEIDENTIFIER '$.p') j WHERE j.k = d.LineKey AND j.p = d.ProductId);",
            new { receiptKey, json = JsonSerializer.Serialize(keep.Select(k => new { k = k.LineKey, p = k.ProductId })) }, ct));

    // Set-based for thousands of rows: one MERGE-style upsert, one insert per link table, one delete.
    public Task<int> ConfirmReceiveAsync(Guid receiptKey, Guid postedHeaderId, string receivingNumber,
        IReadOnlyList<ReceiveConfirmLine> lines, Guid? userId, CancellationToken ct = default) =>
        _db.ExecuteScalarAsync<int>(Cmd(@"
SET NOCOUNT ON; SET XACT_ABORT ON;
CREATE TABLE #map (LineKey UNIQUEIDENTIFIER NOT NULL PRIMARY KEY, LineNumber INT NOT NULL);
INSERT #map SELECT k, n FROM OPENJSON(@json) WITH (k UNIQUEIDENTIFIER '$.k', n INT '$.n');

UPDATE rl SET LineKey = m.LineKey FROM inbound.ReceivingLines rl JOIN #map m ON m.LineNumber = rl.LineNumber
WHERE rl.ReceivingHeaderId = @postedHeaderId;

CREATE TABLE #d (SerialNo NVARCHAR(100) NOT NULL, OwnerId UNIQUEIDENTIFIER NOT NULL, ProductId UNIQUEIDENTIFIER NOT NULL,
    LineId UNIQUEIDENTIFIER NOT NULL, LocationId UNIQUEIDENTIFIER NULL, LotId UNIQUEIDENTIFIER NULL, ScannedBy UNIQUEIDENTIFIER NULL,
    ScannedAt DATETIME2 NOT NULL, SerialId UNIQUEIDENTIFIER NULL, FromStatus VARCHAR(12) NULL, CycleNo INT NULL,
    PRIMARY KEY (OwnerId, ProductId, SerialNo));
INSERT #d (SerialNo, OwnerId, ProductId, LineId, LocationId, LotId, ScannedBy, ScannedAt)
SELECT d.SerialNo, d.OwnerId, d.ProductId, rl.Id, rl.LocationId, rl.LotId, d.ScannedBy, d.ScannedAt
FROM inbound.ReceivingSerialDrafts d
JOIN #map m ON m.LineKey = d.LineKey
JOIN inbound.ReceivingLines rl ON rl.ReceivingHeaderId = @postedHeaderId AND rl.LineNumber = m.LineNumber
WHERE d.ReceiptKey = @receiptKey;

UPDATE x SET SerialId = s.Id, FromStatus = s.Status, CycleNo = s.CycleNo + 1
FROM #d x JOIN inventory.SerialNumbers s WITH (UPDLOCK, HOLDLOCK)
  ON s.OwnerId = x.OwnerId AND s.ProductId = x.ProductId AND s.SerialNo = x.SerialNo;
IF EXISTS (SELECT 1 FROM #d WHERE FromStatus IS NOT NULL AND FromStatus NOT IN ('Shipped','Returned'))
    THROW 50110, N'มี Serial ที่อยู่ในสต็อกแล้ว ตรวจรายการ Serial อีกครั้ง', 1;

UPDATE s SET Status = 'InStock', CycleNo = x.CycleNo, CurrentLocationId = x.LocationId, LotId = x.LotId, CurrentCartonId = NULL,
    ReceivedVia = 'Receive', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = s.Version + 1
FROM inventory.SerialNumbers s JOIN #d x ON x.SerialId = s.Id;

UPDATE #d SET SerialId = NEWID(), CycleNo = 1 WHERE SerialId IS NULL AND FromStatus IS NULL;
INSERT inventory.SerialNumbers (Id, OwnerId, ProductId, SerialNo, Status, CycleNo, LotId, CurrentLocationId, ReceivedVia, CreatedBy)
SELECT x.SerialId, x.OwnerId, x.ProductId, x.SerialNo, 'InStock', 1, x.LotId, x.LocationId, 'Receive', @userId
FROM #d x WHERE x.FromStatus IS NULL;

INSERT inbound.ReceivingLineSerials (ReceivingLineId, SerialId, CycleNo, ScannedBy, ScannedAt)
SELECT x.LineId, x.SerialId, x.CycleNo, x.ScannedBy, x.ScannedAt FROM #d x;

INSERT inventory.SerialMovements (SerialId, CycleNo, Action, FromStatus, ToStatus, RefType, RefId, RefNumber, LocationId, UserId)
SELECT x.SerialId, x.CycleNo, 'Receive', x.FromStatus, 'InStock', 'ReceivingLine', x.LineId, @receivingNumber, x.LocationId, @userId FROM #d x;

DELETE inbound.ReceivingSerialDrafts WHERE ReceiptKey = @receiptKey;
SELECT COUNT(*) FROM #d;",
            new
            {
                receiptKey, postedHeaderId, receivingNumber, userId,
                json = JsonSerializer.Serialize(lines.Select(l => new { k = l.LineKey, n = l.LineNumber })),
            }, ct));

    public async Task<IReadOnlyList<SerialDraftRow>> ListPostedReceiveAsync(Guid headerId, CancellationToken ct = default) =>
        (await _db.QueryAsync<SerialDraftRow>(Cmd(@"
SELECT COALESCE(rl.LineKey, rl.Id) AS LineKey, s.SerialNo, CAST(NULL AS NVARCHAR(200)) AS Warning, ls.ScannedAt,
       COALESCE(u.FullName, u.Email) AS ScannedByName
FROM inbound.ReceivingLines rl
JOIN inbound.ReceivingLineSerials ls ON ls.ReceivingLineId = rl.Id
JOIN inventory.SerialNumbers s ON s.Id = ls.SerialId
LEFT JOIN security.Users u ON u.Id = ls.ScannedBy
WHERE rl.ReceivingHeaderId = @headerId
ORDER BY rl.LineNumber, ls.ScannedAt DESC;", new { headerId }, ct))).AsList();

    // ---------------- pick ----------------

    private const string PickLineSelect = @"
SELECT l.Id, l.PickTaskId, t.PickNumber, t.Status AS TaskStatus, l.OwnerId, l.ProductId, p.Code AS ProductCode, p.Name AS ProductName,
       l.LocationId, loc.Code AS LocationCode, l.LotId, lot.LotNumber, l.ExpectedQuantity, l.LineNumber,
       (SELECT COUNT(*) FROM outbound.PickTaskLineSerials ps WHERE ps.PickTaskLineId = l.Id AND ps.Status <> 'Removed') AS SerialCount
FROM outbound.PickTaskLines l
JOIN outbound.PickTasks t ON t.Id = l.PickTaskId
JOIN master.Products p ON p.Id = l.ProductId
LEFT JOIN master.Locations loc ON loc.Id = l.LocationId
LEFT JOIN inventory.Lots lot ON lot.Id = l.LotId";

    public Task<PickLineInfo?> GetPickLineAsync(Guid pickTaskLineId, CancellationToken ct = default) =>
        _db.QueryFirstOrDefaultAsync<PickLineInfo?>(Cmd(PickLineSelect + " WHERE l.Id = @pickTaskLineId;", new { pickTaskLineId }, ct));

    public async Task<IReadOnlyList<PickLineInfo>> GetPickLinesByWaveAsync(Guid waveId, CancellationToken ct = default) =>
        (await _db.QueryAsync<PickLineInfo>(Cmd(PickLineSelect + " WHERE t.WaveId = @waveId AND t.Status <> 'Cancelled';",
            new { waveId }, ct))).AsList();

    public async Task<IReadOnlyList<PickLineInfo>> GetPickLinesAsync(Guid pickTaskId, CancellationToken ct = default) =>
        (await _db.QueryAsync<PickLineInfo>(Cmd(PickLineSelect + " WHERE l.PickTaskId = @pickTaskId ORDER BY l.LineNumber;",
            new { pickTaskId }, ct))).AsList();

    // check: None = any serial (registered when unknown), Warn = unknown / not in stock allowed with a warning,
    // Strict = must be InStock (and at the picked location / reserved lot when set).
    public async Task<SerialScanResult> AddPickAsync(PickLineInfo line, IReadOnlyList<SerialIn> serials, string check, bool checkLocation,
        bool checkLot, bool legacyExempt, string? deviceId, Guid? userId, CancellationToken ct = default)
    {
        using var grid = await _db.QueryMultipleAsync(Cmd(@"
SET NOCOUNT ON; SET XACT_ABORT ON;
CREATE TABLE #in (SerialNo NVARCHAR(100) NOT NULL PRIMARY KEY, SerialId UNIQUEIDENTIFIER NULL, Status VARCHAR(12) NULL,
    CycleNo INT NULL, Warning NVARCHAR(200) NULL, Err NVARCHAR(200) NULL, Done BIT NOT NULL DEFAULT 0, Seq INT NOT NULL);
INSERT #in (SerialNo, Seq) SELECT j.s, MIN(CAST(j.[key] AS INT)) FROM OPENJSON(@json) j0
CROSS APPLY (SELECT j0.[key], JSON_VALUE(j0.value, '$.s') AS s) j GROUP BY j.s;

BEGIN TRAN;
UPDATE i SET SerialId = s.Id, Status = s.Status, CycleNo = s.CycleNo,
    Err = CASE
        WHEN ps.PickTaskLineId = @lineId THEN NULL
        WHEN ps.PickTaskLineId IS NOT NULL THEN N'ถูกหยิบไปแล้วในงานหยิบอื่น'
        WHEN s.Status IN ('Packed','Allocated') THEN N'Serial สถานะ ' + s.Status + N' หยิบไม่ได้'
        WHEN s.Status IN ('Blocked','Scrapped','Quarantine') THEN N'Serial ถูกระงับ (' + s.Status + N')'
        WHEN @check = 'Strict' AND s.Status <> 'InStock' THEN N'Serial ไม่อยู่ในสต็อก (สถานะ ' + s.Status + N')'
        WHEN @check = 'Strict' AND @checkLocation = 1 AND (s.CurrentLocationId IS NULL OR s.CurrentLocationId <> @locationId)
            THEN N'Serial ไม่ได้อยู่ที่ตำแหน่ง ' + COALESCE(@locationCode, N'ที่หยิบ')
        WHEN @check = 'Strict' AND @checkLot = 1 AND @lotId IS NOT NULL AND (s.LotId IS NULL OR s.LotId <> @lotId)
            THEN N'Serial อยู่คนละ Lot กับที่จองไว้'
        ELSE NULL END,
    Done = CASE WHEN ps.PickTaskLineId = @lineId THEN 1 ELSE 0 END,
    Warning = CASE
        WHEN @check = 'Warn' AND s.Status <> 'InStock' THEN N'ไม่อยู่ในสต็อก (สถานะ ' + s.Status + N')'
        WHEN @check = 'Warn' AND @checkLocation = 1 AND (s.CurrentLocationId IS NULL OR s.CurrentLocationId <> @locationId) THEN N'คนละตำแหน่ง'
        ELSE NULL END
FROM #in i
JOIN inventory.SerialNumbers s WITH (UPDLOCK, HOLDLOCK) ON s.OwnerId = @ownerId AND s.ProductId = @productId AND s.SerialNo = i.SerialNo
LEFT JOIN outbound.PickTaskLineSerials ps ON ps.SerialId = s.Id AND ps.Status = 'Picked';

UPDATE #in SET Err = N'ไม่พบ Serial นี้ในของที่รับเข้า' WHERE SerialId IS NULL AND @check = 'Strict' AND @legacy = 0;
UPDATE #in SET Warning = N'ของเดิมก่อนเปิด Serial · ลงทะเบียนให้แล้ว' WHERE SerialId IS NULL AND @check = 'Strict' AND @legacy = 1;
UPDATE #in SET Warning = N'ไม่เคยรับเข้า' WHERE SerialId IS NULL AND @check = 'Warn';

-- quantity cap: never more serials than the line expects
DECLARE @have INT = (SELECT COUNT(*) FROM outbound.PickTaskLineSerials WITH (UPDLOCK, HOLDLOCK) WHERE PickTaskLineId = @lineId AND Status <> 'Removed');
DECLARE @room INT = CAST(@expected AS INT) - @have;
WITH n AS (SELECT SerialNo, ROW_NUMBER() OVER (ORDER BY Seq) rn FROM #in WHERE Done = 0 AND Err IS NULL)
UPDATE i SET Err = N'เกินจำนวนที่ต้องหยิบ (' + CAST(CAST(@expected AS INT) AS NVARCHAR(10)) + N')'
FROM #in i JOIN n ON n.SerialNo = i.SerialNo WHERE n.rn > @room;

-- unknown serial allowed (None / Warn): register it now as picked
UPDATE #in SET SerialId = NEWID(), CycleNo = 1 WHERE SerialId IS NULL AND Err IS NULL;
INSERT inventory.SerialNumbers (Id, OwnerId, ProductId, SerialNo, Status, CycleNo, LotId, CurrentLocationId, ReceivedVia, CreatedBy)
SELECT i.SerialId, @ownerId, @productId, i.SerialNo, 'Picked', 1, @lotId, @locationId, 'Pick', @userId
FROM #in i WHERE i.Status IS NULL AND i.Err IS NULL AND i.Done = 0;

UPDATE s SET Status = 'Picked', UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = s.Version + 1
FROM inventory.SerialNumbers s JOIN #in i ON i.SerialId = s.Id WHERE i.Status IS NOT NULL AND i.Err IS NULL AND i.Done = 0;

DELETE ps FROM outbound.PickTaskLineSerials ps JOIN #in i ON i.SerialId = ps.SerialId
WHERE ps.PickTaskLineId = @lineId AND ps.Status = 'Removed' AND i.Err IS NULL AND i.Done = 0;
INSERT outbound.PickTaskLineSerials (PickTaskLineId, SerialId, CycleNo, Status, Warning, DeviceId, ScannedBy)
SELECT @lineId, i.SerialId, i.CycleNo, 'Picked', i.Warning, @deviceId, @userId FROM #in i WHERE i.Err IS NULL AND i.Done = 0;
DECLARE @saved INT = @@ROWCOUNT;

INSERT inventory.SerialMovements (SerialId, CycleNo, Action, FromStatus, ToStatus, RefType, RefId, RefNumber, LocationId, UserId, DeviceId, Reason)
SELECT i.SerialId, i.CycleNo, 'Pick', i.Status, 'Picked', 'PickTaskLine', @lineId, @pickNumber, @locationId, @userId, @deviceId, i.Warning
FROM #in i WHERE i.Err IS NULL AND i.Done = 0;
COMMIT;

SELECT @saved AS Saved, (SELECT COUNT(*) FROM #in WHERE Done = 1) AS Already,
       (SELECT COUNT(*) FROM outbound.PickTaskLineSerials WHERE PickTaskLineId = @lineId AND Status <> 'Removed') AS [Count];
SELECT SerialNo, Err FROM #in WHERE Err IS NOT NULL ORDER BY Seq;
SELECT SerialNo + N': ' + Warning FROM #in WHERE Err IS NULL AND Done = 0 AND Warning IS NOT NULL ORDER BY Seq;",
            new
            {
                json = Json(serials), lineId = line.Id, ownerId = line.OwnerId, productId = line.ProductId, locationId = line.LocationId,
                locationCode = line.LocationCode, lotId = line.LotId, expected = line.ExpectedQuantity, pickNumber = line.PickNumber,
                check, checkLocation, checkLot, legacy = legacyExempt, deviceId, userId,
            }, ct));
        var r = await grid.ReadSingleAsync<SerialScanResult>();
        r.Rejected = (await grid.ReadAsync<(string SerialNo, string Err)>()).Select(x => new SerialReject(x.SerialNo, x.Err)).ToList();
        r.Warnings = (await grid.ReadAsync<string>()).ToList();
        return r;
    }

    private const string ReleaseSql = @"
UPDATE s SET Status = COALESCE(m.FromStatus, 'InStock'),
    UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = s.Version + 1
OUTPUT inserted.Id, inserted.CycleNo, deleted.Status, inserted.Status INTO #rel (SerialId, CycleNo, FromStatus, ToStatus)
FROM inventory.SerialNumbers s
JOIN #x x ON x.SerialId = s.Id
OUTER APPLY (SELECT TOP 1 mv.FromStatus FROM inventory.SerialMovements mv
             WHERE mv.SerialId = s.Id AND mv.Action = 'Pick' AND mv.RefId = x.LineId ORDER BY mv.Id DESC) m;
UPDATE ps SET Status = 'Removed' FROM outbound.PickTaskLineSerials ps JOIN #x x ON x.SerialId = ps.SerialId AND x.LineId = ps.PickTaskLineId;
INSERT inventory.SerialMovements (SerialId, CycleNo, Action, FromStatus, ToStatus, RefType, RefId, UserId)
SELECT r.SerialId, r.CycleNo, 'Unpick', r.FromStatus, r.ToStatus, 'PickTaskLine', x.LineId, @userId FROM #rel r JOIN #x x ON x.SerialId = r.SerialId;
SELECT COUNT(*) FROM #rel;";

    public Task<int> RemovePickAsync(Guid pickTaskLineId, IReadOnlyList<string>? serials, Guid? userId, CancellationToken ct = default) =>
        _db.ExecuteScalarAsync<int>(Cmd(@"
SET NOCOUNT ON; SET XACT_ABORT ON;
CREATE TABLE #x (SerialId UNIQUEIDENTIFIER PRIMARY KEY, LineId UNIQUEIDENTIFIER NOT NULL);
CREATE TABLE #rel (SerialId UNIQUEIDENTIFIER, CycleNo INT, FromStatus VARCHAR(12), ToStatus VARCHAR(12));
INSERT #x SELECT ps.SerialId, ps.PickTaskLineId
FROM outbound.PickTaskLineSerials ps JOIN inventory.SerialNumbers s ON s.Id = ps.SerialId
WHERE ps.PickTaskLineId = @pickTaskLineId AND ps.Status = 'Picked'
  AND (@json IS NULL OR s.SerialNo IN (SELECT value FROM OPENJSON(@json)));
BEGIN TRAN;" + ReleaseSql + " COMMIT;",
            new { pickTaskLineId, userId, json = serials is null ? null : JsonSerializer.Serialize(serials) }, ct));

    public async Task<IReadOnlyList<PickSerialRow>> ListPickAsync(Guid pickTaskId, CancellationToken ct = default) =>
        (await _db.QueryAsync<PickSerialRow>(Cmd(@"
SELECT ps.PickTaskLineId, ps.SerialId, s.SerialNo, ps.Warning, ps.ScannedAt
FROM outbound.PickTaskLines l
JOIN outbound.PickTaskLineSerials ps ON ps.PickTaskLineId = l.Id AND ps.Status <> 'Removed'
JOIN inventory.SerialNumbers s ON s.Id = ps.SerialId
WHERE l.PickTaskId = @pickTaskId
ORDER BY l.LineNumber, ps.ScannedAt DESC;", new { pickTaskId }, ct))).AsList();

    public Task<int> ReleasePickTaskAsync(Guid pickTaskId, Guid? userId, CancellationToken ct = default) =>
        _db.ExecuteScalarAsync<int>(Cmd(@"
SET NOCOUNT ON; SET XACT_ABORT ON;
CREATE TABLE #x (SerialId UNIQUEIDENTIFIER PRIMARY KEY, LineId UNIQUEIDENTIFIER NOT NULL);
CREATE TABLE #rel (SerialId UNIQUEIDENTIFIER, CycleNo INT, FromStatus VARCHAR(12), ToStatus VARCHAR(12));
INSERT #x SELECT ps.SerialId, ps.PickTaskLineId FROM outbound.PickTaskLines l
JOIN outbound.PickTaskLineSerials ps ON ps.PickTaskLineId = l.Id AND ps.Status = 'Picked'
WHERE l.PickTaskId = @pickTaskId;" + ReleaseSql,
            new { pickTaskId, userId }, ct));

    // UX_PickTaskLineSerials_Live seek by SerialId, then up to the task's SO.
    public Task<bool> IsPickedForOrderAsync(Guid salesOrderId, Guid serialId, CancellationToken ct = default) =>
        _db.ExecuteScalarAsync<bool>(Cmd(@"
SELECT CAST(CASE WHEN EXISTS (
    SELECT 1 FROM outbound.PickTaskLineSerials ps
    JOIN outbound.PickTaskLines l ON l.Id = ps.PickTaskLineId
    JOIN outbound.PickTasks t ON t.Id = l.PickTaskId
    WHERE ps.SerialId = @serialId AND ps.Status = 'Picked' AND t.SalesOrderId = @salesOrderId) THEN 1 ELSE 0 END AS BIT);",
            new { salesOrderId, serialId }, ct));

    public Task<int> CountPickedForOrderAsync(Guid salesOrderId, Guid productId, CancellationToken ct = default) =>
        _db.ExecuteScalarAsync<int>(Cmd(@"
SELECT COUNT(*) FROM outbound.PickTasks t
JOIN outbound.PickTaskLines l ON l.PickTaskId = t.Id AND l.ProductId = @productId
JOIN outbound.PickTaskLineSerials ps ON ps.PickTaskLineId = l.Id AND ps.Status IN ('Picked','Packed')
WHERE t.SalesOrderId = @salesOrderId AND t.Status <> 'Cancelled';", new { salesOrderId, productId }, ct));

    public Task MarkPickPackedAsync(Guid serialId, CancellationToken ct = default) =>
        _db.ExecuteAsync(Cmd("UPDATE outbound.PickTaskLineSerials SET Status = 'Packed' WHERE SerialId = @serialId AND Status = 'Picked';",
            new { serialId }, ct));

    public Task<int> UnmarkPickPackedAsync(Guid serialId, CancellationToken ct = default) =>
        _db.ExecuteAsync(Cmd(@"
UPDATE TOP (1) outbound.PickTaskLineSerials SET Status = 'Picked'
WHERE SerialId = @serialId AND Status = 'Packed'
  AND NOT EXISTS (SELECT 1 FROM outbound.PickTaskLineSerials x WHERE x.SerialId = @serialId AND x.Status = 'Picked');",
            new { serialId }, ct));
}
