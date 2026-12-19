using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Reports;
using WMS.Web.Filters;
using WMS.Web.Services.Reports;

namespace WMS.Web.Controllers;

// /Report/Stock /Report/Orders /Report/Kpi รายงาน (approved mockup 4xx), real data for the signed-in warehouse.
// Filters: range = days (0 today, 7, 14, 30, 90), own = Storer. Excel = the same model as the page (WmsReportBuilder).
[Authorize]
[Route("Report")]
[RequirePermission("REPORTS.VIEW", PermissionAction.View)]
public sealed class WmsReportController : Controller
{
    private readonly IWmsReportRepositoryFactory _repo;
    private readonly ITenantContext _tenant;
    private readonly ICurrentUser _user;
    public WmsReportController(IWmsReportRepositoryFactory repo, ITenantContext tenant, ICurrentUser user) { _repo = repo; _tenant = tenant; _user = user; }
    private IWmsReportRepository Repo => _repo.For(_tenant.CurrentTenantId ?? throw new InvalidOperationException("No tenant"));

    private static int Days(string? range) => int.TryParse(range, out var d) && d is 0 or 7 or 14 or 30 or 90 ? d : 14;

    private RptScope? Scope(int days, Guid? own)
    {
        if (_user.WarehouseId is not { } wh) return null;
        var from = DateTime.UtcNow.AddHours(7).Date.AddDays(-Math.Max(days - 1, 0)).AddHours(-7);
        return new RptScope(wh, own, from, DateTime.UtcNow);
    }

    private async Task<ReportVm?> Build(string kind, int days, Guid? own, CancellationToken ct)
    {
        if (Scope(days, own) is not { } s) return null;
        var repo = Repo;
        ReportVm vm;
        switch (kind)
        {
            case "stock":
                var (rows, loc) = await repo.StockAsync(s, ct);
                vm = WmsReportBuilder.Stock(rows, loc, days); break;
            case "orders":
                var (o, sh, bl) = await repo.OrdersAsync(s, ct);
                vm = WmsReportBuilder.Orders(o, sh, bl, s.FromUtc, days); break;
            default:
                var (w, h, sr, bh, wk) = await repo.KpiAsync(s, ct);
                vm = WmsReportBuilder.Kpi(w, h, sr, bh, wk, days); break;
        }
        return vm with { Days = days, OwnerId = own, Owners = await repo.OwnersAsync(ct), AsOf = DateTime.UtcNow.AddHours(7).ToString("dd/MM HH:mm") };
    }

    private async Task<IActionResult> Page(string kind, string? range, Guid? own, CancellationToken ct)
    {
        var vm = await Build(kind, Days(range), own, ct);
        if (vm is null) return RedirectToAction("SelectWarehouse", "Auth");
        return View("~/Views/Report/Report.cshtml", vm);
    }

    [HttpGet("Stock")] public Task<IActionResult> Stock(string? range, Guid? own, CancellationToken ct) => Page("stock", range, own, ct);
    [HttpGet("Orders")] public Task<IActionResult> Orders(string? range, Guid? own, CancellationToken ct) => Page("orders", range, own, ct);
    [HttpGet("Kpi")] public Task<IActionResult> Kpi(string? range, Guid? own, CancellationToken ct) => Page("kpi", range, own, ct);

    [HttpGet("{kind}/Export")]
    [RequirePermission("REPORTS.VIEW", PermissionAction.Export)]
    public async Task<IActionResult> Export(string kind, string? range, Guid? own, CancellationToken ct)
    {
        kind = kind.ToLowerInvariant() is "stock" or "orders" ? kind.ToLowerInvariant() : "kpi";
        var days = Days(range);
        var vm = await Build(kind, days, own, ct);
        if (vm is null) return RedirectToAction("SelectWarehouse", "Auth");
        var scope = $"{WmsReportBuilder.Period(days)} · Storer: {(own is null ? "ทั้งหมด" : vm.Owners.FirstOrDefault(x => x.Id == own).Code)} · ข้อมูล ณ {vm.AsOf}";
        return File(WmsReportBuilder.Excel(vm, scope), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"report-{kind}-{DateTime.UtcNow.AddHours(7):yyMMdd-HHmm}.xlsx");
    }
}
