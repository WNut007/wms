namespace WMS.DAL.Repositories.Oms;

public sealed record DeliveryPointRow(
    Guid Id, Guid OwnerId, string Region, string Name, string? Code, string RecipientName, string? RecipientPhone,
    string PostalCode, Guid? SubDistrictId, string AddressLine, bool IsActive, int Version,
    string? SubDistrictName, string? DistrictName, string? ProvinceName);

public sealed record DeliveryPointInput(
    Guid? Id, string Region, string Name, string? Code, string RecipientName, string? RecipientPhone,
    string PostalCode, Guid? SubDistrictId, string AddressLine, bool IsActive, int Version);

public sealed record OrderDraftRow(
    Guid Id, Guid OwnerId, string Status, string? HeaderJson, string? ResultJson, int LineCount,
    DateTime CreatedAt, DateTime? UpdatedAt, Guid? CreatedBy);

public sealed record OrderDraftSummary(Guid Id, int LineCount, string? RecipientName, DateTime CreatedAt, DateTime? UpdatedAt);

// LineNo = the line number (#) the user sees: rank of Position among lines not deleted.
public sealed record OrderDraftLineRow(
    long Id, int LineNo, int Seq, Guid? ProductId, string ProductCode, string ItemName, Guid? UomId, string? UomCode,
    decimal Quantity, decimal? UnitPrice, decimal LineDiscount, decimal? WeightKg, Guid? DeliveryPointId,
    string? LotCriteria = null, string LineKind = "Item", long? ParentLineId = null, Guid? BomId = null,
    decimal? QtyPerKit = null, decimal? PriceShare = null, int? SubNo = null);

// Virtual kit (BOM) explode: the active BOM of a kit product, read when the kit is keyed into an order.
public sealed record KitBomLine(Guid ComponentProductId, decimal QtyBase, bool IsGift, decimal? PricePct, decimal? CostPrice, decimal? SellPrice);
public sealed record KitBom(Guid BomId, string PriceSplit, IReadOnlyList<KitBomLine> Lines);

// One component line of an exploded kit: same shape as a line + its share of the kit.
public sealed record NewKitComponentLine(NewOrderDraftLine Line, decimal QtyPerKit, decimal PriceShare);

public sealed record OrderDraftTotals(int Lines, decimal Quantity, decimal WeightKg, int NoWeight, decimal Amount);

public sealed record OrderDraftLinePage(IReadOnlyList<OrderDraftLineRow> Rows, int Filtered, OrderDraftTotals Totals);

public sealed record NewOrderDraftLine(
    Guid? ProductId, string ProductCode, string ItemName, Guid? UomId, string? UomCode, decimal Quantity,
    decimal? UnitPrice, decimal LineDiscount, decimal? WeightKg, Guid? DeliveryPointId, string? LotCriteria = null);

// Full values of one line after an edit; also what an undo writes back.
public sealed record OrderDraftLineValues(
    long Id, Guid? UomId, string? UomCode, decimal Quantity, decimal? UnitPrice, decimal LineDiscount,
    decimal? WeightKg, Guid? DeliveryPointId, string? LotCriteria = null);

public sealed record ProductCodeName(string Code, string Name);
