using System.Data;
using Dapper;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Inventory.Serials;

// Work list of the scan app (/M/Serial): open receipt drafts and open pick jobs of a warehouse, line by line, with the
// serials already scanned. The caller keeps only lines whose SKU scans serials (policy is resolved in the service).
// Index path: IX_ReceivingHeaders_Status (Status, ReceivedAt) / IX_PickWaves_Wh_Created -> IX_PickTasks_Wave;
// serial counts: PK_ReceivingSerialDrafts (ReceiptKey, LineKey) and UX_PickTaskLineSerials_* by PickTaskLineId.
public sealed class MobileSerialLine
{
    public string Kind { get; set; } = "";          // R = receipt draft, W = pick job
    public Guid DocId { get; set; }                 // receipt header / wave
    public string DocNo { get; set; } = "";
    public DateTime DocAt { get; set; }
    public Guid OwnerId { get; set; }
    public string? OwnerCode { get; set; }
    public Guid ProductId { get; set; }
    public decimal Qty { get; set; }
    public int Have { get; set; }
}

public interface IMobileSerialRepository
{
    Task<IReadOnlyList<MobileSerialLine>> ListOpenAsync(Guid warehouseId, CancellationToken ct = default);
    Task<string?> WaveNumberAsync(Guid waveId, CancellationToken ct = default);
}

public interface IMobileSerialRepositoryFactory { IMobileSerialRepository For(Guid tenantId); }

public sealed class MobileSerialRepositoryFactory : IMobileSerialRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public MobileSerialRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IMobileSerialRepository For(Guid tenantId) => new MobileSerialRepository(_cf.CreateConnection(tenantId));
}

internal sealed class MobileSerialRepository : IMobileSerialRepository
{
    private readonly IDbConnection _db;
    public MobileSerialRepository(IDbConnection db) => _db = db;

    public async Task<IReadOnlyList<MobileSerialLine>> ListOpenAsync(Guid warehouseId, CancellationToken ct = default) =>
        (await _db.QueryAsync<MobileSerialLine>(new CommandDefinition(@"
SELECT 'R' AS Kind, h.Id AS DocId, h.ReceivingNumber AS DocNo, h.ReceivedAt AS DocAt, rl.OwnerId, o.Code AS OwnerCode, rl.ProductId,
       rl.ReceivedQuantity AS Qty,
       (SELECT COUNT(*) FROM inbound.ReceivingSerialDrafts d WHERE d.ReceiptKey = h.Id AND d.LineKey = COALESCE(rl.LineKey, rl.Id)) AS Have
FROM inbound.ReceivingHeaders h
JOIN inbound.ReceivingLines rl ON rl.ReceivingHeaderId = h.Id
LEFT JOIN master.Owners o ON o.Id = rl.OwnerId
WHERE h.Status = 'Draft' AND h.WarehouseId = @wh
UNION ALL
SELECT 'W', w.Id, w.WaveNumber, w.CreatedAt, l.OwnerId, o.Code, l.ProductId, l.ExpectedQuantity,
       (SELECT COUNT(*) FROM outbound.PickTaskLineSerials ps WHERE ps.PickTaskLineId = l.Id AND ps.Status <> 'Removed')
FROM outbound.PickWaves w
JOIN outbound.PickTasks t ON t.WaveId = w.Id AND t.Status IN ('Pending', 'InProgress')
JOIN outbound.PickTaskLines l ON l.PickTaskId = t.Id
LEFT JOIN master.Owners o ON o.Id = l.OwnerId
WHERE w.WarehouseId = @wh AND w.Status = 'Open';", new { wh = warehouseId }, commandTimeout: 60, cancellationToken: ct))).AsList();

    public Task<string?> WaveNumberAsync(Guid waveId, CancellationToken ct = default) =>
        _db.ExecuteScalarAsync<string?>(new CommandDefinition("SELECT WaveNumber FROM outbound.PickWaves WHERE Id = @waveId;",
            new { waveId }, cancellationToken: ct));
}
