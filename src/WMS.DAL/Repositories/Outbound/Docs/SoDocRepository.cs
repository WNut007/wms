using System.Data;
using Dapper;
using WMS.Common.Multitenancy;
using WMS.DAL.Common;

namespace WMS.DAL.Repositories.Outbound.Docs;

// Outbound order screen (/Outbound/Orders, new WMS shell): list -> pane, KPI strip by work
// stage, batch allocation by criteria. Quantities are BASE units (stock is kept in base).
//
// Stages (tabs): alloc = Open + Allocating, ready = Allocated, pick = Picking,
// pack = Picked + PartiallyPicked, ship = Packed. Other statuses (Draft / Shipped / Cancelled)
// are reached through the "other status" filter, like the OMS order list.
//
// Index use: warehouse + status (+ default sort) -> IX_SalesOrders_Wh_Status_ShipBy / IX_SalesOrders_Status;
// ship-by window -> IX_SalesOrders_ShipByDeadline; SO no search -> IX_SalesOrders_SoNumber;
// OMS link -> UX_FulfillmentOrders_SalesOrder (INCLUDE ChannelOrderId); lines per SO -> UQ (SalesOrderId, LineNumber).
public interface ISoDocRepository
{
    Task<PagedResult<SoListRow>> GetPagedAsync(SoFilter filter, CancellationToken ct = default);
    Task<IReadOnlyList<SoStatusCount>> GetStatusCountsAsync(SoFilter filter, CancellationToken ct = default);
    Task<SoDetail?> GetAsync(Guid id, CancellationToken ct = default);
    // Lots in the order's warehouse whose values match the line's lot criteria (with qty still free).
    Task<IReadOnlyList<SoLotMatchRow>> GetLotMatchesAsync(Guid lineId, CancellationToken ct = default);
    Task<SoLookups> GetLookupsAsync(CancellationToken ct = default);
    Task<SoBatchPreview> PreviewBatchAsync(SoBatchCriteria c, CancellationToken ct = default);
}

public interface ISoDocRepositoryFactory
{
    ISoDocRepository For(Guid tenantId);
}

public sealed class SoDocRepositoryFactory : ISoDocRepositoryFactory
{
    private readonly ITenantConnectionFactory _cf;
    public SoDocRepositoryFactory(ITenantConnectionFactory cf) => _cf = cf;
    public ISoDocRepository For(Guid tenantId) => new SoDocRepository(_cf.CreateConnection(tenantId));
}

public sealed record SoFilter(
    string? Search, string? Tab, Guid? OwnerId, string? Channel, string? Carrier, string? Due, Guid? WarehouseId,
    int Page = 1, int PageSize = 50, string? Sort = null);

public sealed record SoStatusCount(string Status, int Count);

public class SoListRow
{
    public Guid Id { get; set; }
    public string SoNumber { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTime OrderDate { get; set; }
    public DateTime? ShipByDeadline { get; set; }
    public DateTime CreatedAt { get; set; }
    public string? CustomerCode { get; set; }
    public string? CustomerName { get; set; }
    public int CustomerPriority { get; set; }
    public string WarehouseCode { get; set; } = "";
    public string? OwnerCode { get; set; }
    public int OwnerCount { get; set; }
    public int LineCount { get; set; }
    public decimal Ordered { get; set; }
    public decimal Allocated { get; set; }
    public decimal Picked { get; set; }
    public string? ChannelCode { get; set; }
    public string? ChannelName { get; set; }
    public string? ShopName { get; set; }
    public string? ChannelOrderNo { get; set; }
    public string? Carrier { get; set; }
}

public sealed class SoHeadRow : SoListRow
{
    public string? Notes { get; set; }
    public DateTime? RequestedShipDate { get; set; }
    public string? FulfillmentNumber { get; set; }
    public string? RecipientName { get; set; }
    public string? RecipientPhone { get; set; }
    public string? Address { get; set; }
    public string? PaymentMethod { get; set; }
    public decimal? CodAmount { get; set; }
}

public sealed class SoDetail
{
    // Labels of the lot keys used on this order's lines (from the Storer's lot template).
    public Dictionary<string, string> LotLabels { get; set; } = new();
    public SoListRow Head { get; set; } = new();
    public string? Notes { get; set; }
    public DateTime? RequestedShipDate { get; set; }
    public string? FulfillmentNumber { get; set; }
    public string? RecipientName { get; set; }
    public string? RecipientPhone { get; set; }
    public string? Address { get; set; }
    public string? PaymentMethod { get; set; }
    public decimal? CodAmount { get; set; }
    public List<SoLineRow> Lines { get; set; } = new();
    public List<SoAllocRow> Allocations { get; set; } = new();
    public List<SoDocRef> Docs { get; set; } = new();
    // Serials scanned for this order (read-only here; scanning happens at pick and at the pack station).
    public List<SoSerialRow> Serials { get; set; } = new();
}

public sealed class SoSerialRow
{
    public Guid SalesOrderLineId { get; set; }
    // Set when scanned while picking (ties the serial to its allocation / LPN); null = scanned at the pack station.
    public Guid? AllocationId { get; set; }
    public string SerialNo { get; set; } = "";
    // Picked | Packed | Shipped
    public string Stage { get; set; } = "";
    public string? CartonNumber { get; set; }
    public DateTime At { get; set; }
}

public sealed class SoLineRow
{
    public Guid Id { get; set; }
    public int LineNumber { get; set; }
    public string ProductCode { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string? OwnerCode { get; set; }
    public decimal? OrderQuantity { get; set; }
    public string? OrderUomCode { get; set; }
    public decimal Ordered { get; set; }
    public string BaseUomCode { get; set; } = "";
    public decimal Allocated { get; set; }
    public decimal Picked { get; set; }
    public decimal Free { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public Guid ProductId { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public Guid OwnerId { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public string? LotCriteria { get; set; }
    // Lot match values typed on the order (key -> value); empty = any lot. Free = matching usable qty then.
    public IReadOnlyDictionary<string, string> Lot { get; set; } = new Dictionary<string, string>();
    public int? LotMatchCount { get; set; }
    // Virtual kit component: which kit (group = OMS kit line number) and how many kits.
    public int? KitGroupNo { get; set; }
    public string? KitCode { get; set; }
    public string? KitName { get; set; }
    public decimal? KitQuantity { get; set; }
    public decimal? QtyPerKit { get; set; }
}

public sealed class SoLotMatchRow
{
    public string LotNumber { get; set; } = "";
    public DateTime? ExpiryDate { get; set; }
    public string? Attr01 { get; set; } public string? Attr02 { get; set; } public string? Attr03 { get; set; } public string? Attr04 { get; set; }
    public string? Attr05 { get; set; } public string? Attr06 { get; set; } public string? Attr07 { get; set; } public string? Attr08 { get; set; }
    public string? Attr09 { get; set; } public string? Attr10 { get; set; }
    public string LocationCode { get; set; } = "";
    public decimal Available { get; set; }
    // false = lot on hold / expired status, bin blocked, or quarantine / transit zone: allocation skips it.
    public bool Usable { get; set; }
    public string? Why { get; set; }
}

public sealed class SoAllocRow
{
    public Guid Id { get; set; }
    public Guid SalesOrderLineId { get; set; }
    public int LineNumber { get; set; }
    public string ProductCode { get; set; } = "";
    public string LocationCode { get; set; } = "";
    public string? ZoneCode { get; set; }
    public string? LotNumber { get; set; }
    public DateTime? ExpiryDate { get; set; }
    public string? PalletNumber { get; set; }
    public decimal Quantity { get; set; }
    public string Status { get; set; } = "";
    public DateTime AllocatedAt { get; set; }
    // lot attribute values of the allocated lot (shown under the order line, per lot column)
    public string? Attr01 { get; set; }
    public string? Attr02 { get; set; }
    public string? Attr03 { get; set; }
    public string? Attr04 { get; set; }
    public string? Attr05 { get; set; }
    public string? Attr06 { get; set; }
    public string? Attr07 { get; set; }
    public string? Attr08 { get; set; }
    public string? Attr09 { get; set; }
    public string? Attr10 { get; set; }
    public string? SupplierLotNumber { get; set; }
}

public sealed record SoDocRef(string Kind, Guid Id, string Number, string Status, DateTime At, string? Extra);

public sealed record SoLookupItem(string Id, string Code, string Name);

public sealed class SoLookups
{
    public List<SoLookupItem> Owners { get; set; } = new();
    public List<SoLookupItem> Channels { get; set; } = new();
    public List<string> Carriers { get; set; } = new();
    public List<SoLookupItem> Shops { get; set; } = new();      // Id = shop id, Code = channel code
    public List<string> Provinces { get; set; } = new();
}

// Batch allocation criteria. Scope is always Open + Allocating orders of one warehouse.
public sealed record SoBatchCriteria(
    Guid WarehouseId, Guid? OwnerId, string? Channel, string? Carrier, DateTime? ShipByUntil, bool OverdueOnly,
    string? OrderType, string? Sku, int? MinPriority, string? Order, bool FullOnly, int Limit = 500,
    Guid? ShopId = null, string? Province = null, string? FullMode = null, IReadOnlyCollection<Guid>? Ids = null)
{
    // config = follow the order configuration (Storer / shop AllocateMode); full / partial = override for this run.
    public string EffectiveFullMode => FullMode is "config" or "full" or "partial" ? FullMode : FullOnly ? "full" : "partial";
}

public sealed class SoBatchPreview
{
    public int Orders { get; set; }
    public int Lines { get; set; }
    public decimal Qty { get; set; }
    public int Full { get; set; }
    public int Partial { get; set; }
    public int None { get; set; }
    public List<SoBatchRow> Rows { get; set; } = new();
}

public sealed class SoBatchRow
{
    public Guid Id { get; set; }
    public string SoNumber { get; set; } = "";
    public string? CustomerName { get; set; }
    public string? ChannelName { get; set; }
    public DateTime? ShipByDeadline { get; set; }
    public int LineCount { get; set; }
    public decimal Need { get; set; }
    public decimal CanAllocate { get; set; }
    public string Outcome { get; set; } = "";   // full | partial | none
    public string AllocateMode { get; set; } = "Partial"; // order configuration (shop > Storer), Partial | FullOnly
    public bool FullOnly { get; set; }                     // effective for this run
}

internal sealed class SoDocRepository : ISoDocRepository
{
    private readonly IDbConnection _db;
    public SoDocRepository(IDbConnection db) => _db = db;

    public static readonly Dictionary<string, string[]> Tabs = new()
    {
        ["active"] = new[] { "Open", "Allocating", "Allocated", "Picking", "Picked", "PartiallyPicked", "Packed" },
        ["alloc"] = new[] { "Open", "Allocating" },
        ["ready"] = new[] { "Allocated" },
        ["pick"] = new[] { "Picking" },
        ["pack"] = new[] { "Picked", "PartiallyPicked" },
        ["ship"] = new[] { "Packed" },
        ["draft"] = new[] { "Draft" },
        ["shipped"] = new[] { "Shipped" },
        ["cancel"] = new[] { "Cancelled" },
    };

    private static readonly Dictionary<string, string> SortCols = new()
    {
        ["so"] = "so.SoNumber",
        ["od"] = "so.OrderDate",
        ["sb"] = "so.ShipByDeadline",
        ["cust"] = "c.Name",
        ["lines"] = "a.LineCount",
        ["qty"] = "a.Ordered",
        ["alloc"] = "CASE WHEN a.Ordered > 0 THEN a.Allocated / a.Ordered ELSE 0 END",
        ["st"] = "so.Status",
    };

    private const string From = @"
        FROM outbound.SalesOrders so
        JOIN master.Warehouses w ON w.Id = so.WarehouseId
        LEFT JOIN master.Customers c ON c.Id = so.CustomerId
        OUTER APPLY (SELECT COUNT(*) AS LineCount, SUM(l.OrderedQuantity) AS Ordered, SUM(l.AllocatedQuantity) AS Allocated,
                            SUM(l.PickedQuantity) AS Picked
                     FROM outbound.SalesOrderLines l WHERE l.SalesOrderId = so.Id) a
        OUTER APPLY (SELECT MIN(o.Code) AS OwnerCode, COUNT(DISTINCT l.OwnerId) AS OwnerCount
                     FROM outbound.SalesOrderLines l JOIN master.Owners o ON o.Id = l.OwnerId WHERE l.SalesOrderId = so.Id) ow
        OUTER APPLY (SELECT TOP 1 fo.FulfillmentNumber, fo.CarrierName, co.PlatformCarrierName, co.ExternalOrderNumber, co.ExternalOrderId,
                            co.RecipientName, co.RecipientPhone, co.PaymentMethod, fo.CodAmount,
                            CONCAT_WS(' ', co.AddressLine, co.SubDistrict, co.District, co.Province, co.PostalCode) AS Address,
                            ch.Code AS ChannelCode, ch.Name AS ChannelName, sh.ShopName, co.ShopId, co.Province,
                            CASE WHEN sh.AllocateMode IN ('Partial','FullOnly') THEN sh.AllocateMode
                                 ELSE ISNULL(os.AllocateMode, 'Partial') END AS AllocateMode
                     FROM oms.FulfillmentOrders fo
                     JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId
                     LEFT JOIN master.Channels ch ON ch.Id = co.ChannelId
                     LEFT JOIN oms.Shops sh ON sh.Id = co.ShopId
                     LEFT JOIN oms.OwnerSettings os ON os.OwnerId = fo.OwnerId
                     WHERE fo.SalesOrderId = so.Id) x";

    private const string Cols = @"
        so.Id, so.SoNumber, so.Status, so.OrderDate, so.ShipByDeadline, so.CreatedAt,
        c.Code AS CustomerCode, c.Name AS CustomerName, ISNULL(c.AllocationPriority, 0) AS CustomerPriority, w.Code AS WarehouseCode,
        ow.OwnerCode, ISNULL(ow.OwnerCount, 0) AS OwnerCount,
        ISNULL(a.LineCount, 0) AS LineCount, ISNULL(a.Ordered, 0) AS Ordered, ISNULL(a.Allocated, 0) AS Allocated, ISNULL(a.Picked, 0) AS Picked,
        x.ChannelCode, x.ChannelName, x.ShopName, COALESCE(x.ExternalOrderNumber, x.ExternalOrderId) AS ChannelOrderNo,
        COALESCE(x.CarrierName, x.PlatformCarrierName) AS Carrier";

    // List filters are built from only the active predicates (speed review 2026-12-17): the old catch-all
    // "(@x IS NULL OR ...)" WHERE forced one generic plan that computed every OUTER APPLY for every order before
    // paging/counting (~350 ms CPU-heavy per query at 100k orders). Now: counts run on a lean FROM (apply x only when
    // a channel/carrier/search filter needs it); the page picks 50 Ids first, then the applies run for those 50 only.
    private const string XApply = @"
        OUTER APPLY (SELECT TOP 1 fo.FulfillmentNumber, fo.CarrierName, co.PlatformCarrierName, co.ExternalOrderNumber, co.ExternalOrderId,
                            ch.Code AS ChannelCode
                     FROM oms.FulfillmentOrders fo
                     JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId
                     LEFT JOIN master.Channels ch ON ch.Id = co.ChannelId
                     WHERE fo.SalesOrderId = so.Id) x";

    private const string AApply = @"
        OUTER APPLY (SELECT COUNT(*) AS LineCount, SUM(l.OrderedQuantity) AS Ordered, SUM(l.AllocatedQuantity) AS Allocated
                     FROM outbound.SalesOrderLines l WHERE l.SalesOrderId = so.Id) a";

    private const string LocalTomorrow =
        "DATEADD(HOUR, -7, DATEADD(DAY, 1, CAST(CAST(DATEADD(HOUR, 7, SYSUTCDATETIME()) AS DATE) AS DATETIME2)))";

    // Status/code columns are varchar: ANSI parameters let SQL seek instead of converting every row.
    private static DbString Ansi(string v) => new() { Value = v, IsAnsi = true, Length = 30 };

    private sealed record ListQuery(string Pre, string From, string Where, DynamicParameters Args);

    private static ListQuery Build(SoFilter f, bool withTab, bool needA)
    {
        var search = string.IsNullOrWhiteSpace(f.Search) ? null : f.Search.Trim();
        var channel = string.IsNullOrWhiteSpace(f.Channel) ? null : f.Channel;
        var carrier = string.IsNullOrWhiteSpace(f.Carrier) ? null : f.Carrier;
        var p = new DynamicParameters();
        var w = new List<string>();
        var pre = "";
        if (f.WarehouseId is { } wh) { w.Add("so.WarehouseId = @wh"); p.Add("wh", wh); }
        if (withTab && f.Tab is not null && Tabs.TryGetValue(f.Tab, out var st)) { w.Add("so.Status IN @statuses"); p.Add("statuses", st.Select(Ansi).ToList()); }
        if (f.OwnerId is { } owner)
        {
            w.Add("EXISTS (SELECT 1 FROM outbound.SalesOrderLines l WHERE l.SalesOrderId = so.Id AND l.OwnerId = @ownerId)");
            p.Add("ownerId", owner);
        }
        if (channel is not null) { w.Add("x.ChannelCode = @channel"); p.Add("channel", Ansi(channel)); }
        if (carrier is not null) { w.Add("COALESCE(x.CarrierName, x.PlatformCarrierName) = @carrier"); p.Add("carrier", carrier, DbType.String, size: 100); }
        switch (f.Due)
        {
            case "late": w.Add("so.ShipByDeadline < SYSUTCDATETIME()"); break;
            case "today": w.Add($"so.ShipByDeadline >= SYSUTCDATETIME() AND so.ShipByDeadline < {LocalTomorrow}"); break;
            case "tomorrow": w.Add($"so.ShipByDeadline >= {LocalTomorrow} AND so.ShipByDeadline < DATEADD(DAY, 1, {LocalTomorrow})"); break;
        }
        if (search is not null)
        {
            // Matches from customers / OMS orders / product codes are collected once into @hit, then the list
            // filter is a plain key lookup (an OR of semi-joins made the optimizer loop per order: 3M reads).
            pre = @"DECLARE @hit TABLE (Id UNIQUEIDENTIFIER PRIMARY KEY);
                INSERT @hit SELECT so.Id FROM outbound.SalesOrders so WHERE so.CustomerId IN
                    (SELECT c.Id FROM master.Customers c WHERE c.Name LIKE @like OR c.Code LIKE @likeA)
                UNION SELECT fo.SalesOrderId FROM oms.FulfillmentOrders fo JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId
                    WHERE fo.SalesOrderId IS NOT NULL AND (fo.FulfillmentNumber LIKE @likeA
                          OR co.ExternalOrderNumber LIKE @likeA OR co.ExternalOrderId LIKE @likeA)
                UNION SELECT l.SalesOrderId FROM outbound.SalesOrderLines l
                    WHERE l.ProductId IN (SELECT p.Id FROM master.Products p WHERE p.Code LIKE @likeA);";
            w.Add("(so.SoNumber LIKE @likeA OR so.Id IN (SELECT Id FROM @hit))");
            p.Add("like", $"%{search}%");
            // Codes/numbers are varchar: an ANSI parameter keeps the comparison free of per-row conversion.
            p.Add("likeA", new DbString { Value = $"%{search}%", IsAnsi = true, Length = 200 });
        }
        var needX = channel is not null || carrier is not null;
        var from = "FROM outbound.SalesOrders so"
                   + (needX ? XApply : "")
                   + (needA ? AApply : "");
        return new ListQuery(pre, from, w.Count == 0 ? "" : "WHERE " + string.Join(" AND ", w), p);
    }

    public async Task<PagedResult<SoListRow>> GetPagedAsync(SoFilter f, CancellationToken ct = default)
    {
        var page = Math.Max(1, f.Page);
        var size = Math.Clamp(f.PageSize, 1, WMS.DAL.Common.ExportLimit.Max);
        var sortKey = f.Sort?.TrimStart('-');
        var needA = sortKey is "lines" or "qty" or "alloc";
        var needC = sortKey is "cust";
        var q = Build(f, true, needA);
        var from = needC ? q.From.Replace("FROM outbound.SalesOrders so",
            "FROM outbound.SalesOrders so LEFT JOIN master.Customers c ON c.Id = so.CustomerId") : q.From;
        var args = q.Args;
        args.Add("skip", (page - 1) * size);
        args.Add("take", size);
        var order = ListSort.OrderBy(f.Sort, SortCols, "so.ShipByDeadline ASC, so.OrderDate DESC, so.SoNumber DESC");
        // Outer ORDER BY repeats the sort on the 50 picked rows (same column aliases exist there: so, c, a).
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition($@"
            {q.Pre}
            SELECT COUNT(*) {q.From} {q.Where};
            WITH pg AS (
                SELECT so.Id {from} {q.Where}
                ORDER BY {order}
                OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY)
            SELECT {Cols} {From}
            JOIN pg ON pg.Id = so.Id
            ORDER BY {order};", args, cancellationToken: ct));
        var total = await multi.ReadSingleAsync<int>();
        var items = (await multi.ReadAsync<SoListRow>()).AsList();
        return new PagedResult<SoListRow> { Items = items, Total = total, Page = page, PageSize = size, TotalPages = Math.Max(1, (int)Math.Ceiling(total / (double)size)) };
    }

    public async Task<IReadOnlyList<SoStatusCount>> GetStatusCountsAsync(SoFilter f, CancellationToken ct = default)
    {
        var q = Build(f, false, false);
        var rows = await _db.QueryAsync<SoStatusCount>(new CommandDefinition(
            $"{q.Pre} SELECT so.Status, COUNT(*) AS Count {q.From} {q.Where} GROUP BY so.Status", q.Args, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<SoDetail?> GetAsync(Guid id, CancellationToken ct = default)
    {
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition($@"
            SELECT {Cols}, so.Notes, so.RequestedShipDate, x.FulfillmentNumber, x.RecipientName, x.RecipientPhone, x.Address,
                   x.PaymentMethod, x.CodAmount
            {From} WHERE so.Id = @id;
            SELECT l.Id, l.LineNumber, p.Code AS ProductCode, p.Name AS ProductName, o.Code AS OwnerCode,
                   l.OrderQuantity, ou.Code AS OrderUomCode, l.OrderedQuantity AS Ordered, bu.Code AS BaseUomCode,
                   l.AllocatedQuantity AS Allocated, l.PickedQuantity AS Picked,
                   ISNULL((SELECT SUM(s.QuantityOnHand - s.QuantityAllocated) FROM inventory.Stock s
                           JOIN master.Locations loc ON loc.Id = s.LocationId
                           WHERE s.ProductId = l.ProductId AND s.OwnerId = l.OwnerId AND loc.WarehouseId = so.WarehouseId), 0) AS Free,
                   l.ProductId, l.OwnerId, l.LotCriteria,
                   l.KitGroupNo, kp.Code AS KitCode, kp.Name AS KitName, l.KitQuantity, l.QtyPerKit
            FROM outbound.SalesOrderLines l
            JOIN outbound.SalesOrders so ON so.Id = l.SalesOrderId
            JOIN master.Products p ON p.Id = l.ProductId
            LEFT JOIN master.Products kp ON kp.Id = l.KitProductId
            LEFT JOIN master.Owners o ON o.Id = l.OwnerId
            LEFT JOIN master.UnitsOfMeasure ou ON ou.Id = l.OrderUomId
            JOIN master.UnitsOfMeasure bu ON bu.Id = l.UomId
            WHERE l.SalesOrderId = @id ORDER BY l.LineNumber;
            SELECT oa.Id, l.Id AS SalesOrderLineId, l.LineNumber, p.Code AS ProductCode, loc.Code AS LocationCode, z.Code AS ZoneCode,
                   lot.LotNumber, lot.ExpiryDate, pl.PalletNumber, oa.AllocatedQuantity AS Quantity, oa.Status, oa.AllocatedAt,
                   lot.SupplierLotNumber, lot.Attr01, lot.Attr02, lot.Attr03, lot.Attr04, lot.Attr05,
                   lot.Attr06, lot.Attr07, lot.Attr08, lot.Attr09, lot.Attr10
            FROM outbound.OrderAllocations oa
            JOIN outbound.SalesOrderLines l ON l.Id = oa.SalesOrderLineId
            JOIN master.Products p ON p.Id = l.ProductId
            JOIN inventory.Stock s ON s.Id = oa.StockId
            JOIN master.Locations loc ON loc.Id = s.LocationId
            LEFT JOIN master.Zones z ON z.Id = loc.ZoneId
            LEFT JOIN inventory.Lots lot ON lot.Id = s.LotId
            LEFT JOIN inventory.Pallets pl ON pl.Id = s.PalletId
            WHERE l.SalesOrderId = @id AND oa.Status <> 'Released'
            ORDER BY l.LineNumber, oa.AllocatedAt, loc.Code;
            SELECT 'pick' AS Kind, t.Id, t.PickNumber AS Number, t.Status, t.GeneratedAt AS At, CAST(NULL AS NVARCHAR(200)) AS Extra
              FROM outbound.PickTasks t WHERE t.SalesOrderId = @id
            UNION ALL
            SELECT 'pack', t.Id, t.PackNumber, t.Status, t.GeneratedAt, NULL FROM outbound.PackTasks t WHERE t.SalesOrderId = @id
            UNION ALL
            SELECT 'ship', s.Id, s.ShipmentNumber, s.Status, s.GeneratedAt, CONCAT_WS(' · ', s.CarrierName, s.TrackingNumber)
              FROM outbound.Shipments s WHERE s.SalesOrderId = @id
            ORDER BY At;
            -- serials: pick scans via the allocation (IX_OrderAllocations_Line, IX_PickTaskLines_Allocation,
            -- PK_PickTaskLineSerials), pack scans via the line (IX_PackTaskLines_SalesOrderLine,
            -- IX_CartonLines_PackTaskLine, PK_CartonLineSerials); serial / carton by PK.
            SELECT l.Id AS SalesOrderLineId, oa.Id AS AllocationId, sn.SerialNo, pts.Status AS Stage,
                   CAST(NULL AS VARCHAR(50)) AS CartonNumber, pts.ScannedAt AS At
            FROM outbound.SalesOrderLines l
            JOIN outbound.OrderAllocations oa ON oa.SalesOrderLineId = l.Id
            JOIN outbound.PickTaskLines ptl ON ptl.OrderAllocationId = oa.Id
            JOIN outbound.PickTaskLineSerials pts ON pts.PickTaskLineId = ptl.Id AND pts.Status <> 'Removed'
            JOIN inventory.SerialNumbers sn ON sn.Id = pts.SerialId
            WHERE l.SalesOrderId = @id
            UNION ALL
            SELECT l.Id, NULL, sn.SerialNo, 'Packed', c.CartonNumber, cls.At
            FROM outbound.SalesOrderLines l
            JOIN outbound.PackTaskLines pkl ON pkl.SalesOrderLineId = l.Id
            JOIN outbound.CartonLines cl ON cl.PackTaskLineId = pkl.Id
            JOIN outbound.CartonLineSerials cls ON cls.CartonLineId = cl.Id
            JOIN outbound.Cartons c ON c.Id = cl.CartonId
            JOIN inventory.SerialNumbers sn ON sn.Id = cls.SerialId
            WHERE l.SalesOrderId = @id
            ORDER BY At;", new { id }, cancellationToken: ct));
        var head = await multi.ReadSingleOrDefaultAsync<SoHeadRow>();
        if (head is null) return null;
        var d = new SoDetail
        {
            Head = head, Notes = head.Notes, RequestedShipDate = head.RequestedShipDate, FulfillmentNumber = head.FulfillmentNumber,
            RecipientName = head.RecipientName, RecipientPhone = head.RecipientPhone, Address = head.Address,
            PaymentMethod = head.PaymentMethod, CodAmount = head.CodAmount,
        };
        d.Lines = (await multi.ReadAsync<SoLineRow>()).AsList();
        d.Allocations = (await multi.ReadAsync<SoAllocRow>()).AsList();
        d.Docs = (await multi.ReadAsync<SoDocRef>()).AsList();
        // A serial picked then packed shows once: keep the pick row (it knows the LPN), stage / carton from the pack row.
        var serials = new Dictionary<(Guid, string), SoSerialRow>();
        foreach (var r in await multi.ReadAsync<SoSerialRow>())
        {
            if (!serials.TryGetValue((r.SalesOrderLineId, r.SerialNo), out var have)) { serials[(r.SalesOrderLineId, r.SerialNo)] = r; continue; }
            if (r.AllocationId is null) { have.CartonNumber = r.CartonNumber; if (have.Stage == "Picked") have.Stage = "Packed"; }
            else { r.CartonNumber = have.CartonNumber; if (r.Stage == "Picked") r.Stage = have.Stage; serials[(r.SalesOrderLineId, r.SerialNo)] = r; }
        }
        d.Serials = serials.Values.ToList();
        multi.Dispose();
        // Lines with lot criteria: free = only lots that match (orders have few such lines; one indexed query each).
        foreach (var l in d.Lines)
        {
            l.Lot = WMS.Common.Inventory.LotCriteria.Parse(l.LotCriteria);
            if (l.Lot.Count == 0) continue;
            var lots = await GetLotMatchesAsync(l.Id, ct);
            l.Free = lots.Where(x => x.Usable).Sum(x => x.Available);
            l.LotMatchCount = lots.Where(x => x.Usable).Select(x => x.LotNumber).Distinct().Count();
        }
        return d;
    }

    public async Task<IReadOnlyList<SoLotMatchRow>> GetLotMatchesAsync(Guid lineId, CancellationToken ct = default)
    {
        var json = await _db.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT LotCriteria FROM outbound.SalesOrderLines WHERE Id = @lineId", new { lineId }, cancellationToken: ct));
        var (lotSql, lotParams) = WMS.Common.Inventory.LotCriteria.ToSql(WMS.Common.Inventory.LotCriteria.Parse(json));
        if (lotSql.Length == 0) return Array.Empty<SoLotMatchRow>();
        // Same pool as allocation (IX_Stock_AllocPool seek on product + owner), lots by PK; filter values are parameters.
        var p = new DynamicParameters(new { lineId });
        foreach (var (k, v) in lotParams) p.Add(k, v);
        var rows = await _db.QueryAsync<SoLotMatchRow>(new CommandDefinition(@"
            SELECT lot.LotNumber, lot.ExpiryDate, lot.Attr01, lot.Attr02, lot.Attr03, lot.Attr04, lot.Attr05, lot.Attr06, lot.Attr07,
                   lot.Attr08, lot.Attr09, lot.Attr10, loc.Code AS LocationCode, SUM(s.QuantityOnHand - s.QuantityAllocated) AS Available,
                   CAST(CASE WHEN lot.Status = 'Active' AND loc.IsActive = 1 AND loc.Status = 'Active' AND z.Type NOT IN ('Quarantine', 'Transit')
                             THEN 1 ELSE 0 END AS BIT) AS Usable,
                   CASE WHEN lot.Status <> 'Active' THEN N'Lot ' + lot.Status
                        WHEN z.Type IN ('Quarantine', 'Transit') THEN N'โซน ' + z.Type
                        WHEN loc.IsActive = 0 OR loc.Status <> 'Active' THEN N'ตำแหน่งปิด' END AS Why
            FROM outbound.SalesOrderLines l
            JOIN outbound.SalesOrders so ON so.Id = l.SalesOrderId
            JOIN inventory.Stock s ON s.ProductId = l.ProductId AND s.OwnerId = l.OwnerId AND s.QuantityOnHand > 0
            JOIN master.Locations loc ON loc.Id = s.LocationId AND loc.WarehouseId = so.WarehouseId
            JOIN master.Zones z ON z.Id = loc.ZoneId
            JOIN inventory.Lots lot ON lot.Id = s.LotId
            WHERE l.Id = @lineId AND s.QuantityOnHand > s.QuantityAllocated" + lotSql + @"
            GROUP BY lot.LotNumber, lot.ExpiryDate, lot.Attr01, lot.Attr02, lot.Attr03, lot.Attr04, lot.Attr05, lot.Attr06, lot.Attr07,
                     lot.Attr08, lot.Attr09, lot.Attr10, loc.Code, lot.Status, loc.IsActive, loc.Status, z.Type
            ORDER BY CASE WHEN lot.ExpiryDate IS NULL THEN 1 ELSE 0 END, lot.ExpiryDate, lot.LotNumber, loc.Code", p, cancellationToken: ct));
        return rows.AsList();
    }

    public async Task<SoLookups> GetLookupsAsync(CancellationToken ct = default)
    {
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition(@"
            SELECT CAST(Id AS NVARCHAR(36)) AS Id, Code, Name FROM master.Owners
             WHERE IsActive = 1 AND OwnerType IN ('Customer3PL','Self','VMI') ORDER BY Code;
            SELECT Code AS Id, Code, Name FROM master.Channels WHERE IsActive = 1 ORDER BY DisplayOrder, Name;
            SELECT DISTINCT TOP 30 v.Carrier FROM (
                SELECT fo.CarrierName AS Carrier FROM oms.FulfillmentOrders fo WHERE fo.SalesOrderId IS NOT NULL AND fo.CarrierName IS NOT NULL
                UNION SELECT co.PlatformCarrierName FROM oms.FulfillmentOrders fo JOIN oms.ChannelOrders co ON co.Id = fo.ChannelOrderId
                      WHERE fo.SalesOrderId IS NOT NULL AND co.PlatformCarrierName IS NOT NULL) v ORDER BY v.Carrier;
            SELECT CAST(s.Id AS NVARCHAR(36)) AS Id, c.Code, s.ShopName AS Name
              FROM oms.Shops s JOIN master.Channels c ON c.Id = s.ChannelId WHERE s.Status <> 'Disconnected' ORDER BY c.Code, s.ShopName;
            SELECT NameTh FROM master.GeoProvinces ORDER BY NameTh;",
            cancellationToken: ct));
        return new SoLookups
        {
            Owners = (await multi.ReadAsync<SoLookupItem>()).AsList(),
            Channels = (await multi.ReadAsync<SoLookupItem>()).AsList(),
            Carriers = (await multi.ReadAsync<string>()).AsList(),
            Shops = (await multi.ReadAsync<SoLookupItem>()).AsList(),
            Provinces = (await multi.ReadAsync<string>()).AsList(),
        };
    }

    private static readonly Dictionary<string, string> BatchOrders = new()
    {
        ["shipby"] = "so.ShipByDeadline ASC, so.OrderDate ASC",
        ["priority"] = "ISNULL(c.AllocationPriority, 0) DESC, so.ShipByDeadline ASC, so.OrderDate ASC",
        ["fifo"] = "so.OrderDate ASC, so.SoNumber ASC",
        ["small"] = "a.LineCount ASC, a.Ordered ASC, so.ShipByDeadline ASC",
    };

    // Preview = the matching orders in allocation order + a stock simulation: each order takes
    // free stock (OnHand - Allocated, per product + owner in the warehouse) in turn, so the
    // preview shows which orders would allocate in full, partly, or not at all.
    public async Task<SoBatchPreview> PreviewBatchAsync(SoBatchCriteria c, CancellationToken ct = default)
    {
        var order = BatchOrders.TryGetValue(c.Order ?? "", out var o) ? o : BatchOrders["fifo"];
        var mode = c.EffectiveFullMode;
        var sku = string.IsNullOrWhiteSpace(c.Sku) ? null : c.Sku.Trim();
        var args = new
        {
            wh = c.WarehouseId, ownerId = c.OwnerId,
            channel = string.IsNullOrWhiteSpace(c.Channel) ? null : c.Channel,
            carrier = string.IsNullOrWhiteSpace(c.Carrier) ? null : c.Carrier,
            until = c.ShipByUntil, overdue = c.OverdueOnly ? 1 : 0,
            type = c.OrderType is "single" or "multi" ? c.OrderType : null,
            sku, minPriority = c.MinPriority, take = Math.Clamp(c.Limit, 1, 2000),
            ids = c.Ids is { Count: > 0 } ? c.Ids.ToArray() : new[] { Guid.Empty }, byIds = c.Ids is { Count: > 0 } ? 1 : 0,
            shopId = c.ShopId, province = string.IsNullOrWhiteSpace(c.Province) ? null : c.Province.Trim(),
        };
        using var multi = await _db.QueryMultipleAsync(new CommandDefinition($@"
            SELECT TOP (@take) so.Id, so.SoNumber, c.Name AS CustomerName, x.ChannelName, so.ShipByDeadline, ISNULL(a.LineCount, 0) AS LineCount,
                   ISNULL(a.Ordered, 0) - ISNULL(a.Allocated, 0) AS Need, ISNULL(x.AllocateMode, 'Partial') AS AllocateMode
            {From}
            WHERE so.WarehouseId = @wh AND so.Status IN ('Open','Allocating')
              AND (@byIds = 0 OR so.Id IN @ids)
              AND (@ownerId IS NULL OR EXISTS (SELECT 1 FROM outbound.SalesOrderLines l WHERE l.SalesOrderId = so.Id AND l.OwnerId = @ownerId))
              AND (@channel IS NULL OR x.ChannelCode = @channel)
              AND (@carrier IS NULL OR COALESCE(x.CarrierName, x.PlatformCarrierName) = @carrier)
              AND (@until IS NULL OR so.ShipByDeadline <= @until)
              AND (@overdue = 0 OR so.ShipByDeadline < SYSUTCDATETIME())
              AND (@type IS NULL OR (@type = 'single' AND a.LineCount = 1 AND a.Ordered = 1) OR (@type = 'multi' AND NOT (a.LineCount = 1 AND a.Ordered = 1)))
              AND (@sku IS NULL OR EXISTS (SELECT 1 FROM outbound.SalesOrderLines l JOIN master.Products p ON p.Id = l.ProductId
                                           WHERE l.SalesOrderId = so.Id AND p.Code = @sku))
              AND (@minPriority IS NULL OR ISNULL(c.AllocationPriority, 0) >= @minPriority)
              AND (@shopId IS NULL OR x.ShopId = @shopId)
              AND (@province IS NULL OR x.Province = @province)
            ORDER BY {order};
            SELECT l.SalesOrderId, l.ProductId, l.OwnerId, l.OrderedQuantity - l.AllocatedQuantity AS Need
            FROM outbound.SalesOrderLines l JOIN outbound.SalesOrders so ON so.Id = l.SalesOrderId
            WHERE so.WarehouseId = @wh AND so.Status IN ('Open','Allocating') AND l.OrderedQuantity > l.AllocatedQuantity;
            SELECT s.ProductId, s.OwnerId, SUM(s.QuantityOnHand - s.QuantityAllocated) AS Free
            FROM inventory.Stock s JOIN master.Locations loc ON loc.Id = s.LocationId
            WHERE loc.WarehouseId = @wh AND loc.IsActive = 1 AND s.QuantityOnHand > s.QuantityAllocated
            GROUP BY s.ProductId, s.OwnerId;", args, cancellationToken: ct));
        var rows = (await multi.ReadAsync<SoBatchRow>()).AsList();
        var lines = (await multi.ReadAsync<(Guid SoId, Guid ProductId, Guid OwnerId, decimal Need)>()).ToLookup(l => l.SoId);
        var free = (await multi.ReadAsync<(Guid ProductId, Guid OwnerId, decimal Free)>()).ToDictionary(f => (f.ProductId, f.OwnerId), f => f.Free);

        var res = new SoBatchPreview();
        foreach (var r in rows)
        {
            decimal can = 0;
            var ls = lines[r.Id].ToList();
            var full = ls.All(l => free.GetValueOrDefault((l.ProductId, l.OwnerId)) >= l.Need);
            r.FullOnly = mode == "full" || (mode == "config" && r.AllocateMode == "FullOnly");
            if (!r.FullOnly || full)
            {
                foreach (var l in ls)
                {
                    var k = (l.ProductId, l.OwnerId);
                    var take = Math.Min(l.Need, Math.Max(0, free.GetValueOrDefault(k)));
                    free[k] = free.GetValueOrDefault(k) - take;
                    can += take;
                }
            }
            r.CanAllocate = can;
            r.Outcome = r.Need > 0 && can >= r.Need ? "full" : can > 0 ? "partial" : "none";
            res.Orders++;
            res.Lines += r.LineCount;
            res.Qty += r.Need;
            if (r.Outcome == "full") res.Full++; else if (r.Outcome == "partial") res.Partial++; else res.None++;
        }
        res.Rows = rows;
        return res;
    }
}
