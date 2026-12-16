using Dapper;

namespace WMS.DAL.Repositories.Master.Layout;

/// <summary>A drawn floor-plan item (master.LayoutElements): dock door, staging lane, office, wall, column, charger, walkway, label.
/// X/Y = front-left corner in metres from the warehouse origin, W along X, L along Y, Rotation in degrees.</summary>
public sealed class LayoutElement
{
    public Guid Id { get; set; }
    public string Kind { get; set; } = "";
    public string? Label { get; set; }
    public decimal X { get; set; }
    public decimal Y { get; set; }
    public decimal W { get; set; }
    public decimal L { get; set; }
    public int Rotation { get; set; }
    public Guid? DockId { get; set; }
    public string? DockCode { get; set; }
    public string? Color { get; set; }
}

/// <summary>Live state of one dock door: master.WarehouseDocks + the open truck load at it (outbound.Loads).
/// State: Free | Waiting (load planned at the door) | Loading | Ready (closed + sealed, waiting to depart) | Blocked (maintenance).</summary>
public sealed class DockLive
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string State { get; set; } = "Free";
    public Guid? LoadId { get; set; }
    public string? LoadNumber { get; set; }
    public string? Carrier { get; set; }
    public string? Plate { get; set; }
    public DateTime? CutOffAt { get; set; }
    public DateTime? Since { get; set; }
    public int Shipments { get; set; }
    public int Loaded { get; set; }
}

public sealed partial class LayoutRepository
{
    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal)
        { "Dock", "Staging", "Office", "Wall", "Column", "Charger", "Walkway", "Label" };

    public async Task<IReadOnlyList<LayoutElement>> ListElementsAsync(Guid wh, CancellationToken ct = default) =>
        (await _db.QueryAsync<LayoutElement>(Cmd(@"
SELECT e.Id, e.Kind, e.Label, e.X, e.Y, e.W, e.L, e.Rotation, e.DockId, d.Code AS DockCode, e.Color
FROM master.LayoutElements e
LEFT JOIN master.WarehouseDocks d ON d.Id = e.DockId
WHERE e.WarehouseId = @wh
ORDER BY e.Kind, e.Label;", new { wh }, ct))).ToList();

    // Replace-all save of the floor plan (the editor always posts the whole drawing). Ids made in C#:
    // the table is audited, and audited tables reject INSERT..OUTPUT.
    public async Task<string?> SaveElementsAsync(Guid wh, IReadOnlyList<LayoutElement> items, Guid? user, CancellationToken ct = default)
    {
        foreach (var e in items)
        {
            if (!Kinds.Contains(e.Kind)) return $"ชนิด {e.Kind} ไม่ถูกต้อง";
            if (e.W <= 0 || e.L <= 0) return "ขนาดต้องมากกว่า 0";
            if (e.Id == Guid.Empty) e.Id = Guid.NewGuid();
            if (e.Kind != "Dock") e.DockId = null;
        }
        if (items.Where(e => e.DockId != null).GroupBy(e => e.DockId).Any(g => g.Count() > 1)) return "Dock หนึ่งประตูวางบนผังได้ครั้งเดียว";
        return await Tx(async tx =>
        {
            var dockIds = items.Where(e => e.DockId != null).Select(e => e.DockId!.Value).Distinct().ToArray();
            if (dockIds.Length > 0)
            {
                var ok = await _db.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM master.WarehouseDocks WHERE WarehouseId = @wh AND Id IN @dockIds;",
                    new { wh, dockIds }, ct, tx));
                if (ok != dockIds.Length) return "มี Dock ที่ไม่ใช่ของคลังนี้";
            }
            var keep = items.Select(e => e.Id).ToArray();
            await _db.ExecuteAsync(Cmd(keep.Length == 0
                ? "DELETE FROM master.LayoutElements WHERE WarehouseId = @wh;"
                : "DELETE FROM master.LayoutElements WHERE WarehouseId = @wh AND Id NOT IN @keep;", new { wh, keep }, ct, tx));
            foreach (var e in items)
                await _db.ExecuteAsync(Cmd(@"
UPDATE master.LayoutElements SET Kind=@Kind, Label=@Label, X=@X, Y=@Y, W=@W, L=@L, Rotation=@Rotation, DockId=@DockId, Color=@Color,
       UpdatedAt=SYSUTCDATETIME(), UpdatedBy=@user
WHERE Id=@Id AND WarehouseId=@wh;
IF @@ROWCOUNT = 0
INSERT INTO master.LayoutElements (Id, WarehouseId, Kind, Label, X, Y, W, L, Rotation, DockId, Color, CreatedBy)
VALUES (@Id, @wh, @Kind, @Label, @X, @Y, @W, @L, @Rotation, @DockId, @Color, @user);",
                    new { e.Id, wh, e.Kind, Label = Nz(e.Label), e.X, e.Y, e.W, e.L, e.Rotation, e.DockId, Color = Nz(e.Color), user }, ct, tx));
            return (string?)null;
        });
    }

    // One row per active dock; the open load at it comes from IX_Loads_Dock_Open (filtered on open statuses).
    public async Task<IReadOnlyList<DockLive>> DocksAsync(Guid wh, CancellationToken ct = default) =>
        (await _db.QueryAsync<DockLive>(Cmd(@"
SELECT d.Id, d.Code, d.Name, d.Type,
       CASE WHEN d.Status = 'Maintenance' THEN 'Blocked'
            WHEN ld.Status = 'Loading' THEN 'Loading'
            WHEN ld.Status = 'Closed' THEN 'Ready'
            WHEN ld.Status = 'Planned' THEN 'Waiting'
            ELSE 'Free' END AS State,
       ld.Id AS LoadId, ld.LoadNumber, ld.CarrierName AS Carrier, ld.Plate, ld.CutOffAt,
       COALESCE(ld.ClosedAt, ld.StartedAt, ld.CreatedAt) AS Since,
       ISNULL(sh.Total, 0) AS Shipments, ISNULL(sh.Loaded, 0) AS Loaded
FROM master.WarehouseDocks d
OUTER APPLY (SELECT TOP 1 l.Id, l.LoadNumber, l.CarrierName, l.Plate, l.CutOffAt, l.Status, l.StartedAt, l.ClosedAt, l.CreatedAt
             FROM outbound.Loads l
             WHERE l.DockId = d.Id AND l.Status IN ('Planned','Loading','Closed')
             ORDER BY CASE l.Status WHEN 'Loading' THEN 0 WHEN 'Closed' THEN 1 ELSE 2 END, l.CutOffAt) ld
OUTER APPLY (SELECT COUNT(*) AS Total, SUM(CASE WHEN s.Status IN ('Loaded','Shipped','Delivered') THEN 1 ELSE 0 END) AS Loaded
             FROM outbound.Shipments s WHERE s.LoadId = ld.Id) sh
WHERE d.WarehouseId = @wh AND d.IsActive = 1
ORDER BY d.Code;", new { wh }, ct))).ToList();
}
