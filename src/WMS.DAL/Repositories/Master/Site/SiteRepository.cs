using System.Data;
using System.Transactions;
using Dapper;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Master.Parties;

namespace WMS.DAL.Repositories.Master.Site;

// Warehouse / zone / location setup (migration 081).
// Index use: warehouse stats seek IX_Zones (WarehouseId..), UX_Locations_Warehouse_Code, IX_Stock_Location (LocationId INCLUDE qty),
// UX_WarehouseHours, IX_HolidayCalendar_Wh_Date, UX on WarehouseDocks (WarehouseId, Code). Warehouses are few (tens) so the
// list computes stats for all rows then filters / pages in memory.
internal sealed partial class SiteRepository : ISiteRepository
{
    private readonly IDbConnection _db;
    public SiteRepository(IDbConnection db) => _db = db;

    private static DateTime Today => DateTime.UtcNow.AddHours(7).Date;
    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    private static TransactionScope Tx() => new(TransactionScopeOption.Required,
        new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted }, TransactionScopeAsyncFlowOption.Enabled);

    private static PartyPage<T> Page<T>(int page, int size, IReadOnlyCollection<T> all, IEnumerable<T> filtered, IEnumerable<PartyCount> counts)
    {
        var l = filtered.ToList();
        size = Math.Clamp(size, 1, WMS.DAL.Common.ExportLimit.Max);
        var pages = Math.Max(1, (int)Math.Ceiling(l.Count / (double)size));
        page = Math.Clamp(page, 1, pages);
        return new PartyPage<T> { Items = l.Skip((page - 1) * size).Take(size).ToList(), Total = l.Count, Page = page, PageSize = size, TotalPages = pages, Counts = counts.ToList() };
    }

    internal static string TypeToUi(string t) => t switch { "Main" => "dc", "Satellite" => "sat", "Branch" => "small", "Cold" => "cold", "Bonded" => "bonded", _ => t.ToLowerInvariant() };
    internal static string TypeFromUi(string? t) => t switch
    {
        "dc" => "Main", "sat" => "Satellite", "small" => "Branch", "cold" => "Cold", "bonded" => "Bonded",
        _ => throw new ArgumentException("ประเภทคลังไม่ถูกต้อง"),
    };

    private static readonly string[] DayNames = { "จันทร์", "อังคาร", "พุธ", "พฤหัสบดี", "ศุกร์", "เสาร์", "อาทิตย์" };
    private static readonly string[] DayShort = { "จ", "อ", "พ", "พฤ", "ศ", "ส", "อา" };

    private static string? HoursText(IEnumerable<WhHour> hours)
    {
        var open = hours.Where(h => h.Open).OrderBy(h => h.DayNo).ToList();
        if (open.Count == 0) return null;
        var first = open[0];
        if (open.Count == 7 && first.From == "00:00" && first.To is "23:59" or "24:00" && open.All(h => h.From == first.From && h.To == first.To)) return "ทุกวัน 24 ชม.";
        var days = open.Count == 7 ? "ทุกวัน"
            : open.Select(h => h.DayNo).SequenceEqual(Enumerable.Range(open[0].DayNo, open.Count)) && open.Count > 2
                ? DayShort[open[0].DayNo - 1] + "-" + DayShort[open[^1].DayNo - 1]
                : string.Join(",", open.Select(h => DayShort[h.DayNo - 1]));
        return $"{days} {first.From}-{first.To}";
    }

    private sealed class WhStat
    {
        public Guid Id { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string Type { get; set; } = "";
        public string Status { get; set; } = "";
        public string? Province { get; set; }
        public int Floors { get; set; }
        public decimal? AreaSqm { get; set; }
        public string? CutoffTime { get; set; }
        public bool IsDefault { get; set; }
        public int Zones { get; set; }
        public int Locs { get; set; }
        public int UsedLocs { get; set; }
        public int Docks { get; set; }
        public int Storers { get; set; }
    }

    private const string WhStatsSql = @"
SELECT w.Id, w.Code, w.Name, w.Type, w.Status, w.Province, w.Floors, w.AreaSqm, w.CutoffTime, w.IsDefault,
       ISNULL(z.Zones, 0) Zones, ISNULL(l.Locs, 0) Locs, ISNULL(l.UsedLocs, 0) UsedLocs, ISNULL(d.Docks, 0) Docks, ISNULL(o.Storers, 0) Storers
FROM master.Warehouses w
OUTER APPLY (SELECT COUNT(*) Zones FROM master.Zones z WHERE z.WarehouseId = w.Id AND z.IsActive = 1 AND z.Type <> 'Transit') z
OUTER APPLY (SELECT COUNT(*) Locs, SUM(CASE WHEN st.LocationId IS NULL THEN 0 ELSE 1 END) UsedLocs
             FROM master.Locations l
             OUTER APPLY (SELECT TOP 1 s.LocationId FROM inventory.Stock s WHERE s.LocationId = l.Id AND s.QuantityOnHand > 0) st
             WHERE l.WarehouseId = w.Id AND l.IsActive = 1 AND l.Code <> 'IN-TRANSIT') l
OUTER APPLY (SELECT COUNT(*) Docks FROM master.WarehouseDocks d WHERE d.WarehouseId = w.Id AND d.IsActive = 1) d
OUTER APPLY (SELECT COUNT(DISTINCT s.OwnerId) Storers FROM master.Locations l JOIN inventory.Stock s ON s.LocationId = l.Id
             WHERE l.WarehouseId = w.Id AND s.QuantityOnHand > 0) o";

    private static int Pct(int used, int all) => all == 0 ? 0 : (int)Math.Round(used * 100.0 / all);

    public async Task<PartyPage<WhListRow>> GetWarehousesAsync(SiteFilter f, CancellationToken ct = default)
    {
        var all = (await _db.QueryAsync<WhStat>(new CommandDefinition(WhStatsSql, cancellationToken: ct))).ToList();
        var hours = (await _db.QueryAsync(new CommandDefinition(@"
            SELECT WarehouseId, DayNo, IsOpen, OpenTime, CloseTime FROM master.WarehouseHours", cancellationToken: ct)))
            .GroupBy(r => (Guid)r.WarehouseId)
            .ToDictionary(g => g.Key, g => HoursText(g.Select(r => new WhHour { DayNo = (byte)r.DayNo, Open = (bool)r.IsOpen, From = (string?)r.OpenTime, To = (string?)r.CloseTime })));
        var rows = all.Select(w => new WhListRow
        {
            Id = w.Id, Code = w.Code, Name = w.Name, Type = TypeToUi(w.Type), Status = w.Status, Province = w.Province, Floors = w.Floors, Area = w.AreaSqm,
            Zones = w.Zones, Locs = w.Locs, Used = Pct(w.UsedLocs, w.Locs), Docks = w.Docks, Storers = w.Storers, Cutoff = w.CutoffTime, IsDefault = w.IsDefault,
            Hours = hours.GetValueOrDefault(w.Id),
        }).OrderByDescending(w => w.IsDefault).ThenBy(w => w.Status == "Inactive").ThenBy(w => w.Code).ToList();
        var q = Blank(f.Search);
        Func<WhListRow, bool> hit = q is null ? _ => true : w => new[] { w.Code, w.Name, w.Province }.Any(x => x?.Contains(q, StringComparison.OrdinalIgnoreCase) == true);
        Func<WhListRow, bool> tab = f.Tab switch
        {
            "active" => w => w.Status == "Active", "onb" => w => w.Status == "Onboarding", "full" => w => w.Used >= 85, "off" => w => w.Status == "Inactive", _ => _ => true,
        };
        var searched = rows.Where(hit).ToList();
        var counts = new[]
        {
            new PartyCount("all", searched.Count), new PartyCount("active", searched.Count(w => w.Status == "Active")),
            new PartyCount("onb", searched.Count(w => w.Status == "Onboarding")), new PartyCount("full", searched.Count(w => w.Used >= 85)),
            new PartyCount("off", searched.Count(w => w.Status == "Inactive")),
        };
        return Page(f.Page, f.PageSize, rows, searched.Where(tab), counts);
    }

    public async Task<WhDetail?> GetWarehouseAsync(Guid id, CancellationToken ct = default)
    {
        var st = await _db.QuerySingleOrDefaultAsync<WhStat>(new CommandDefinition(WhStatsSql + " WHERE w.Id = @id", new { id }, cancellationToken: ct));
        if (st is null) return null;
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(@"
SELECT w.Code, w.Name, w.NameEn, w.Status, w.AddrLine Line, w.Zip, w.SubDistrict Sub, w.District, w.Province, w.Floors, w.AreaSqm Area,
       w.ManagerName Manager, w.PhoneNumber Phone, w.TimeZoneId Tz, w.IsDefault, w.CutoffTime Cutoff, w.TransitLoc, w.RecvZone, w.ShipZone,
       w.ReturnZone, w.QcZone, ISNULL(lay.CodePattern, 'AA-RR-LL-PP') CodePattern, w.PackVideo Video, w.TempNote Temp
FROM master.Warehouses w LEFT JOIN master.WarehouseLayouts lay ON lay.WarehouseId = w.Id WHERE w.Id = @id;
SELECT DayNo, IsOpen [Open], OpenTime [From], CloseTime [To], CutoffTime Cutoff, Rounds FROM master.WarehouseHours WHERE WarehouseId = @id ORDER BY DayNo;
SELECT [Date], Name, Notes Note FROM master.HolidayCalendar WHERE WarehouseId = @id AND IsActive = 1 AND [Date] >= @from ORDER BY [Date];
SELECT z.Code, z.Name, z.Type, COUNT(l.Id) Locs, SUM(CASE WHEN st.LocationId IS NULL THEN 0 ELSE 1 END) Used
FROM master.Zones z
LEFT JOIN master.Locations l ON l.ZoneId = z.Id AND l.IsActive = 1
OUTER APPLY (SELECT TOP 1 s.LocationId FROM inventory.Stock s WHERE s.LocationId = l.Id AND s.QuantityOnHand > 0) st
WHERE z.WarehouseId = @id AND z.IsActive = 1 AND z.Type <> 'Transit'
GROUP BY z.Code, z.Name, z.Type, z.PickSequence ORDER BY ISNULL(z.PickSequence, 999), z.Code;
SELECT Code, CASE Type WHEN 'Receiving' THEN 'in' WHEN 'Shipping' THEN 'out' ELSE 'both' END Kind, HasLeveller Leveller, TruckSize Truck,
       CASE Status WHEN 'Maintenance' THEN 'Maintenance' ELSE 'Active' END Status
FROM master.WarehouseDocks WHERE WarehouseId = @id AND IsActive = 1 ORDER BY Code;
SELECT o.Code, o.Name, COUNT(DISTINCT s.PalletId) Pallets, SUM(s.QuantityOnHand) Qty,
       STRING_AGG(z.Code, ', ') WITHIN GROUP (ORDER BY z.Code) Zones
FROM (SELECT s.OwnerId, s.PalletId, s.QuantityOnHand, l.ZoneId FROM inventory.Stock s JOIN master.Locations l ON l.Id = s.LocationId
      WHERE l.WarehouseId = @id AND s.QuantityOnHand > 0) s
JOIN master.Owners o ON o.Id = s.OwnerId
CROSS APPLY (SELECT TOP 1 z.Code FROM master.Zones z WHERE z.Id = s.ZoneId) z
GROUP BY o.Code, o.Name ORDER BY SUM(s.QuantityOnHand) DESC;", new { id, from = Today.AddDays(-30) }, cancellationToken: ct));
        var head = await m.ReadSingleAsync<WhHead>();
        head.Type = TypeToUi(st.Type);
        head.Zones = st.Zones; head.Locs = st.Locs; head.Used = Pct(st.UsedLocs, st.Locs); head.Docks = st.Docks; head.Storers = st.Storers;
        var hours = (await m.ReadAsync<WhHour>()).ToDictionary(h => h.DayNo);
        var d = new WhDetail
        {
            Id = id, Head = head,
            Hours = Enumerable.Range(1, 7).Select(i => hours.TryGetValue(i, out var h) ? h : new WhHour { DayNo = i, Open = i <= 6, From = "08:00", To = "17:00", Cutoff = i <= 6 ? head.Cutoff : null })
                .Select(h => { h.Day = DayNames[h.DayNo - 1]; return h; }).ToList(),
            Holidays = (await m.ReadAsync<WhHoliday>()).ToList(),
            Zones = (await m.ReadAsync<WhZone>()).ToList(),
            Docks = (await m.ReadAsync<WhDock>()).ToList(),
        };
        // a Storer's zones come back once per stock row -> de-duplicate
        d.Storers = (await m.ReadAsync<WhStorer>()).Select(s => { s.Zones = s.Zones is null ? null : string.Join(", ", s.Zones.Split(", ").Distinct()); return s; }).ToList();
        return d;
    }

    private static string? Addr(WhHead h) => Blank(string.Join(" ", new[] { h.Line, h.Sub, h.District, h.Province, h.Zip }.Where(x => !string.IsNullOrWhiteSpace(x))));

    private static bool IsTime(string? s) => s is null || (s.Length == 5 && TimeSpan.TryParse(s, out var t) && t < TimeSpan.FromDays(1));

    public async Task<Guid> SaveWarehouseAsync(WhDetail body, Guid? userId, CancellationToken ct = default)
    {
        var h = body.Head ?? throw new ArgumentException("ไม่มีข้อมูล");
        var code = Blank(h.Code)?.ToUpperInvariant() ?? throw new ArgumentException("กรอกรหัสคลัง");
        if (code.Length > 20) throw new ArgumentException("รหัสคลังยาวไม่เกิน 20 ตัว");
        if (Blank(h.Name) is null) throw new ArgumentException("กรอกชื่อคลัง");
        if (h.Status is not ("Active" or "Onboarding" or "Inactive")) throw new ArgumentException("สถานะไม่ถูกต้อง");
        var type = TypeFromUi(h.Type);
        if (h.Floors is < 1 or > 50) throw new ArgumentException("จำนวนชั้นอาคารต้องอยู่ระหว่าง 1-50");
        if (h.Area is < 0) throw new ArgumentException("พื้นที่ต้องไม่ติดลบ");
        var cutoff = Blank(h.Cutoff);
        if (!IsTime(cutoff)) throw new ArgumentException("รอบตัดต้องเป็นเวลา เช่น 15:00");
        var hours = (body.Hours ?? new()).Where(x => x.DayNo is >= 1 and <= 7).GroupBy(x => x.DayNo).Select(g => g.First()).ToList();
        foreach (var x in hours)
            if (!IsTime(Blank(x.From)) || !IsTime(Blank(x.To)) || !IsTime(Blank(x.Cutoff) is "—" ? null : Blank(x.Cutoff)))
                throw new ArgumentException($"เวลาของวัน{DayNames[x.DayNo - 1]}ไม่ถูกต้อง (ใช้รูปแบบ 08:00)");
        var docks = (body.Docks ?? new()).Where(x => !string.IsNullOrWhiteSpace(x.Code)).ToList();
        var dup = docks.GroupBy(x => x.Code.Trim().ToUpperInvariant()).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null) throw new ArgumentException($"ประตู {dup.Key} ซ้ำ");
        var id = body.Id ?? Guid.NewGuid();
        var args = new
        {
            id, code, name = h.Name.Trim(), nameEn = Blank(h.NameEn), type, status = h.Status, active = h.Status != "Inactive",
            line = Blank(h.Line), zip = Blank(h.Zip), sub = Blank(h.Sub), district = Blank(h.District), province = Blank(h.Province), address = Addr(h),
            floors = h.Floors, area = h.Area, manager = Blank(h.Manager), phone = Blank(h.Phone), tz = Blank(h.Tz) ?? "Asia/Bangkok",
            isDefault = h.IsDefault, cutoff, temp = Blank(h.Temp), video = h.Video,
            recv = Blank(h.RecvZone)?.ToUpperInvariant(), ship = Blank(h.ShipZone)?.ToUpperInvariant(), ret = Blank(h.ReturnZone)?.ToUpperInvariant(),
            qc = Blank(h.QcZone)?.ToUpperInvariant(), transit = Blank(h.TransitLoc)?.ToUpperInvariant() ?? "IN-TRANSIT", user = userId,
        };
        using var scope = Tx();
        if (body.Id is null)
        {
            if (await _db.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM master.Warehouses WHERE Code = @code", new { code }, cancellationToken: ct)) > 0)
                throw new InvalidOperationException($"รหัส {code} มีอยู่แล้ว");
            await _db.ExecuteAsync(new CommandDefinition(@"
INSERT master.Warehouses (Id, Code, Name, NameEn, Type, Status, IsActive, AddrLine, Zip, SubDistrict, District, Province, Address, Floors, AreaSqm,
    ManagerName, PhoneNumber, TimeZoneId, IsDefault, CutoffTime, TempNote, PackVideo, RecvZone, ShipZone, ReturnZone, QcZone, TransitLoc, CreatedBy)
VALUES (@id, @code, @name, @nameEn, @type, @status, @active, @line, @zip, @sub, @district, @province, @address, @floors, @area,
    @manager, @phone, @tz, @isDefault, @cutoff, @temp, @video, @recv, @ship, @ret, @qc, @transit, @user);
-- every warehouse keeps its in-transit bin (inter-warehouse transfers)
DECLARE @tz UNIQUEIDENTIFIER = NEWID();
INSERT master.Zones (Id, WarehouseId, Code, Name, Type, CreatedBy) VALUES (@tz, @id, 'TRANSIT', N'ระหว่างทาง', 'Transit', @user);
INSERT master.Locations (Id, WarehouseId, ZoneId, Code, Description, CreatedBy) VALUES (NEWID(), @id, @tz, @transit, N'ของระหว่างโอนคลัง', @user);",
                args, cancellationToken: ct));
        }
        else
        {
            var n = await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE master.Warehouses SET Name = @name, NameEn = @nameEn, Type = @type, Status = @status, IsActive = @active, AddrLine = @line, Zip = @zip,
    SubDistrict = @sub, District = @district, Province = @province, Address = @address, Floors = @floors, AreaSqm = @area, ManagerName = @manager,
    PhoneNumber = @phone, TimeZoneId = @tz, IsDefault = @isDefault, CutoffTime = @cutoff, TempNote = @temp, PackVideo = @video, RecvZone = @recv,
    ShipZone = @ship, ReturnZone = @ret, QcZone = @qc, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user
WHERE Id = @id;", args, cancellationToken: ct));
            if (n == 0) throw new InvalidOperationException("ไม่พบคลังสินค้า");
        }
        if (h.IsDefault)
            await _db.ExecuteAsync(new CommandDefinition("UPDATE master.Warehouses SET IsDefault = 0, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user WHERE IsDefault = 1 AND Id <> @id",
                new { id, user = userId }, cancellationToken: ct));
        var pattern = Blank(h.CodePattern);
        if (pattern is not null)
            await _db.ExecuteAsync(new CommandDefinition("UPDATE master.WarehouseLayouts SET CodePattern = @pattern, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user WHERE WarehouseId = @id AND CodePattern <> @pattern",
                new { id, pattern, user = userId }, cancellationToken: ct));

        foreach (var x in hours)
        {
            var p = new { id, day = (byte)x.DayNo, open = x.Open, from = Blank(x.From), to = Blank(x.To), cut = Blank(x.Cutoff) is "—" ? null : Blank(x.Cutoff), rounds = Blank(x.Rounds), user = userId };
            await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE master.WarehouseHours SET IsOpen = @open, OpenTime = @from, CloseTime = @to, CutoffTime = @cut, Rounds = @rounds, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user
WHERE WarehouseId = @id AND DayNo = @day AND (IsOpen <> @open OR ISNULL(OpenTime, '') <> ISNULL(@from, '') OR ISNULL(CloseTime, '') <> ISNULL(@to, '')
    OR ISNULL(CutoffTime, '') <> ISNULL(@cut, '') OR ISNULL(Rounds, '') <> ISNULL(@rounds, ''));
IF NOT EXISTS (SELECT 1 FROM master.WarehouseHours WHERE WarehouseId = @id AND DayNo = @day)
    INSERT master.WarehouseHours (Id, WarehouseId, DayNo, IsOpen, OpenTime, CloseTime, CutoffTime, Rounds, CreatedBy)
    VALUES (NEWID(), @id, @day, @open, @from, @to, @cut, @rounds, @user);", p, cancellationToken: ct));
        }

        // holidays from 30 days back are the editable window; older rows stay as history
        var hol = (body.Holidays ?? new()).Where(x => x.Date is not null && !string.IsNullOrWhiteSpace(x.Name)).ToList();
        await _db.ExecuteAsync(new CommandDefinition("DELETE master.HolidayCalendar WHERE WarehouseId = @id AND [Date] >= @from",
            new { id, from = Today.AddDays(-30) }, cancellationToken: ct));
        foreach (var x in hol.Where(x => x.Date!.Value.Date >= Today.AddDays(-30)))
            await _db.ExecuteAsync(new CommandDefinition(@"
INSERT master.HolidayCalendar (Id, [Date], Name, Type, WarehouseId, IsActive, Notes, CreatedBy) VALUES (NEWID(), @date, @name, 'Company', @id, 1, @note, @user);",
                new { id, date = x.Date!.Value.Date, name = x.Name!.Trim(), note = Blank(x.Note), user = userId }, cancellationToken: ct));

        var keep = new List<string>();
        foreach (var x in docks)
        {
            var dc = x.Code.Trim().ToUpperInvariant();
            keep.Add(dc);
            var p = new
            {
                id, code = dc, type = x.Kind switch { "in" => "Receiving", "out" => "Shipping", _ => "Both" }, leveller = x.Leveller, truck = Blank(x.Truck),
                maint = x.Status == "Maintenance", user = userId,
            };
            await _db.ExecuteAsync(new CommandDefinition(@"
IF EXISTS (SELECT 1 FROM master.WarehouseDocks WHERE WarehouseId = @id AND Code = @code)
    UPDATE master.WarehouseDocks SET Type = @type, HasLeveller = @leveller, TruckSize = @truck, IsActive = 1,
        Status = CASE WHEN @maint = 1 THEN 'Maintenance' WHEN Status = 'Maintenance' THEN 'Available' ELSE Status END,
        UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user
    WHERE WarehouseId = @id AND Code = @code AND (Type <> @type OR HasLeveller <> @leveller OR ISNULL(TruckSize, '') <> ISNULL(@truck, '') OR IsActive = 0
        OR CASE WHEN Status = 'Maintenance' THEN 1 ELSE 0 END <> @maint);
ELSE
    INSERT master.WarehouseDocks (Id, WarehouseId, Code, Name, Type, Status, HasLeveller, TruckSize, IsActive, CreatedBy)
    VALUES (NEWID(), @id, @code, @code, @type, CASE WHEN @maint = 1 THEN 'Maintenance' ELSE 'Available' END, @leveller, @truck, 1, @user);", p, cancellationToken: ct));
        }
        await _db.ExecuteAsync(new CommandDefinition(@"
UPDATE master.WarehouseDocks SET IsActive = 0, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user
WHERE WarehouseId = @id AND IsActive = 1 AND Code NOT IN @keep;", new { id, keep = keep.Count == 0 ? new[] { "\u0001" } : keep.ToArray(), user = userId }, cancellationToken: ct));
        scope.Complete();
        return id;
    }
}

public sealed class SiteRepositoryFactory : ISiteRepositoryFactory
{
    private readonly ITenantConnectionFactory _connections;
    public SiteRepositoryFactory(ITenantConnectionFactory connections) => _connections = connections;
    public ISiteRepository For(Guid tenantId) => new SiteRepository(_connections.CreateConnection(tenantId));
}
