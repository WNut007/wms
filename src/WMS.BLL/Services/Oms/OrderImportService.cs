using System.Transactions;
using WMS.DAL.Repositories.Oms;
using WMS.Domain.Entities.Oms;

namespace WMS.BLL.Services.Oms;

public sealed partial class OrderImportService : IOrderImportService
{
    public const int MaxRows = 20_000;

    private readonly IOmsRepositoryFactory _repos;
    private readonly IChannelOrderService _orders;

    public OrderImportService(IOmsRepositoryFactory repos, IChannelOrderService orders)
    {
        _repos = repos;
        _orders = orders;
    }

    // One order assembled from 1..n rows.
    private sealed class Group
    {
        public string? OrderNo { get; init; }
        public List<int> RowNos { get; } = new();       // RowNos[i] = row of line i
        public OffPlatformOrderRequest Request { get; set; } = new();
        public OffPlatformOrderResolver.Resolved? Resolved { get; set; }
        public bool Failed { get; set; }
        public int? BadRow { get; set; }
    }

    public async Task<ImportCheck> CheckImportAsync(Guid tenantId, Guid ownerId, IReadOnlyList<OrderImportRow> rows, CancellationToken ct = default)
    {
        var (check, _) = await CheckGroupsAsync(tenantId, ownerId, rows, ct);
        return check;
    }

    public async Task<ImportApplyResult> ApplyImportAsync(
        Guid tenantId, Guid ownerId, IReadOnlyList<OrderImportRow> rows, bool allOrNothing, Guid? userId, CancellationToken ct = default)
    {
        var (check, groups) = await CheckGroupsAsync(tenantId, ownerId, rows, ct);
        if (allOrNothing && check.ErrorRows > 0)
            return new ImportApplyResult(0, 0, true, $"มี {check.ErrorRows} แถวผิด ไม่นำเข้าเลยตามที่เลือกไว้");

        var shop = await _repos.Shops(tenantId).EnsureOffPlatformShopAsync(ownerId, "IMPORT", userId, ct);
        var orders = _repos.Orders(tenantId);
        var good = groups.Where(g => !g.Failed && g.Resolved is { HasErrors: false }).ToList();
        int appliedRows = 0, created = 0;

        using (var scope = allOrNothing ? NewScope() : null)
        {
            foreach (var g in good)
            {
                var o = g.Resolved!.Order;
                o.ShopId = shop.Id;
                o.ChannelId = shop.ChannelId;
                o.IntakeSource = "Import";
                o.ExternalOrderId = g.OrderNo ?? "";
                o.ExternalOrderNumber = g.OrderNo;
                await orders.CreateAsync(o, g.Resolved.Lines, g.Resolved.Holds, "IM", userId, ct);
                appliedRows += g.RowNos.Count;
                created++;
            }
            scope?.Complete();
        }

        _orders.InvalidateCounts(tenantId, ownerId);
        return new ImportApplyResult(appliedRows, created, false, null);
    }

    private async Task<(ImportCheck, List<Group>)> CheckGroupsAsync(
        Guid tenantId, Guid ownerId, IReadOnlyList<OrderImportRow> rows, CancellationToken ct)
    {
        var check = new ImportCheck();
        var groups = new List<Group>();
        if (rows.Count > MaxRows)
        {
            check.Findings.Add(new BulkJobRow(rows[MaxRows].RowNo, "Error", null, null, "TooManyRows", $"ไฟล์เกิน {MaxRows:N0} แถว"));
            check.Count(rows.Select(r => r.RowNo));
            return (check, groups);
        }

        var first = new Dictionary<string, OrderImportRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var no = string.IsNullOrWhiteSpace(row.OrderNo) ? null : row.OrderNo.Trim();
            if (no is not null && first.TryGetValue(no, out var head))
            {
                var g = groups.First(x => string.Equals(x.OrderNo, no, StringComparison.OrdinalIgnoreCase));
                if (!SameRecipient(head, row))
                {
                    Add(check, row.RowNo, "Error", "เลขออเดอร์", no, "Duplicate", $"ซ้ำกับแถว {head.RowNo} แต่ผู้รับหรือที่อยู่ต่างกัน");
                    g.Failed = true;
                    g.BadRow ??= row.RowNo;
                    continue;
                }
                AddLine(check, g, row);
                continue;
            }

            var group = new Group { OrderNo = no };
            if (no is not null) first[no] = row;
            group.Request = ParseHeader(check, row, ownerId);
            AddLine(check, group, row);
            groups.Add(group);
        }

        // Order numbers already used by this Owner.
        var nos = groups.Where(g => g.OrderNo is not null).Select(g => g.OrderNo!).ToList();
        if (nos.Count > 0)
        {
            var existing = await _repos.Orders(tenantId).GetStatusByExternalIdsAsync(ownerId, nos, ct);
            foreach (var g in groups.Where(g => g.OrderNo is not null && existing.ContainsKey(g.OrderNo)))
            {
                Add(check, g.RowNos[0], "Error", "เลขออเดอร์", g.OrderNo, "Duplicate", $"มีออเดอร์ {g.OrderNo} ในระบบแล้ว");
                g.Failed = true;
            }
        }

        var resolver = new OffPlatformOrderResolver(_repos.Catalog(tenantId), _repos.Geo(tenantId), _repos.SkuMappings(tenantId));
        foreach (var g in groups.Where(g => !g.Failed && !HasError(check, g)))
        {
            g.Resolved = await resolver.ResolveAsync(g.Request, strictAddress: false, ct);
            foreach (var p in g.Resolved.Problems)
            {
                var rowNo = p.LineIndex is { } i && i < g.RowNos.Count ? g.RowNos[i] : g.RowNos[0];
                Add(check, rowNo, p.IsWarning ? "Warning" : "Error", ColumnOf(p.Field), null, p.Field, p.Message);
            }
        }

        // A bad row sinks its whole order; say so on the order's other rows.
        foreach (var g in groups)
        {
            if (!g.Failed && !HasError(check, g) && g.Resolved is { HasErrors: false }) continue;
            g.Failed = true;
            var badRow = g.BadRow ?? check.Findings.First(f => f.Severity == "Error" && g.RowNos.Contains(f.RowNo)).RowNo;
            foreach (var r in g.RowNos.Where(r => !check.Findings.Any(f => f.RowNo == r && f.Severity == "Error")))
                Add(check, r, "Error", "เลขออเดอร์", g.OrderNo, "OrderRejected", $"ไม่นำเข้าเพราะแถว {badRow} ของออเดอร์เดียวกันผิด");
        }

        check.Count(rows.Select(r => r.RowNo));
        check.Orders = groups.Count(g => !g.Failed);
        return (check, groups);
    }

    private static TransactionScope NewScope() => new(
        TransactionScopeOption.Required,
        new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted, Timeout = TimeSpan.FromMinutes(10) },
        TransactionScopeAsyncFlowOption.Enabled);
}
