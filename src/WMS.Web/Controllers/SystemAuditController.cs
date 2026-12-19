using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Audit;
using WMS.Web.Filters;

namespace WMS.Web.Controllers;

// /System/Audit ประวัติการแก้ไข (approved mockup 4xx): one read-only feed of data changes (audit.ChangeLog,
// written by triggers) + sign-in / password events (security.AuditLog). Field labels + screen names come from
// the page script (wmsPage.histField / histEnt) so every screen's history and this page read the same words.
[Authorize]
[Route("System/Audit")]
[RequirePermission(Perm, PermissionAction.View)]
public sealed class SystemAuditController : Controller
{
    private const string Perm = "SECURITY.AUDIT_LOG";
    private readonly IAuditViewRepositoryFactory _repo;
    private readonly ITenantContext _tenant;
    public SystemAuditController(IAuditViewRepositoryFactory repo, ITenantContext tenant) { _repo = repo; _tenant = tenant; }
    private IAuditViewRepository Repo => _repo.For(_tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant"));

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewBag.Users = await Repo.UsersAsync(ct);
        return View("~/Views/System/Audit.cshtml");
    }

    // range = days back from today (Bangkok); 0 = today. Capped at 90 so a search stays inside 3-4 partitions.
    private static DateTime From(string? range)
    {
        var days = int.TryParse(range, out var d) ? Math.Clamp(d, 0, 90) : 7;
        return DateTime.UtcNow.AddHours(7).Date.AddDays(-days).AddHours(-7);
    }

    private static AuditViewFilter Filter(string? tab, string? q, Guid? user, string? range, int page, int size) =>
        new(From(range), tab is "edit" or "del" or "appr" or "sec" ? tab : "all", q, user, page, size <= 0 ? 50 : Math.Min(size, 200));

    [HttpGet("Data")]
    public async Task<IActionResult> Data(string? tab, string? q, Guid? user, string? range, int page = 1, int size = 50, CancellationToken ct = default)
    {
        var f = Filter(tab, q, user, range, page, size);
        var repo = Repo;
        var rows = await repo.SearchAsync(f, ct);
        var counts = await repo.CountsAsync(f, ct);
        var total = rows.Count > 0 ? rows[0].Total : 0;
        var pages = Math.Max(1, (int)Math.Ceiling(total / (double)f.Size));
        var all = counts.Sum(c => c.N);
        return Json(new
        {
            items = rows.Select(r => new { id = r.Key, at = Utc(r.At), user = r.UserName, action = r.Act, table = r.Tbl, record = r.Rec, fields = Fields(r), rows = r.Rows, ip = r.Ip, device = Device(r) }),
            total, page = Math.Min(Math.Max(1, f.Page), pages), pageSize = f.Size, totalPages = pages,
            counts = new[] { "edit", "del", "appr", "sec" }.Select(g => new { status = g, count = counts.FirstOrDefault(c => c.Grp == g)?.N ?? 0 })
                .Prepend(new { status = "all", count = all }),
        });
    }

    [HttpGet("Get")]
    public async Task<IActionResult> Get(string id, CancellationToken ct)
    {
        var repo = Repo;
        var r = await repo.GetAsync(id ?? "", ct);
        if (r is null) return NotFound();
        var diffs = Diffs(r);
        var ids = diffs.SelectMany(d => new[] { d.Old, d.Now }).Select(v => Guid.TryParse(v, out var g) ? g : (Guid?)null).OfType<Guid>().Distinct().ToList();
        var names = await repo.NamesAsync(ids, ct);
        string Show(string? v) => v is null ? "" : Guid.TryParse(v, out var g) && names.TryGetValue(g, out var nm) ? nm : When(v);
        var same = r.EntityId is null ? Array.Empty<AuditViewRow>() : await repo.SameRecordAsync(r.Tbl, r.EntityId, 10, ct);
        return Json(new
        {
            id = r.Key,
            head = new { code = r.Tbl == "security.AuditLog" ? r.UserName ?? r.Rec : r.Rec ?? r.Tbl, at = Utc(r.At), user = r.UserName, action = r.Act, table = r.Tbl, record = r.Rec, fields = diffs.Count, rows = r.Rows,
                ip = r.Ip, device = Device(r), reason = r.Reason, corr = r.Corr, entityId = r.EntityId },
            diffs = diffs.Select(d => new { field = d.Field, old = Show(d.Old), now = Show(d.Now) }),
            same = same.Select(m => new { id = m.Key, at = Utc(m.At), user = m.UserName, action = m.Act, fields = Fields(m), me = m.Key == r.Key }),
        });
    }

    [HttpGet("Export")]
    [RequirePermission(Perm, PermissionAction.Export)]
    public async Task<IActionResult> Export(string? tab, string? q, Guid? user, string? range, CancellationToken ct)
    {
        // one extra row tells whether the filter matched more than the file holds
        var all = await Repo.SearchAsync(Filter(tab, q, user, range, 1, 200) with { Size = WMS.DAL.Common.ExportLimit.Max + 1 }, ct);
        var more = all.Count > WMS.DAL.Common.ExportLimit.Max;
        var rows = more ? all.Take(WMS.DAL.Common.ExportLimit.Max).ToList() : all;
        using var wb = new ClosedXML.Excel.XLWorkbook();
        var ws = wb.Worksheets.Add("Audit");
        string[] head = { "เวลา", "ผู้ใช้", "การกระทำ", "ตาราง", "รายการ", "ฟิลด์ที่เปลี่ยน", "IP", "อุปกรณ์" };
        for (var i = 0; i < head.Length; i++) ws.Cell(1, i + 1).Value = head[i];
        ws.Row(1).Style.Font.Bold = true;
        var n = 2;
        foreach (var r in rows)
        {
            ws.Cell(n, 1).Value = r.At.AddHours(7); ws.Cell(n, 2).Value = r.UserName ?? "ระบบ"; ws.Cell(n, 3).Value = r.Act; ws.Cell(n, 4).Value = r.Tbl;
            ws.Cell(n, 5).Value = r.Rec; ws.Cell(n, 6).Value = string.Join(", ", Diffs(r).Select(d => d.Field)); ws.Cell(n, 7).Value = r.Ip; ws.Cell(n, 8).Value = Device(r);
            n++;
        }
        ws.Column(1).Style.DateFormat.Format = "dd/MM/yy HH:mm";
        ws.Columns().AdjustToContents();
        if (more)
        {
            var c = ws.Cell(n + 1, 1);
            c.Value = $"ส่งออก {WMS.DAL.Common.ExportLimit.Max:#,0} รายการล่าสุด ยังมีอีก · กรองช่วงเวลา / ผู้ใช้ให้แคบลงแล้วส่งออกอีกครั้ง";
            c.Style.Font.Bold = true; c.Style.Font.FontColor = ClosedXML.Excel.XLColor.Red;
        }
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"audit-{DateTime.UtcNow.AddHours(7):yyMMdd-HHmm}.xlsx");
    }

    // ISO dates in Changes: date -> dd/MM/yy, datetime (stored UTC) -> Bangkok dd/MM/yy HH:mm
    private static string When(string v)
    {
        if (v.Length == 10 && DateTime.TryParseExact(v, "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var d)) return d.ToString("dd/MM/yy");
        if (v.Length >= 19 && v[4] == '-' && v[10] == 'T' && DateTime.TryParse(v, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t))
            return t.AddHours(7).ToString("dd/MM/yy HH:mm");
        return v;
    }

    private static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);

    private static string? Device(AuditViewRow r)
    {
        if (r.Tbl == "security.AuditLog") return Ua(r.Device);
        var src = r.Source switch { "Web" => "เว็บ", "Mobile" => "มือถือ", "Api" or "API" => "API", "Job" => "งานอัตโนมัติ", "Sql" => "SQL โดยตรง", null => null, var s => s };
        return string.IsNullOrEmpty(r.Device) ? src : $"{src} · {r.Device}";
    }

    // short browser / OS from a user agent, e.g. "Chrome · Windows"
    private static string? Ua(string? ua)
    {
        if (string.IsNullOrEmpty(ua)) return null;
        var b = ua.Contains("Edg/") ? "Edge" : ua.Contains("Chrome/") ? "Chrome" : ua.Contains("Firefox/") ? "Firefox" : ua.Contains("Safari/") ? "Safari" : "เบราว์เซอร์";
        var os = ua.Contains("Windows") ? "Windows" : ua.Contains("Android") ? "Android" : ua.Contains("iPhone") || ua.Contains("iPad") ? "iOS" : ua.Contains("Mac OS") ? "macOS" : ua.Contains("Linux") ? "Linux" : "";
        return os.Length > 0 ? $"{b} · {os}" : b;
    }

    private sealed record Diff(string Field, string? Old, string? Now);

    private static int Fields(AuditViewRow r) => r.Tbl == "security.AuditLog" ? 0 : Diffs(r).Count;

    // audit.ChangeLog.Changes = [{"f":field,"o":old,"n":new}, ...]; security.AuditLog.Details = free JSON / text
    private static List<Diff> Diffs(AuditViewRow r)
    {
        var l = new List<Diff>();
        if (string.IsNullOrWhiteSpace(r.Changes)) return l;
        try
        {
            using var doc = JsonDocument.Parse(r.Changes);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in doc.RootElement.EnumerateArray())
                    if (e.TryGetProperty("f", out var f))
                        l.Add(new Diff(f.GetString() ?? "", Str(e, "o"), Str(e, "n")));
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in doc.RootElement.EnumerateObject())
                    l.Add(new Diff(p.Name, null, p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText()));
            }
        }
        catch (JsonException) { if (r.Tbl == "security.AuditLog") l.Add(new Diff("Details", null, r.Changes)); }
        return l;
    }

    private static string? Str(JsonElement e, string name) =>
        !e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null ? null : v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();
}
