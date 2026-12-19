using WMS.DAL.Repositories.Master.Parties;

namespace WMS.DAL.Repositories.Master.Site;

// Rows for /Master/Warehouses and /Master/Locations (migration 081). Property names = JSON the pages read (camelCase).
public sealed record SiteFilter(string? Tab = null, string? Search = null, int Page = 1, int PageSize = 50, string? Zone = null, string? Kind = null);

public sealed class WhListRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Province { get; set; }
    public int Floors { get; set; }
    public decimal? Area { get; set; }
    public int Zones { get; set; }
    public int Locs { get; set; }
    public int Used { get; set; }
    public int Docks { get; set; }
    public int Storers { get; set; }
    public int? Staff { get; set; }
    public string? Hours { get; set; }
    public string? Cutoff { get; set; }
    public bool IsDefault { get; set; }
}

public sealed class WhHead
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? NameEn { get; set; }
    public string Type { get; set; } = "dc";
    public string Status { get; set; } = "Active";
    public string? Line { get; set; }
    public string? Zip { get; set; }
    public string? Sub { get; set; }
    public string? District { get; set; }
    public string? Province { get; set; }
    public int Floors { get; set; } = 1;
    public decimal? Area { get; set; }
    public int Zones { get; set; }
    public int Locs { get; set; }
    public int Used { get; set; }
    public int Docks { get; set; }
    public int Storers { get; set; }
    public int? Staff { get; set; }
    public string? Manager { get; set; }
    public string? Phone { get; set; }
    public string? Tz { get; set; }
    public bool IsDefault { get; set; }
    public string? Cutoff { get; set; }
    public string? TransitLoc { get; set; }
    public string? RecvZone { get; set; }
    public string? ShipZone { get; set; }
    public string? ReturnZone { get; set; }
    public string? QcZone { get; set; }
    public string? CodePattern { get; set; }
    public bool Video { get; set; } = true;
    public string? Temp { get; set; }
}

public sealed class WhHour
{
    public int DayNo { get; set; }
    public string Day { get; set; } = "";
    public bool Open { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }
    public string? Cutoff { get; set; }
    public string? Rounds { get; set; }
}

public sealed class WhHoliday
{
    public DateTime? Date { get; set; }
    public string? Name { get; set; }
    public string? Note { get; set; }
}

public sealed class WhZone
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public int Locs { get; set; }
    public int Used { get; set; }
}

public sealed class WhDock
{
    public string Code { get; set; } = "";
    public string Kind { get; set; } = "in";
    public bool Leveller { get; set; } = true;
    public string? Truck { get; set; }
    public string Status { get; set; } = "Active";
}

public sealed class WhStorer
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public int Pallets { get; set; }
    public decimal Qty { get; set; }
    public string? Zones { get; set; }
}

public sealed class WhDetail
{
    public Guid? Id { get; set; }
    public WhHead Head { get; set; } = new();
    public List<WhHour> Hours { get; set; } = new();
    public List<WhHoliday> Holidays { get; set; } = new();
    public List<WhZone> Zones { get; set; } = new();
    public List<WhDock> Docks { get; set; } = new();
    public List<WhStorer> Storers { get; set; } = new();
}

// ---------------- zones + locations ----------------
public sealed class ZoneListRow
{
    public string Id { get; set; } = "";
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string? Temp { get; set; }
    public int Locs { get; set; }
    public int Used { get; set; }
    public int Blocked { get; set; }
    public int Fill { get; set; }
    public string? Storers { get; set; }
    public int? PickSeq { get; set; }
    public string? Rotation { get; set; }
    public string? Layout { get; set; }
}

public sealed class ZoneHead
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "Storage";
    public string? Temp { get; set; }
    public int Locs { get; set; }
    public int Used { get; set; }
    public int Blocked { get; set; }
    public int Fill { get; set; }
    public string? Storers { get; set; }
    public int? PickSeq { get; set; }
    public string? Rotation { get; set; }
    public bool MixSku { get; set; } = true;
    public bool MixLot { get; set; } = true;
    public decimal? MaxKg { get; set; }
    public bool AllowPick { get; set; } = true;
    public bool AllowPutaway { get; set; } = true;
    public string? ReplenFrom { get; set; }
    public bool MinMax { get; set; }
    public int Aisles { get; set; }
    public int Racks { get; set; }
    public int Levels { get; set; }
    public int Pos { get; set; }
    public int Floor { get; set; } = 1;
    public string? Camera { get; set; }
    public string? Sensor { get; set; }
    public string? Abc { get; set; }
}

public sealed class ZoneLevel
{
    public string Level { get; set; } = "";
    public int Locs { get; set; }
    public int Used { get; set; }
    public decimal? MaxKg { get; set; }
    public decimal? Height { get; set; }
}

public sealed class LocListRow
{
    public string Id { get; set; } = "";
    public string Code { get; set; } = "";
    public string Zone { get; set; } = "";
    public string ZoneType { get; set; } = "";
    public string? Kind { get; set; }
    public string Status { get; set; } = "";
    public string? Sku { get; set; }
    public string? Name { get; set; }
    public string? Owner { get; set; }
    public decimal Qty { get; set; }
    public decimal? MaxQty { get; set; }
    public int Lpn { get; set; }
    public int? MaxLpn { get; set; }
    public decimal? Kg { get; set; }
    public decimal? MaxKg { get; set; }
    public int Fill { get; set; }
    public string? Lot { get; set; }
    public DateTime? LastMove { get; set; }
    public int Rank { get; set; }
    public int? Level { get; set; }
    public int Skus { get; set; }
}

public sealed class LocHead
{
    public string Code { get; set; } = "";
    public string Zone { get; set; } = "";
    public string? ZoneType { get; set; }
    public string? Kind { get; set; }
    public string Status { get; set; } = "Active";
    public string? Aisle { get; set; }
    public string? Rack { get; set; }
    public string? Level { get; set; }
    public string? Pos { get; set; }
    public string? Barcode { get; set; }
    public string? Check { get; set; }
    public decimal? MaxQty { get; set; }
    public int? MaxLpn { get; set; }
    public decimal? MaxKg { get; set; }
    public decimal? W { get; set; }
    public decimal? D { get; set; }
    public decimal? H { get; set; }
    public decimal Qty { get; set; }
    public decimal? Kg { get; set; }
    public int Fill { get; set; }
    public int Lpn { get; set; }
    public bool SingleSku { get; set; }
    public bool MixLot { get; set; } = true;
    public int Rank { get; set; }
    public int? PickSeq { get; set; }
    public string? Abc { get; set; }
    public string? BlockReason { get; set; }
    public string? Owner { get; set; }
    public DateTime? LastMove { get; set; }
    public DateTime? LastCount { get; set; }
    public decimal? X { get; set; }
    public decimal? Y { get; set; }
    public decimal? Z { get; set; }
}

public sealed class LocStock
{
    public string Sku { get; set; } = "";
    public string? Name { get; set; }
    public string? Owner { get; set; }
    public string? Lot { get; set; }
    public DateTime? Exp { get; set; }
    public string? Lpn { get; set; }
    public decimal Qty { get; set; }
    public decimal Alloc { get; set; }
    public string Status { get; set; } = "Available";
}

public sealed class LocMove
{
    public DateTime At { get; set; }
    public string Type { get; set; } = "";
    public decimal Qty { get; set; }
    public string? Doc { get; set; }
    public string? By { get; set; }
}

public sealed class SiteDetail
{
    public string? Id { get; set; }
    public string Kind { get; set; } = "loc";
    public object? Head { get; set; }
    public List<ZoneLevel> Levels { get; set; } = new();
    public List<LocStock> Stock { get; set; } = new();
    public List<LocMove> Moves { get; set; } = new();
}

public sealed record GenRequest(string Zone, int AFrom, int ATo, int RFrom, int RTo, int LFrom, int LTo, int PFrom, int PTo, string Kind,
    decimal? MaxQty, decimal? MaxKg, int? MaxLpn, bool Single, bool SkipOdd, bool Level1Floor, string? Prefix);

public sealed record BulkRequest(string Action, List<string> Ids, string? Reason, decimal? MaxQty, decimal? MaxKg, int? MaxLpn);

public sealed record SitePick(Guid Id, string Code, string Name, string Type);

public sealed class ZoneSave { public Guid? Id { get; set; } public ZoneHead Head { get; set; } = new(); public List<ZoneLevel> Levels { get; set; } = new(); }

public sealed class LocSave { public Guid? Id { get; set; } public LocHead Head { get; set; } = new(); }
