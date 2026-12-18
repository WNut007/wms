namespace WMS.DAL.Repositories.Master.Parties;

// Trading parties (migration 080): Storer = master.Owners (Self/Customer3PL/VMI), Supplier = master.Owners
// (Supplier/VMI, ParentOwnerId = the Storer it ships for), Consignee = master.Customers (+ CustomerShipTos).
// Property names are serialized camelCase and match the screens in wwwroot/js/wms-party.js.

public sealed record PartyFilter(string? Tab = null, string? Search = null, Guid? OwnerId = null, int Page = 1, int PageSize = 50);

public sealed record PartyCount(string Status, int Count);

public sealed class PartyPage<T>
{
    public List<T> Items { get; set; } = new();
    public int Total { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalPages { get; set; }
    public List<PartyCount> Counts { get; set; } = new();
}

public sealed record OwnerPick(Guid Id, string Code, string Name, string OwnerType);

// ---------------- Storer ----------------
public sealed class StorerListRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Business { get; set; }
    public int Skus { get; set; }
    public decimal Qty { get; set; }
    public int Pallets { get; set; }
    public int OpenSo { get; set; }
    public int OpenIn { get; set; }
    public int Shops { get; set; }
    public string Rotation { get; set; } = "";
    public DateTime? ContractEnd { get; set; }
    public int? DaysLeft { get; set; }
}

public sealed class StorerHead
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? NameEn { get; set; }
    public string Kind { get; set; } = "3pl";          // 3pl | vmi | own
    public string Status { get; set; } = "Onboarding";
    public string? TaxId { get; set; }
    public string? Branch { get; set; }
    public string? Business { get; set; }
    public DateTime? Since { get; set; }
    public DateTime? ContractEnd { get; set; }
    public string? Zip { get; set; }
    public string? Sub { get; set; }
    public string? District { get; set; }
    public string? Province { get; set; }
    public string? Line { get; set; }
    public string Rotation { get; set; } = "FIFO";
    public int MinShelf { get; set; }
    public string Lot { get; set; } = "none";
    // Storer default lot attribute template (Owner-level master.InventoryPolicies row); null = tenant default.
    public Guid? LotTpl { get; set; }
    public string Serial { get; set; } = "none";
    // Storer serial defaults = Owner-level master.InventoryPolicies row ("" = tenant default).
    public string? SerialIn { get; set; }
    public string? SerialOut { get; set; }
    public string? SerialCheck { get; set; }
    public bool SerialCheckLoc { get; set; }
    public bool SerialCheckLot { get; set; }
    public string? SerialLegacy { get; set; }
    public IReadOnlyList<WMS.DAL.Repositories.Master.SerialSkuRow>? SerialSkus { get; set; }
    public decimal TolPct { get; set; }
    public bool Blind { get; set; }
    public bool OverRecv { get; set; }
    public bool QcHold { get; set; }
    public bool Lpn { get; set; }
    public bool MixLot { get; set; } = true;
    public bool Video { get; set; }
    public string Alloc { get; set; } = "manual";      // read-only: from OMS auto-allocate + allocation rules
    public string AllocMode { get; set; } = "full";    // full | partial  (oms.OwnerSettings.AllocateMode)
    public string DocLang { get; set; } = "th";
    public string? Carrier { get; set; }
    public string? Cutoff { get; set; }
    public int Skus { get; set; }
    public decimal Qty { get; set; }
    public int Pallets { get; set; }
    public int OpenSo { get; set; }
    public int OpenIn { get; set; }
    public int Shops { get; set; }
    public int Users { get; set; }
}

public sealed class PartyContact
{
    public string Name { get; set; } = "";
    public string? Role { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public bool Portal { get; set; }
    public string? Notify { get; set; }
}

public sealed class StorerRate
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Unit { get; set; } = "";
    public decimal Rate { get; set; }
    public string Basis { get; set; } = "";
}

public sealed class StorerDetail
{
    public Guid? Id { get; set; }
    public StorerHead Head { get; set; } = new();
    public List<PartyContact> People { get; set; } = new();
    public List<StorerRate> Rates { get; set; } = new();
    public Guid? RateCardId { get; set; }
    public string? RateCardCode { get; set; }
}

// ---------------- Consignee ----------------
public sealed class ConsigneeListRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Owner { get; set; }
    public string? Type { get; set; }
    public string Status { get; set; } = "";
    public int ShipTos { get; set; }
    public string? Province { get; set; }
    public string? Window { get; set; }
    public bool Appt { get; set; }
    public bool Asn { get; set; }
    public int? MinShelfPct { get; set; }
    public DateTime? Last { get; set; }
    public int Orders30 { get; set; }
}

public sealed class ConsigneeHead
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Owner { get; set; }
    public string? Type { get; set; } = "mt";
    public string Status { get; set; } = "Active";
    public string? TaxId { get; set; }
    public string? Window { get; set; }
    public bool Appt { get; set; }
    public int? ApptLead { get; set; }
    public bool Asn { get; set; }
    public int? MinShelfPct { get; set; }
    public string? Label { get; set; }
    public string? Pallet { get; set; }
    public int? MaxHeight { get; set; }
    public string? Carrier { get; set; }
    public string? Pod { get; set; }
    public string? Docs { get; set; }
    public bool SingleLot { get; set; }
    public string? Note { get; set; }
    public int Orders30 { get; set; }
    public DateTime? Last { get; set; }
}

public sealed class ConsigneeShipTo
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Line { get; set; }
    public string? Zip { get; set; }
    public string? Sub { get; set; }
    public string? District { get; set; }
    public string? Province { get; set; }
    public string? Window { get; set; }
    public string? Contact { get; set; }
    public string? Phone { get; set; }
    public bool IsDefault { get; set; }
}

public sealed class ConsigneeDetail
{
    public Guid? Id { get; set; }
    public ConsigneeHead Head { get; set; } = new();
    public List<ConsigneeShipTo> Tos { get; set; } = new();
}

// ---------------- Supplier ----------------
public sealed class SupplierListRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Owner { get; set; }
    public string Country { get; set; } = "TH";
    public string Status { get; set; } = "";
    public int? Lead { get; set; }
    public bool Asn { get; set; }
    public decimal Tol { get; set; }
    public string Qc { get; set; } = "none";
    public bool Lpn { get; set; }
    public int OpenPo { get; set; }
    public decimal? OnTime { get; set; }
    public DateTime? Last { get; set; }
}

public sealed class SupplierHead
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Owner { get; set; }
    public string Country { get; set; } = "TH";
    public string Status { get; set; } = "Active";
    public string? TaxId { get; set; }
    public int? Lead { get; set; }
    public bool Asn { get; set; }
    public int? AsnLead { get; set; }
    public decimal Tol { get; set; }
    public bool OverRecv { get; set; }
    public string Qc { get; set; } = "none";
    public string? Aql { get; set; }
    public bool Lpn { get; set; }
    public string? LabelReq { get; set; }
    public int? MinShelfPct { get; set; }
    public string? Dock { get; set; }
    public bool Appt { get; set; }
    public string? Incoterm { get; set; }
    public string? Contact { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? Line { get; set; }
    public string? Zip { get; set; }
    public string? Sub { get; set; }
    public string? District { get; set; }
    public string? Province { get; set; }
    public int OpenPo { get; set; }
    public decimal? OnTime { get; set; }
    public DateTime? Last { get; set; }
}

public sealed class SupplierSku
{
    public string? SupSku { get; set; }
    public string Sku { get; set; } = "";
    public string? Name { get; set; }
    public string? Uom { get; set; }
    public decimal? Moq { get; set; }
    public int? Lead { get; set; }
    public string? Barcode { get; set; }
}

public sealed class SupplierPerf
{
    public string Month { get; set; } = "";
    public int Receipts { get; set; }
    public decimal OnTime { get; set; }
    public int? Short_ { get; set; }
    public int? Damage { get; set; }
}

public sealed class SupplierDetail
{
    public Guid? Id { get; set; }
    public SupplierHead Head { get; set; } = new();
    public List<SupplierSku> Skus { get; set; } = new();
    public List<SupplierPerf> Perf { get; set; } = new();
}
