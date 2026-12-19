using WMS.Domain.Entities.Oms;

namespace WMS.BLL.Services.Oms;

// Excel import (new orders) and Excel update (existing orders). Check runs the
// whole file and writes nothing; Apply runs the same checks again on the stored
// file and writes the rows that pass (or nothing, with allOrNothing).
public interface IOrderImportService
{
    Task<ImportCheck> CheckImportAsync(Guid tenantId, Guid ownerId, IReadOnlyList<OrderImportRow> rows, CancellationToken ct = default);
    Task<ImportApplyResult> ApplyImportAsync(Guid tenantId, Guid ownerId, IReadOnlyList<OrderImportRow> rows, bool allOrNothing, Guid? userId, CancellationToken ct = default);

    Task<ImportCheck> CheckUpdateAsync(Guid tenantId, Guid ownerId, IReadOnlyList<OrderUpdateRow> rows, CancellationToken ct = default);
    Task<ImportApplyResult> ApplyUpdateAsync(Guid tenantId, Guid ownerId, IReadOnlyList<OrderUpdateRow> rows, bool allOrNothing, Guid? userId, CancellationToken ct = default);
}

public sealed class ImportCheck
{
    public List<BulkJobRow> Findings { get; } = new();
    public int TotalRows { get; set; }
    public int OkRows { get; set; }
    public int WarningRows { get; set; }
    public int ErrorRows { get; set; }
    public int Orders { get; set; }        // orders (import) or matched orders (update) that would be written

    internal void Count(IEnumerable<int> rowNos)
    {
        var bad = Findings.Where(f => f.Severity == "Error").Select(f => f.RowNo).ToHashSet();
        var warn = Findings.Where(f => f.Severity == "Warning").Select(f => f.RowNo).ToHashSet();
        var all = rowNos.ToList();
        TotalRows = all.Count;
        ErrorRows = all.Count(bad.Contains);
        WarningRows = all.Count(r => !bad.Contains(r) && warn.Contains(r));
        OkRows = TotalRows - ErrorRows - WarningRows;
    }
}

public sealed record ImportApplyResult(int AppliedRows, int Orders, bool Failed, string? Message);
