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
// Financial documents (invoice, credit note, tax docs, COD payout) share one full-style view: Views/Print/Money.cshtml.
public sealed record MoneyParty(string Name, string? Code = null, string? Address = null, string? TaxId = null, string? Branch = null,
    string? Phone = null, string? Email = null);
public sealed record MoneyLine(int No, string Desc, string? Code = null, string? Sub = null, decimal? Qty = null, decimal? Price = null,
    decimal? Discount = null, DateTime? Date = null, decimal Amount = 0);
public sealed record MoneyRow(string Label, decimal Value, bool Neg = false);
public sealed class MoneyDoc
{
    public string No { get; init; } = "";
    public DateTime Date { get; init; }
    public string TitleKey { get; init; } = "title";
    public string? Subtitle { get; init; }                    // null = the form's subtitle caption
    public MoneyParty? Issuer { get; init; }
    public MoneyParty? Party { get; init; }
    public List<(string Key, string Value)> Meta { get; init; } = new();   // key = part key (caption + show/hide)
    public string? Status { get; init; }                      // shown in the meta box when not the normal issued state
    public bool Void { get; init; }
    public List<MoneyLine> Lines { get; init; } = new();
    public string AmountCap { get; init; } = "จำนวนเงิน";
    public bool LinesOptional { get; init; }                  // codpayout: part "lines" hides the table
    public List<(string Label, string Value)> Facts { get; init; } = new();  // left side of the summary
    public List<MoneyRow> Totals { get; init; } = new();
    public string HeroLabel { get; init; } = "รวมทั้งสิ้น";
    public decimal Hero { get; init; }
    public List<MoneyRow> AfterHero { get; init; } = new();
    public List<(string Label, string Text)> Notes { get; init; } = new();
    public string? Bank { get; init; }
    public string? QrUrl { get; init; }
    public string? QrText { get; init; }                      // set = QR printed with this text (taxdoc request link), else sign-off QR
    public string[] SignKeys { get; init; } = Array.Empty<string>();
}
public sealed record MoneyPrintModel(PrintForm Form, PrintHeader H, MoneyDoc Doc);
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
