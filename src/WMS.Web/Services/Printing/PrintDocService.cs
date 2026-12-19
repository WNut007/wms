using WMS.Common.Auth;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Inbound.Docs;
using WMS.DAL.Repositories.Outbound.PackStation;
using WMS.DAL.Repositories.Printing;
using WMS.Web.Controllers;

namespace WMS.Web.Services.Printing;

// What every print view gets: resolved form + company/warehouse header + who printed it.
public sealed record PrintHeader(PrintCompany? Company, PrintParty? Warehouse, string PrintedBy, DateTime PrintedAt,
    string? QrUrl, string? Lang, bool Preview, bool AutoPrint);

public sealed record GrnPrintModel(PrintForm Form, PrintHeader H, ReceiptEdit Doc, PrintParty? Storer, PrintParty? Supplier);
public sealed record PickPrintModel(PrintForm Form, PrintHeader H, PickSheet Sheet);
public sealed record CountPrintModel(PrintForm Form, PrintHeader H, WMS.DAL.Repositories.Counts.CountHead Head,
    IReadOnlyList<WMS.DAL.Repositories.Counts.CountLineView> Lines, bool OnlyRecount);
public sealed record AdjustPrintModel(PrintForm Form, PrintHeader H, WMS.DAL.Repositories.Inventory.AdjustDocs.AdjHead Head,
    IReadOnlyList<WMS.DAL.Repositories.Inventory.AdjustDocs.AdjLineView> Lines);
public sealed record PutawayPrintRow(string? Lpn, string? Gr, string? Sku, string? Name, int Skus, string? Owner, string? Lot,
    DateTime? Exp, decimal Qty, string? Uom, string? From, string? To, int? Age, bool Late);
public sealed record PutawayPrintModel(PrintForm Form, PrintHeader H, string Tab, string? Q, IReadOnlyList<PutawayPrintRow> Rows);
public sealed record ManifestPrintModel(PrintForm Form, PrintHeader H, LoadManifest Load);
public sealed record PackListPrintModel(PrintForm Form, PrintHeader H, CartonRow Carton, PackOrderHeader? Order,
    IReadOnlyList<CartonItemRow> Items, int CartonCount);

public sealed class PrintDocService
{
    private readonly IPrintTemplateRepositoryFactory _repos;
    private readonly ICurrentUser _user;
    private readonly ITenantContext _tenant;

    public PrintDocService(IPrintTemplateRepositoryFactory repos, ICurrentUser user, ITenantContext tenant)
    {
        _repos = repos;
        _user = user;
        _tenant = tenant;
    }

    public IPrintTemplateRepository Repo => _repos.For(_tenant.RequireTenantId());

    // live = unsaved settings from the settings page preview (applied on top of what is saved).
    public async Task<PrintForm> FormAsync(PrintDocDef def, Guid? ownerId, PrintSettings? live = null, CancellationToken ct = default)
    {
        var (std, own) = await Repo.GetAsync(def.Key, ownerId, ct);
        return PrintForms.Resolve(def, std, own, live);
    }

    public async Task<PrintHeader> HeaderAsync(Guid? warehouseId, string? qrUrl, string? lang, bool preview, bool auto, CancellationToken ct = default)
    {
        var repo = Repo;
        var company = await repo.GetCompanyAsync(ct);
        var wh = warehouseId is { } w ? await repo.GetWarehouseAsync(w, ct) : null;
        return new PrintHeader(company, wh, _user.FullName ?? _user.Email ?? "", DateTime.UtcNow, qrUrl, lang, preview, auto);
    }

    // Query string overrides on the print page toolbar (?paper=a4l&density=compact) for this print only.
    public static PrintSettings? FromQuery(string? paper, string? density) =>
        paper is null && density is null ? null : new PrintSettings { Paper = paper, Density = density };
}
