using System.Data;
using Dapper;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Master.Equipment;

// Equipment registry (migration 20261216_050): forklifts, IP cameras, temperature / humidity sensors, scanners,
// printers, scales, tracking cards. List -> pane -> save; the floor plan + Control Room read the same rows.
// Latest reading / position (Last*) is written by the ingest API, history sits in master.EquipmentReadings.
public interface IEquipmentRepository
{
    Task<IReadOnlyList<EquipmentRow>> ListAsync(Guid wh, string? q, CancellationToken ct = default);
    Task<EquipmentRow?> GetAsync(Guid wh, Guid id, CancellationToken ct = default);
    Task<(Guid Id, string? Error)> SaveAsync(Guid wh, EquipmentRow e, Guid? user, CancellationToken ct = default);
    Task<IReadOnlyList<EquipmentReading>> ReadingsAsync(Guid wh, Guid id, DateTime since, int take, CancellationToken ct = default);
    Task<int> PlaceAsync(Guid wh, IReadOnlyList<(Guid Id, decimal? X, decimal? Y, int Rot)> items, Guid? user, CancellationToken ct = default);
}

public interface IEquipmentRepositoryFactory { IEquipmentRepository For(Guid tenantId); }

public sealed class EquipmentRepositoryFactory : IEquipmentRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public EquipmentRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public IEquipmentRepository For(Guid tenantId) => new EquipmentRepository(_cf.CreateConnection(tenantId));
}

public sealed class EquipmentRow
{
    public Guid Id { get; set; }
    public string Type { get; set; } = "Other";
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public Guid? ZoneId { get; set; }
    public string? ZoneCode { get; set; }
    public decimal? X { get; set; }
    public decimal? Y { get; set; }
    public decimal? Z { get; set; }
    public int Rotation { get; set; }
    public string? Brand { get; set; }
    public string? Model { get; set; }
    public string? SerialNo { get; set; }
    public string? IpAddress { get; set; }
    public string? StreamUrl { get; set; }
    public string? NvrChannel { get; set; }
    public string? TagId { get; set; }
    public string? Unit { get; set; }
    public decimal? MinValue { get; set; }
    public decimal? MaxValue { get; set; }
    public decimal? WarnMargin { get; set; }
    public string Status { get; set; } = "Active";
    public DateTime? MaintenanceDue { get; set; }
    public decimal? LastValue { get; set; }
    public decimal? LastX { get; set; }
    public decimal? LastY { get; set; }
    public decimal? LastZ { get; set; }
    public decimal? LastLat { get; set; }
    public decimal? LastLon { get; set; }
    public int? Battery { get; set; }
    public DateTime? LastSeenAt { get; set; }
    public string? Notes { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }

    public static readonly string[] Types = { "Forklift", "ReachTruck", "PalletJack", "Camera", "TempSensor", "HumiditySensor", "Scanner", "Printer", "Scale", "Tag", "Other", "PackStation", "Workstation", "Conveyor", "Wrapper", "AMR" };
    public bool Moving => Type is "Forklift" or "ReachTruck" or "PalletJack" or "AMR" or "Tag";
    public bool Sensor => Type is "TempSensor" or "HumiditySensor";

    /// <summary>ok | warn | error | offline | maint. Sensors: outside Min/Max = error, within WarnMargin of a limit = warn.
    /// Devices that report (sensors, tags, moving equipment with a tag) are offline after 10 minutes of silence.</summary>
    public string State(DateTime nowUtc)
    {
        if (Status != "Active") return "maint";
        var reports = Sensor || TagId != null;
        if (reports && (LastSeenAt is null || (nowUtc - LastSeenAt.Value).TotalMinutes > 10)) return "offline";
        if (Sensor && LastValue is decimal v)
        {
            if ((MinValue is decimal lo && v < lo) || (MaxValue is decimal hi && v > hi)) return "error";
            var m = WarnMargin ?? 0;
            if (m > 0 && ((MinValue is decimal lo2 && v < lo2 + m) || (MaxValue is decimal hi2 && v > hi2 - m))) return "warn";
        }
        if (Battery is < 15) return "warn";
        return "ok";
    }
}

public sealed record EquipmentReading(DateTime At, decimal? Value, decimal? X, decimal? Y, decimal? Z, int? Battery);

public sealed class EquipmentRepository : IEquipmentRepository
{
    private readonly IDbConnection _db;
    public EquipmentRepository(IDbConnection db) => _db = db;
    private static CommandDefinition Cmd(string sql, object? p, CancellationToken ct) => new(sql, p, cancellationToken: ct);
    private static string? Nz(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private const string Cols = @"
e.Id, e.Type, e.Code, e.Name, e.ZoneId, z.Code AS ZoneCode, e.X, e.Y, e.Z, e.Rotation, e.Brand, e.Model, e.SerialNo,
e.IpAddress, e.StreamUrl, e.NvrChannel, e.TagId, e.Unit, e.MinValue, e.MaxValue, e.WarnMargin, e.Status, e.MaintenanceDue,
e.LastValue, e.LastX, e.LastY, e.LastZ, e.LastLat, e.LastLon, e.Battery, e.LastSeenAt, e.Notes, e.CreatedAt, e.UpdatedAt
FROM master.Equipment e LEFT JOIN master.Zones z ON z.Id = e.ZoneId";

    // IX_Equipment_Wh_Type (clustered) -> one range scan per warehouse; tens to a few hundred rows, filtered in memory.
    public async Task<IReadOnlyList<EquipmentRow>> ListAsync(Guid wh, string? q, CancellationToken ct = default) =>
        (await _db.QueryAsync<EquipmentRow>(Cmd($@"SELECT {Cols}
WHERE e.WarehouseId = @wh AND (@q IS NULL OR e.Code LIKE @q + '%' OR e.Name LIKE '%' + @q + '%' OR e.TagId LIKE @q + '%' OR e.IpAddress LIKE @q + '%')
ORDER BY e.Type, e.Code;", new { wh, q = Nz(q) }, ct))).ToList();

    public async Task<EquipmentRow?> GetAsync(Guid wh, Guid id, CancellationToken ct = default) =>
        await _db.QuerySingleOrDefaultAsync<EquipmentRow>(Cmd($"SELECT {Cols} WHERE e.WarehouseId = @wh AND e.Id = @id;", new { wh, id }, ct));

    public async Task<(Guid Id, string? Error)> SaveAsync(Guid wh, EquipmentRow e, Guid? user, CancellationToken ct = default)
    {
        var code = (e.Code ?? "").Trim().ToUpperInvariant();
        var dup = await _db.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM master.Equipment WHERE WarehouseId = @wh AND Code = @code AND Id <> @id;", new { wh, code, id = e.Id }, ct));
        if (dup > 0) return (e.Id, $"รหัส {code} มีอยู่แล้วในคลังนี้");
        var tag = Nz(e.TagId);
        if (tag != null && await _db.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM master.Equipment WHERE TagId = @tag AND Id <> @id;", new { tag, id = e.Id }, ct)) > 0)
            return (e.Id, $"การ์ด / แท็ก {tag} ผูกกับอุปกรณ์อื่นอยู่แล้ว");
        if (e.ZoneId is Guid zid && await _db.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM master.Zones WHERE Id = @zid AND WarehouseId = @wh;", new { zid, wh }, ct)) == 0)
            return (e.Id, "โซนไม่ใช่ของคลังนี้");
        var p = new
        {
            id = e.Id == Guid.Empty ? Guid.NewGuid() : e.Id, wh, e.Type, code, Name = e.Name.Trim(), e.ZoneId, e.X, e.Y, e.Z, e.Rotation,
            Brand = Nz(e.Brand), Model = Nz(e.Model), SerialNo = Nz(e.SerialNo), IpAddress = Nz(e.IpAddress), StreamUrl = Nz(e.StreamUrl), NvrChannel = Nz(e.NvrChannel),
            tag, Unit = Nz(e.Unit), e.MinValue, e.MaxValue, e.WarnMargin, e.Status, e.MaintenanceDue, Notes = Nz(e.Notes), user,
        };
        await _db.ExecuteAsync(Cmd(@"
UPDATE master.Equipment SET Type=@Type, Code=@code, Name=@Name, ZoneId=@ZoneId, X=@X, Y=@Y, Z=@Z, Rotation=@Rotation, Brand=@Brand, Model=@Model,
       SerialNo=@SerialNo, IpAddress=@IpAddress, StreamUrl=@StreamUrl, NvrChannel=@NvrChannel, TagId=@tag, Unit=@Unit, MinValue=@MinValue,
       MaxValue=@MaxValue, WarnMargin=@WarnMargin, Status=@Status, MaintenanceDue=@MaintenanceDue, Notes=@Notes, UpdatedAt=SYSUTCDATETIME(), UpdatedBy=@user
WHERE Id=@id AND WarehouseId=@wh;
IF @@ROWCOUNT = 0
INSERT INTO master.Equipment (Id, WarehouseId, Type, Code, Name, ZoneId, X, Y, Z, Rotation, Brand, Model, SerialNo, IpAddress, StreamUrl, NvrChannel,
       TagId, Unit, MinValue, MaxValue, WarnMargin, Status, MaintenanceDue, Notes, CreatedBy)
VALUES (@id, @wh, @Type, @code, @Name, @ZoneId, @X, @Y, @Z, @Rotation, @Brand, @Model, @SerialNo, @IpAddress, @StreamUrl, @NvrChannel,
       @tag, @Unit, @MinValue, @MaxValue, @WarnMargin, @Status, @MaintenanceDue, @Notes, @user);", p, ct));
        return (p.id, null);
    }

    // Floor designer: position only (centre X/Y metres + rotation), PK seek per row, scoped to the warehouse. A handful of rows per save.
    public async Task<int> PlaceAsync(Guid wh, IReadOnlyList<(Guid Id, decimal? X, decimal? Y, int Rot)> items, Guid? user, CancellationToken ct = default)
    {
        var n = 0;
        foreach (var i in items)
            n += await _db.ExecuteAsync(Cmd("UPDATE master.Equipment SET X=@X, Y=@Y, Rotation=@Rot, UpdatedAt=SYSUTCDATETIME(), UpdatedBy=@user WHERE Id=@Id AND WarehouseId=@wh;",
                new { i.Id, i.X, i.Y, i.Rot, wh, user }, ct));
        return n;
    }

    // PK (EquipmentId, At) -> range scan; newest first, capped.
    public async Task<IReadOnlyList<EquipmentReading>> ReadingsAsync(Guid wh, Guid id, DateTime since, int take, CancellationToken ct = default) =>
        (await _db.QueryAsync<EquipmentReading>(Cmd(@"
SELECT TOP (@take) r.At, r.Value, r.X, r.Y, r.Z, CAST(r.Battery AS INT) AS Battery
FROM master.EquipmentReadings r
WHERE r.EquipmentId = @id AND r.At >= @since AND EXISTS (SELECT 1 FROM master.Equipment e WHERE e.Id = @id AND e.WarehouseId = @wh)
ORDER BY r.At DESC;", new { wh, id, since, take }, ct))).ToList();
}
