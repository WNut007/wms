namespace WMS.DAL.Repositories.Inventory.Kitting;

// Kitting work orders (migration 109). Read shapes for the list / pane + work shapes for KitWorkOrderService.

public sealed class KitWoListRow
{
    public Guid Id { get; set; }
    public string No { get; set; } = "";
    public string Type { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Owner { get; set; }
    public string Kit { get; set; } = "";
    public string KitName { get; set; } = "";
    public decimal Planned { get; set; }
    public decimal Produced { get; set; }
    public string? Station { get; set; }
    public DateTime? Due { get; set; }
    public int Prio { get; set; }
    public DateTime Created { get; set; }
    public int Total { get; set; }
}

public sealed class KitWoHead
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Type { get; set; } = "Assemble";
    public string Status { get; set; } = "Draft";
    public Guid OwnerId { get; set; }
    public string? Owner { get; set; }
    public Guid KitProductId { get; set; }
    public string KitCode { get; set; } = "";
    public string KitName { get; set; } = "";
    public string? KitTracking { get; set; }
    public string? Uom { get; set; }
    public Guid BomId { get; set; }
    public int BomVersion { get; set; }
    public string? ExpiryRule { get; set; }
    public decimal Planned { get; set; }
    public decimal Produced { get; set; }
    public Guid? StationId { get; set; }
    public string? Station { get; set; }
    public Guid? OutputLocId { get; set; }
    public string? OutputLoc { get; set; }
    public string? LotNo { get; set; }
    public DateTime? Expiry { get; set; }
    public DateTime? Due { get; set; }
    public int Prio { get; set; } = 2;
    public string? Note { get; set; }
    public DateTime? Released { get; set; }
    public DateTime? Started { get; set; }
    public DateTime? Completed { get; set; }
    public DateTime? Cancelled { get; set; }
    public string? CancelReason { get; set; }
    public string? CloseNote { get; set; }
    public DateTime Created { get; set; }
    public string? By { get; set; }
}

public sealed class KitWoLine
{
    public Guid Id { get; set; }
    public int LineNo { get; set; }
    public decimal ScrapPct { get; set; }
    public Guid ProductId { get; set; }
    public string Sku { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Uom { get; set; }
    public string? SubKit { get; set; }
    public decimal Per { get; set; }
    public decimal Required { get; set; }
    public decimal Allocated { get; set; }
    public decimal Consumed { get; set; }
    public decimal Scrap { get; set; }
    public bool IsPackaging { get; set; }
    public decimal Avail { get; set; }       // free stock in the warehouse now (Draft: can it be released?)
    public string? Lots { get; set; }        // reserved lots · expiry
    public string? From { get; set; }        // reserved locations · qty
}

public sealed class KitWoOutput
{
    public Guid Id { get; set; }
    public int BatchNo { get; set; }
    public decimal Qty { get; set; }
    public string? Lot { get; set; }
    public string? Loc { get; set; }
    public string? Note { get; set; }
    public string? By { get; set; }
    public DateTime At { get; set; }
}

public sealed class KitWoTrace
{
    public int BatchNo { get; set; }
    public string? OutputLot { get; set; }
    public string Sku { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Lot { get; set; }
    public DateTime? Expiry { get; set; }
    public decimal Qty { get; set; }
}

public sealed class KitWoDetail
{
    public KitWoHead Head { get; set; } = new();
    public List<KitWoLine> Lines { get; set; } = new();
    public List<KitWoOutput> Outputs { get; set; } = new();
    public List<KitWoTrace> Trace { get; set; } = new();
}

// kit picker on a new work order: Assembled kits with an Active BOM
public sealed class KitPickRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public Guid OwnerId { get; set; }
    public string? Owner { get; set; }
    public Guid BomId { get; set; }
    public int Version { get; set; }
    public string? Station { get; set; }
    public decimal Buildable { get; set; }   // whole kits the free component stock allows now
    public decimal OnHand { get; set; }      // free kit stock in this warehouse (what a de-kit order can take apart)
}

// Component of the kit's Active BOM, Virtual sub-kits exploded to their parts (gifts included).
public sealed class KitComponent
{
    public Guid ProductId { get; set; }
    public string Sku { get; set; } = "";
    public string Name { get; set; } = "";
    public Guid UomId { get; set; }
    public string? Uom { get; set; }
    public decimal Per { get; set; }
    /// <summary>BOM scrap allowance (%) reserved on top of Per x planned; sub-kit lines combine both levels.</summary>
    public decimal ScrapPct { get; set; }
    public bool IsPackaging { get; set; }
    public Guid? FromKitProductId { get; set; }
    public string? SubKit { get; set; }
    public decimal Avail { get; set; }

    /// <summary>Quantity to reserve for <paramref name="planned"/> kits: Per x planned plus the scrap allowance.
    /// Whole-unit needs stay whole (a 2% allowance on 5 pieces reserves 6, not 5.1).</summary>
    public static decimal Required(decimal per, decimal scrapPct, decimal planned)
    {
        var bom = Math.Round(per * planned, 4, MidpointRounding.AwayFromZero);
        if (scrapPct <= 0) return bom;
        var total = bom * (1 + scrapPct / 100m);
        return bom == Math.Floor(bom) ? Math.Ceiling(total) : Math.Round(total, 4, MidpointRounding.AwayFromZero);
    }
}

public sealed record KitWoSave(Guid? KitProductId, decimal Planned, string? Station, string? OutputLoc, string? LotNo,
    DateTime? Expiry, DateTime? Due, int Prio, string? Note, string? Type = null);

// ---- work shapes (service) ----
public sealed class KitWoWork
{
    public Guid Id { get; set; }
    public string WoNumber { get; set; } = "";
    public string WoType { get; set; } = "Assemble";
    public string Status { get; set; } = "";
    public Guid OwnerId { get; set; }
    public Guid WarehouseId { get; set; }
    public Guid KitProductId { get; set; }
    public Guid UomId { get; set; }
    public string KitCode { get; set; } = "";
    public string? KitTracking { get; set; }
    public int ShelfLifeDays { get; set; }
    public string ExpiryRule { get; set; } = "MinComponent";
    public decimal PlannedQty { get; set; }
    public decimal ProducedQty { get; set; }
    public Guid? StationLocationId { get; set; }
    public Guid? OutputLocationId { get; set; }
    public string? OutputLotNo { get; set; }
    public DateTime? OutputExpiry { get; set; }
    public List<KitWoLineWork> Lines { get; set; } = new();
}

public sealed class KitWoLineWork
{
    public Guid Id { get; set; }
    public int LineNo { get; set; }
    public Guid ProductId { get; set; }
    public string Sku { get; set; } = "";
    public string? Tracking { get; set; }
    public Guid UomId { get; set; }
    public decimal QtyPerKit { get; set; }
    public decimal RequiredQty { get; set; }
    public decimal AllocatedQty { get; set; }
    public decimal ConsumedQty { get; set; }
    public decimal ScrapQty { get; set; }
    public List<KitWoAllocWork> Allocs { get; set; } = new();
}

public sealed class KitWoAllocWork
{
    public Guid Id { get; set; }
    public Guid WorkOrderLineId { get; set; }
    public Guid StockId { get; set; }
    public decimal Qty { get; set; }
    public decimal ConsumedQty { get; set; }
    public Guid LocationId { get; set; }
    public Guid? LotId { get; set; }
    public Guid? PalletId { get; set; }
    public Guid OwnerId { get; set; }
    public Guid UomId { get; set; }
    public decimal Left => Qty - ConsumedQty;
}

public sealed record KitGenealogyRow(Guid ComponentProductId, Guid? ComponentLotId, decimal Qty);
