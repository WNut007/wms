using System.Transactions;
using WMS.DAL.Repositories.Oms;
using WMS.Domain.Entities.Oms;

namespace WMS.BLL.Services.Oms;

// Excel update mode: one row per existing order, blank cells keep the old value.
public sealed partial class OrderImportService
{
    public async Task<ImportCheck> CheckUpdateAsync(Guid tenantId, Guid ownerId, IReadOnlyList<OrderUpdateRow> rows, CancellationToken ct = default) =>
        (await CheckUpdateRowsAsync(tenantId, ownerId, rows, ct)).Check;

    public async Task<ImportApplyResult> ApplyUpdateAsync(
        Guid tenantId, Guid ownerId, IReadOnlyList<OrderUpdateRow> rows, bool allOrNothing, Guid? userId, CancellationToken ct = default)
    {
        var (check, updates) = await CheckUpdateRowsAsync(tenantId, ownerId, rows, ct);
        if (allOrNothing && check.ErrorRows > 0)
            return new ImportApplyResult(0, 0, true, $"มี {check.ErrorRows} แถวผิด ไม่อัปเดตเลยตามที่เลือกไว้");

        var orders = _repos.Orders(tenantId);
        var applied = 0;
        using (var scope = allOrNothing ? NewScope() : null)
        {
            foreach (var u in updates)
                if (await orders.UpdateFieldsAsync(ownerId, u, userId, ct)) applied++;
            scope?.Complete();
        }
        _orders.InvalidateCounts(tenantId, ownerId);
        return new ImportApplyResult(applied, applied, false, null);
    }

    private async Task<(ImportCheck Check, List<OrderUpdateFields> Updates)> CheckUpdateRowsAsync(
        Guid tenantId, Guid ownerId, IReadOnlyList<OrderUpdateRow> rows, CancellationToken ct)
    {
        var check = new ImportCheck();
        var updates = new List<OrderUpdateFields>();
        if (rows.Count > MaxRows)
        {
            check.Findings.Add(new BulkJobRow(rows[MaxRows].RowNo, "Error", null, null, "TooManyRows", $"ไฟล์เกิน {MaxRows:N0} แถว"));
            check.Count(rows.Select(r => r.RowNo));
            return (check, updates);
        }

        var nos = rows.Where(r => !string.IsNullOrWhiteSpace(r.OrderNo)).Select(r => r.OrderNo!.Trim()).ToList();
        var status = nos.Count == 0
            ? new Dictionary<string, string>()
            : await _repos.Orders(tenantId).GetStatusByExternalIdsAsync(ownerId, nos, ct);
        var geo = _repos.Geo(tenantId);
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            var errorsBefore = check.Findings.Count(f => f.Severity == "Error");
            var no = row.OrderNo?.Trim() ?? "";
            if (no.Length == 0) { Add(check, row.RowNo, "Error", "เลขออเดอร์", null, "Required", "ระบุเลขออเดอร์"); continue; }
            if (seen.TryGetValue(no, out var firstRow)) { Add(check, row.RowNo, "Error", "เลขออเดอร์", no, "Duplicate", $"ซ้ำกับแถว {firstRow}"); continue; }
            seen[no] = row.RowNo;

            if (!status.TryGetValue(no, out var st)) { Add(check, row.RowNo, "Error", "เลขออเดอร์", no, "NotFound", $"ไม่พบออเดอร์ {no} ของเจ้าของสินค้านี้"); continue; }
            if (!ChannelOrderStateMachine.IsEditable(st)) { Add(check, row.RowNo, "Error", "เลขออเดอร์", no, "Locked", $"ออเดอร์สถานะ {st} แก้ไขไม่ได้แล้ว"); continue; }

            var cells = new[] { row.RecipientName, row.Phone, row.AddressLine, row.SubDistrict, row.PostalCode, row.ShipBy, row.Note };
            if (cells.Any(c => string.Equals(c?.Trim(), "#CLEAR", StringComparison.OrdinalIgnoreCase)))
            {
                Add(check, row.RowNo, "Error", null, "#CLEAR", "NotSupported", "ยังไม่รองรับ #CLEAR ในรอบนี้ เว้นว่างเพื่อคงค่าเดิม");
                continue;
            }
            if (cells.All(string.IsNullOrWhiteSpace)) { Add(check, row.RowNo, "Warning", null, null, "Empty", "ไม่มีช่องที่ต้องแก้"); continue; }

            var u = new OrderUpdateFields { ExternalOrderId = no };
            if (!string.IsNullOrWhiteSpace(row.RecipientName)) u.RecipientName = row.RecipientName.Trim();
            if (!string.IsNullOrWhiteSpace(row.AddressLine)) u.AddressLine = row.AddressLine.Trim();
            if (!string.IsNullOrWhiteSpace(row.Note)) u.SellerNote = row.Note.Trim();
            var phone = ImportValueParser.Phone(row.Phone);
            if (phone is not null)
            {
                var probe = OffPlatformOrderValidator.Validate(new OffPlatformOrderRequest { RecipientPhone = phone })
                    .FirstOrDefault(p => p.Field == "RecipientPhone");
                if (probe is not null) Add(check, row.RowNo, "Error", "เบอร์โทร", row.Phone, "Format", probe.Message);
                else u.RecipientPhone = OffPlatformOrderValidator.NormalisePhone(phone);
            }
            if (!string.IsNullOrWhiteSpace(row.ShipBy))
            {
                if (ImportValueParser.TryDate(row.ShipBy, out var d)) u.ShipByDeadline = ImportValueParser.ShipByToUtc(d);
                else Add(check, row.RowNo, "Error", "ส่งภายใน", row.ShipBy, "Parse", $"อ่านวันที่ \"{row.ShipBy}\" ไม่ได้");
            }
            await CheckAddressAsync(check, geo, row, u, ct);

            if (check.Findings.Count(f => f.Severity == "Error") == errorsBefore) updates.Add(u);
        }

        check.Count(rows.Select(r => r.RowNo));
        check.Orders = updates.Count;
        return (check, updates);
    }

    private static async Task CheckAddressAsync(ImportCheck check, IGeoRepository geo, OrderUpdateRow row, OrderUpdateFields u, CancellationToken ct)
    {
        var postal = ImportValueParser.PostalCode(row.PostalCode);
        if (postal.Length == 0)
        {
            if (!string.IsNullOrWhiteSpace(row.SubDistrict))
                Add(check, row.RowNo, "Error", "รหัสไปรษณีย์", null, "Required", "แก้ตำบลต้องใส่รหัสไปรษณีย์คู่กัน");
            return;
        }
        if (postal.Length != 5 || !postal.All(char.IsDigit))
        {
            Add(check, row.RowNo, "Error", "รหัสไปรษณีย์", row.PostalCode, "Format", $"{postal} ต้องมี 5 หลัก");
            return;
        }

        var matches = await geo.FindByPostalCodeAsync(postal, ct);
        var pick = matches.Count == 0 ? null
            : !string.IsNullOrWhiteSpace(row.SubDistrict) ? OffPlatformOrderResolver.MatchByName(matches, row.SubDistrict)
            : matches.Count == 1 ? matches[0] : null;
        if (pick is null)
        {
            var msg = matches.Count == 0 ? $"ไม่พบรหัสไปรษณีย์ {postal}"
                : string.IsNullOrWhiteSpace(row.SubDistrict) ? $"รหัส {postal} มี {matches.Count} ตำบล ใส่ชื่อตำบลด้วย"
                : $"ตำบล \"{row.SubDistrict}\" ไม่อยู่ในรหัสไปรษณีย์ {postal}";
            Add(check, row.RowNo, "Error", matches.Count == 0 ? "รหัสไปรษณีย์" : "ตำบล", row.SubDistrict ?? row.PostalCode, "Address", msg);
            return;
        }

        u.PostalCode = postal;
        u.SubDistrictId = pick.SubDistrictId; u.DistrictId = pick.DistrictId; u.ProvinceId = pick.ProvinceId;
        u.SubDistrict = pick.SubDistrictTh; u.District = pick.DistrictTh; u.Province = pick.ProvinceTh;
    }
}
