namespace WMS.BLL.Services.Oms;

// One keyed (manual) or imported order before it is resolved against the
// Owner's catalogue and the Thai address tables.
public sealed class OffPlatformOrderRequest
{
    public Guid OwnerId { get; set; }
    public string? ReferenceNo { get; set; }        // customer's own reference, optional
    public DateTime OrderedAt { get; set; }
    public DateTime? ShipByDeadline { get; set; }
    public string RecipientName { get; set; } = "";
    public string? RecipientPhone { get; set; }
    public string PostalCode { get; set; } = "";
    public Guid? SubDistrictId { get; set; }
    public string? SubDistrictName { get; set; }    // import: resolved by name when no Id
    public string AddressLine { get; set; } = "";
    public string DeliveryMethod { get; set; } = "Carrier";
    public string PaymentMethod { get; set; } = "Prepaid";
    public decimal ShippingFee { get; set; }
    public decimal OrderDiscount { get; set; }
    public string? Note { get; set; }
    public List<OffPlatformOrderLineRequest> Lines { get; set; } = new();
}

public sealed class OffPlatformOrderLineRequest
{
    public Guid? ProductId { get; set; }
    public string? ProductCode { get; set; }        // import: code, owner SKU or barcode
    public Guid? UomId { get; set; }
    public string? UomCode { get; set; }            // import: UOM code, blank = base UOM
    public decimal Quantity { get; set; }
    public decimal? UnitPrice { get; set; }         // blank = Owner price list
    public decimal LineDiscount { get; set; }
    // Lot match criteria (JSON {"Attr01":"x"}): allocation only takes lots with these values. Blank = any lot.
    public string? LotCriteria { get; set; }
    // Virtual kit (order entry grid): Kit = the kit line, Component = one of its parts; ParentIndex = index of the Kit line.
    public string LineKind { get; set; } = "Item";
    public int? ParentIndex { get; set; }
    public Guid? BomId { get; set; }
    public decimal? QtyPerKit { get; set; }
    public decimal? PriceShare { get; set; }
}

public sealed record OrderProblem(string Field, string Message, bool IsWarning = false, int? LineIndex = null);

public sealed record CreateOrderResult(bool Ok, Guid? OrderId, string? OrderNumber, IReadOnlyList<OrderProblem> Problems)
{
    public static CreateOrderResult Fail(IReadOnlyList<OrderProblem> problems) => new(false, null, null, problems);
}
