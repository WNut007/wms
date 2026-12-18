namespace WMS.DAL.Repositories.Inventory.Flow;

// Rows for /Inventory/Lots, /Inventory/Moves, /Inventory/History (set 3, migration 082).
// Lower-case-ish property names are serialised camelCase by MVC; the JS reads the same names as the approved mockups.
public sealed record FlowFilter(string? Tab = null, string? Search = null, int Page = 1, int PageSize = 50,
    string? Owner = null, string? Type = null, int RangeDays = 7);

public sealed record FlowCount(string Status, int Count);

public sealed class FlowPage<T>
{
    public List<T> Items { get; set; } = new();
    public int Total { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalPages { get; set; }
    public List<FlowCount> Counts { get; set; } = new();
}

// ---------------- lots ----------------
public sealed class LotListRow
{
    public string Id { get; set; } = "";
    public string No { get; set; } = "";
    public string Sku { get; set; } = "";
    public string Name { get; set; } = "";
    public string Uom { get; set; } = "";
    public string? Owner { get; set; }
    public DateTime? Mfg { get; set; }
    public DateTime? Exp { get; set; }
    public int? Left { get; set; }
    public string Status { get; set; } = "";
    public decimal Qty { get; set; }
    public decimal Alloc { get; set; }
    public decimal Free { get; set; }
    public int Locs { get; set; }
    public int Lpns { get; set; }
}

public sealed class LotHead
{
    public Guid LotId { get; set; }
    public string Code { get; set; } = "";
    public string Sku { get; set; } = "";
    public string Name { get; set; } = "";
    public string Uom { get; set; } = "";
    public string? Owner { get; set; }
    public DateTime? Mfg { get; set; }
    public DateTime? Exp { get; set; }
    public DateTime? Recv { get; set; }
    public int? Left { get; set; }
    public string Status { get; set; } = "";
    public string? Reason { get; set; }
    public decimal Qty { get; set; }
    public decimal Alloc { get; set; }
    public int Locs { get; set; }
    public int Lpns { get; set; }
    public string? SupplierLot { get; set; }
    public int? Shelf { get; set; }
    public string? Parent { get; set; }
    public string? RecvDoc { get; set; }
    public string? Attr1 { get; set; }
    public string? Attr2 { get; set; }
    public string? Attr3 { get; set; }
    public string? Attr4 { get; set; }
}

public sealed class LotStockRow
{
    public Guid StockId { get; set; }
    public long StockNo { get; set; }
    public string Loc { get; set; } = "";
    public string? Zone { get; set; }
    public string? Lpn { get; set; }
    public decimal Qty { get; set; }
    public decimal Alloc { get; set; }
    public string Status { get; set; } = "";
}

public sealed class LotOrderRow
{
    public string So { get; set; } = "";
    public Guid SoId { get; set; }
    public string? Shop { get; set; }
    public decimal Qty { get; set; }
    public string Stage { get; set; } = "";
}

public sealed class LotDetail
{
    public string Id { get; set; } = "";
    public string Kind => "lot";
    public LotHead Head { get; set; } = new();
    public List<LotStockRow> Stock { get; set; } = new();
    public List<LotOrderRow> Orders { get; set; } = new();
}

public sealed record LotSave(string? SupplierLot, DateTime? Mfg, DateTime? Exp, string? Attr1, string? Attr2, string? Attr3, string? Attr4);

// ---------------- LPN ----------------
public sealed class LpnListRow
{
    public string Id { get; set; } = "";
    public string No { get; set; } = "";
    public string Type { get; set; } = "";
    public string? Loc { get; set; }
    public string? Zone { get; set; }
    public string Status { get; set; } = "";
    public string? Lot { get; set; }
    public string? Owner { get; set; }
    public int Skus { get; set; }
    public decimal Qty { get; set; }
    public decimal? Kg { get; set; }
    public DateTime Created { get; set; }
}

public sealed class LpnHead
{
    public Guid PalletId { get; set; }
    public string Code { get; set; } = "";
    public string Type { get; set; } = "";
    public string? Loc { get; set; }
    public string? Zone { get; set; }
    public string Status { get; set; } = "";
    public string RawStatus { get; set; } = "";
    public string? Reason { get; set; }
    public string? Owner { get; set; }
    public int Skus { get; set; }
    public decimal Qty { get; set; }
    public decimal? Kg { get; set; }
    public DateTime Created { get; set; }
    public string? Parent { get; set; }
}

public sealed class LpnLineRow
{
    public Guid StockId { get; set; }
    public long StockNo { get; set; }
    public string Sku { get; set; } = "";
    public string Name { get; set; } = "";
    public string Uom { get; set; } = "";
    public string? Lot { get; set; }
    public DateTime? Exp { get; set; }
    public decimal Qty { get; set; }
    public decimal Alloc { get; set; }
}

public sealed class LedgerMini
{
    public long Seq { get; set; }
    public Guid Id { get; set; }
    public DateTime At { get; set; }
    public string Type { get; set; } = "";
    public string? Doc { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }
    public decimal Qty { get; set; }
    public decimal? Bal { get; set; }
    public string? By { get; set; }
    public bool Me { get; set; }
}

public sealed class LpnDetail
{
    public string Id { get; set; } = "";
    public string Kind => "lpn";
    public LpnHead Head { get; set; } = new();
    public List<LpnLineRow> Lines { get; set; } = new();
    public List<LedgerMini> Moves { get; set; } = new();
}

public sealed record LpnSplitLine(Guid StockId, decimal Qty);
public sealed record LpnSplit(string LpnType, string? ToLocation, List<LpnSplitLine> Lines);

// ---------------- move docs ----------------
public sealed class MoveListRow
{
    public Guid Id { get; set; }
    public string No { get; set; } = "";
    public string Type { get; set; } = "";
    public string Status { get; set; } = "";
    public int Lines { get; set; }
    public decimal Qty { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }
    public string? Who { get; set; }
    public DateTime Created { get; set; }
    public DateTime? Done { get; set; }
    public string? Reason { get; set; }
    public int Prio { get; set; }
}

public sealed class MoveHead
{
    public string Code { get; set; } = "";
    public string Type { get; set; } = "item";
    public string Status { get; set; } = "Open";
    public string? Reason { get; set; }
    public Guid? WhoId { get; set; }
    public string? Who { get; set; }
    public int Prio { get; set; } = 2;
    public DateTime Created { get; set; }
    public DateTime? Done { get; set; }
    public string? By { get; set; }
    public string? DoneBy { get; set; }
    public string? Note { get; set; }
    public bool Scan { get; set; } = true;
    public string? CancelReason { get; set; }
}

public sealed class MoveLineRow
{
    public Guid? Id { get; set; }
    public int No { get; set; }
    public Guid? StockId { get; set; }
    public Guid? PalletId { get; set; }
    public long? StockNo { get; set; }
    public string? From { get; set; }
    public string? Sku { get; set; }
    public string? Name { get; set; }
    public string? Uom { get; set; }
    public string? Lot { get; set; }
    public string? Lpn { get; set; }
    public decimal Qty { get; set; }
    public decimal Avail { get; set; }
    public string? To { get; set; }
    public decimal Done { get; set; }
    public string Status { get; set; } = "Open";
}

public sealed class MoveDetail
{
    public Guid? Id { get; set; }
    public MoveHead Head { get; set; } = new();
    public List<MoveLineRow> Lines { get; set; } = new();
}

public sealed class MovePickRow
{
    public Guid? StockId { get; set; }
    public Guid? PalletId { get; set; }
    public long? StockNo { get; set; }
    public string From { get; set; } = "";
    public string? Zone { get; set; }
    public string? Sku { get; set; }
    public string? Name { get; set; }
    public string? Uom { get; set; }
    public string? Lot { get; set; }
    public DateTime? Exp { get; set; }
    public string? Lpn { get; set; }
    public string? Owner { get; set; }
    public int Skus { get; set; }
    public decimal Avail { get; set; }
    public string? Blocked { get; set; }
}

public sealed record MoveUserPick(Guid Id, string Name);

// ---------------- ledger ----------------
public sealed class LedgerRow
{
    public long Seq { get; set; }
    public Guid Id { get; set; }
    public DateTime At { get; set; }
    public string Type { get; set; } = "";
    public string Grp { get; set; } = "";
    public string? Doc { get; set; }
    public string? DocType { get; set; }
    public Guid? DocId { get; set; }
    public Guid ProductId { get; set; }
    public string Sku { get; set; } = "";
    public string Name { get; set; } = "";
    public string Uom { get; set; } = "";
    public string? Owner { get; set; }
    public string? Lot { get; set; }
    public string? Lpn { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }
    public decimal Qty { get; set; }
    public decimal? Bal { get; set; }
    public string? By { get; set; }
    public string? Note { get; set; }
}

public sealed class LedgerDetail
{
    public Guid Id { get; set; }
    public LedgerRow Head { get; set; } = new();
    public List<LedgerMini> Near { get; set; } = new();
}
