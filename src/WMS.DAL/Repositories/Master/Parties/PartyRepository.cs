using System.Data;
using System.Transactions;
using Dapper;
using WMS.Common.Multitenancy;

namespace WMS.DAL.Repositories.Master.Parties;

// Storer / Consignee / Supplier screens (migration 080).
// Index use: lists filter on IX_Owners_Type_Status / IX_Customers_Owner (+ IX_Owners_Parent for a Storer's suppliers);
// per-row stats seek IX_Products_Owner, IX_Stock_Owner, IX_PurchaseOrders_Owner_Status, IX_Shops_Owner,
// IX_PurchaseOrders_Supplier -> IX_ReceivingHeaders_PurchaseOrder, IX_SalesOrders_Customer (CustomerId, OrderDate);
// open sales orders per Storer start from IX_SalesOrders_Status and join lines on UX_SalesOrderLines_So_LineNumber.
// Children: IX_OwnerContacts_Owner, UX_CustomerShipTos, UX_SupplierProducts.
internal sealed partial class PartyRepository : IPartyRepository
{
    private static readonly string[] StorerTypes = { "Self", "Customer3PL", "VMI" };
    private const string OpenSoStatuses = "('Draft','Open','Allocating','Allocated','Picking','Picked','PartiallyPicked','Packed')";

    private readonly IDbConnection _db;
    public PartyRepository(IDbConnection db) => _db = db;

    private static DateTime Today => DateTime.UtcNow.AddHours(7).Date;
    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    private static TransactionScope Tx() => new(TransactionScopeOption.Required,
        new TransactionOptions { IsolationLevel = System.Transactions.IsolationLevel.ReadCommitted }, TransactionScopeAsyncFlowOption.Enabled);

    private static PartyPage<T> Page<T>(PartyFilter f, int size, int total, IEnumerable<T> items, IEnumerable<PartyCount> counts) => new()
    {
        Items = items.ToList(), Total = total, Page = Math.Max(1, f.Page), PageSize = size,
        TotalPages = (int)Math.Ceiling(total / (double)size), Counts = counts.ToList(),
    };

    private static List<PartyCount> CountsOf(IDictionary<string, object> row) =>
        row.Select(kv => new PartyCount(kv.Key, Convert.ToInt32(kv.Value ?? 0))).ToList();

    public async Task<IReadOnlyList<OwnerPick>> GetStorerPicksAsync(CancellationToken ct = default) =>
        (await _db.QueryAsync<OwnerPick>(new CommandDefinition(@"
            SELECT Id, Code, Name, OwnerType FROM master.Owners
            WHERE OwnerType IN ('Self','Customer3PL','VMI') AND Status <> 'Inactive'
            ORDER BY CASE OwnerType WHEN 'Self' THEN 1 ELSE 0 END, Code;", cancellationToken: ct))).ToList();

    private async Task<Guid?> OwnerIdAsync(string? code, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(code) ? null : await _db.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT Id FROM master.Owners WHERE Code = @code AND OwnerType IN ('Self','Customer3PL','VMI')", new { code = code.Trim() }, cancellationToken: ct));

    private static string Addr(string? line, string? sub, string? district, string? province, string? zip) =>
        string.Join(" ", new[] { line, sub, district, province, zip }.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim()));

    // ======================= Storers =======================
    public async Task<PartyPage<StorerListRow>> GetStorersAsync(PartyFilter f, CancellationToken ct = default)
    {
        var size = Math.Clamp(f.PageSize, 1, WMS.DAL.Common.ExportLimit.Max);
        var args = new
        {
            search = Blank(f.Search), like = $"%{f.Search?.Trim()}%", soon = Today.AddDays(60), today = Today,
            skip = (Math.Max(1, f.Page) - 1) * size, take = size,
        };
        const string baseWhere = @"o.OwnerType IN ('Self','Customer3PL','VMI')
              AND (@search IS NULL OR o.Code LIKE @like OR o.Name LIKE @like OR o.NameEn LIKE @like OR o.TaxId LIKE @like OR o.ContactName LIKE @like)";
        var tab = f.Tab switch
        {
            "active" => "AND o.Status = 'Active'",
            "onb" => "AND o.Status = 'Onboarding'",
            "susp" => "AND o.Status = 'Suspended'",
            "exp" => "AND o.ContractEnd IS NOT NULL AND o.ContractEnd <= @soon",
            _ => "",
        };
        using var m = await _db.QueryMultipleAsync(new CommandDefinition($@"
            SELECT COUNT(*) AS [all], SUM(CASE WHEN o.Status = 'Active' THEN 1 ELSE 0 END) AS active,
                   SUM(CASE WHEN o.Status = 'Onboarding' THEN 1 ELSE 0 END) AS onb,
                   SUM(CASE WHEN o.ContractEnd IS NOT NULL AND o.ContractEnd <= @soon THEN 1 ELSE 0 END) AS [exp],
                   SUM(CASE WHEN o.Status = 'Suspended' THEN 1 ELSE 0 END) AS susp
            FROM master.Owners o WHERE {baseWhere};
            SELECT COUNT(*) FROM master.Owners o WHERE {baseWhere} {tab};
            WITH pg AS (
                SELECT o.Id FROM master.Owners o WHERE {baseWhere} {tab}
                ORDER BY CASE o.OwnerType WHEN 'Self' THEN 1 ELSE 0 END, o.Code
                OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY),
            so AS (
                SELECT sl.OwnerId, COUNT(DISTINCT sl.SalesOrderId) AS n
                FROM outbound.SalesOrders s JOIN outbound.SalesOrderLines sl ON sl.SalesOrderId = s.Id
                WHERE s.Status IN {OpenSoStatuses} AND sl.OwnerId IN (SELECT Id FROM pg)
                GROUP BY sl.OwnerId)
            SELECT o.Id, o.Code, o.Name, o.Status, o.Business, o.Rotation, o.ContractEnd,
                   CASE o.OwnerType WHEN 'Self' THEN 'own' WHEN 'VMI' THEN 'vmi' ELSE '3pl' END AS Kind,
                   CASE WHEN o.ContractEnd IS NULL THEN NULL ELSE DATEDIFF(day, @today, o.ContractEnd) END AS DaysLeft,
                   sk.n AS Skus, st.Qty, st.Pallets, ISNULL(so.n, 0) AS OpenSo, pin.n AS OpenIn, sh.n AS Shops
            FROM pg JOIN master.Owners o ON o.Id = pg.Id
            OUTER APPLY (SELECT COUNT(*) AS n FROM master.Products p WHERE p.OwnerId = o.Id) sk
            OUTER APPLY (SELECT ISNULL(SUM(s.QuantityOnHand), 0) AS Qty, COUNT(DISTINCT s.PalletId) AS Pallets
                         FROM inventory.Stock s WHERE s.OwnerId = o.Id AND s.QuantityOnHand > 0) st
            OUTER APPLY (SELECT COUNT(*) AS n FROM inbound.PurchaseOrders po WHERE po.OwnerId = o.Id AND po.Status IN ('Open','Receiving')) pin
            OUTER APPLY (SELECT COUNT(*) AS n FROM oms.Shops x WHERE x.OwnerId = o.Id) sh
            LEFT JOIN so ON so.OwnerId = o.Id
            ORDER BY CASE o.OwnerType WHEN 'Self' THEN 1 ELSE 0 END, o.Code;", args, cancellationToken: ct));
        var counts = CountsOf((IDictionary<string, object>)await m.ReadSingleAsync());
        var total = await m.ReadSingleAsync<int>();
        return Page(f, size, total, await m.ReadAsync<StorerListRow>(), counts);
    }

    public async Task<StorerDetail?> GetStorerAsync(Guid id, CancellationToken ct = default)
    {
        using var m = await _db.QueryMultipleAsync(new CommandDefinition($@"
            SELECT o.Code, o.Name, o.NameEn, o.Status, o.TaxId, o.Branch, o.Business, o.ContractStart AS Since, o.ContractEnd,
                   CASE o.OwnerType WHEN 'Self' THEN 'own' WHEN 'VMI' THEN 'vmi' ELSE '3pl' END AS Kind,
                   o.Zip, o.SubDistrict AS Sub, o.District, o.Province, o.AddrLine AS Line,
                   o.Rotation, CASE o.LotControl WHEN 'none' THEN 'none' ELSE 'lot' END AS Lot, o.SerialControl AS Serial,
                   o.RecvTolPct AS TolPct, o.BlindReceive AS Blind, o.OverReceive AS OverRecv, o.QcHold, o.LpnRequired AS Lpn,
                   o.MixLot, o.PackVideo AS Video, o.DefaultCarrier AS Carrier, o.CutoffTime AS Cutoff,
                   ISNULL(os.MinShelfLifeDaysForSale, 0) AS MinShelf,
                   CASE WHEN os.AllocateMode = 'FullOnly' THEN 'full' WHEN os.AllocateMode = 'Partial' THEN 'partial' ELSE 'full' END AS AllocMode,
                   ISNULL(os.DocLanguage, 'th') AS DocLang,
                   CASE WHEN os.AutoAllocate = 1 THEN 'instant'
                        WHEN EXISTS (SELECT 1 FROM outbound.AllocationRules r WHERE r.OwnerId = o.Id AND r.IsEnabled = 1 AND r.Mode = 'schedule') THEN 'schedule'
                        ELSE 'manual' END AS Alloc,
                   (SELECT COUNT(*) FROM master.Products p WHERE p.OwnerId = o.Id) AS Skus,
                   (SELECT ISNULL(SUM(s.QuantityOnHand), 0) FROM inventory.Stock s WHERE s.OwnerId = o.Id AND s.QuantityOnHand > 0) AS Qty,
                   (SELECT COUNT(DISTINCT s.PalletId) FROM inventory.Stock s WHERE s.OwnerId = o.Id AND s.QuantityOnHand > 0) AS Pallets,
                   (SELECT COUNT(DISTINCT sl.SalesOrderId) FROM outbound.SalesOrders so JOIN outbound.SalesOrderLines sl ON sl.SalesOrderId = so.Id
                     WHERE so.Status IN {OpenSoStatuses} AND sl.OwnerId = o.Id) AS OpenSo,
                   (SELECT COUNT(*) FROM inbound.PurchaseOrders po WHERE po.OwnerId = o.Id AND po.Status IN ('Open','Receiving')) AS OpenIn,
                   (SELECT COUNT(*) FROM oms.Shops x WHERE x.OwnerId = o.Id) AS Shops,
                   (SELECT COUNT(*) FROM master.OwnerContacts c WHERE c.OwnerId = o.Id AND c.PortalAccess = 1) AS Users
            FROM master.Owners o LEFT JOIN oms.OwnerSettings os ON os.OwnerId = o.Id
            WHERE o.Id = @id AND o.OwnerType IN ('Self','Customer3PL','VMI');
            SELECT Name, Role, Phone, Email, PortalAccess AS Portal, Notify FROM master.OwnerContacts WHERE OwnerId = @id ORDER BY SortNo;
            SELECT TOP 1 Id, Code, MinimumMonthlyCharge FROM billing.RateCards WHERE OwnerId = @id AND Status = 'Active' ORDER BY EffectiveFrom DESC;",
            new { id }, cancellationToken: ct));
        var head = await m.ReadSingleOrDefaultAsync<StorerHead>();
        if (head is null) return null;
        var d = new StorerDetail { Id = id, Head = head, People = (await m.ReadAsync<PartyContact>()).ToList() };
        var c = await m.ReadSingleOrDefaultAsync<RateCardPick>();
        if (c is not null)
        {
            d.RateCardId = c.Id; d.RateCardCode = c.Code;
            d.Rates = (await _db.QueryAsync<StorerRate>(new CommandDefinition(@"
                SELECT ActivityType AS Code, ISNULL(Description, ActivityType) AS Name, ISNULL(StorageUnit, Basis) AS Unit,
                       UnitPrice AS Rate, Basis
                FROM billing.RateCardLines WHERE RateCardId = @rc AND IsActive = 1 ORDER BY ActivityType;", new { rc = c.Id }, cancellationToken: ct))).ToList();
            if (c.MinimumMonthlyCharge is > 0)
                d.Rates.Add(new StorerRate { Code = "MIN-MTH", Name = "ขั้นต่ำต่อเดือน", Unit = "เดือน", Rate = c.MinimumMonthlyCharge.Value, Basis = "เก็บส่วนต่างถ้ายอดรวมต่ำกว่า" });
        }
        return d;
    }

    public async Task<Guid> SaveStorerAsync(StorerDetail body, Guid? userId, CancellationToken ct = default)
    {
        var h = body.Head ?? throw new ArgumentException("ไม่มีข้อมูล");
        var code = Blank(h.Code)?.ToUpperInvariant() ?? throw new ArgumentException("กรอกรหัส");
        if (Blank(h.Name) is null) throw new ArgumentException("กรอกชื่อบริษัท");
        if (h.Status is not ("Active" or "Onboarding" or "Suspended" or "Inactive")) throw new ArgumentException("สถานะไม่ถูกต้อง");
        if (h.Rotation is not ("FIFO" or "FEFO" or "LIFO")) throw new ArgumentException("การหมุนเวียนไม่ถูกต้อง");
        if (h.Serial is not ("none" or "in" or "out" or "both")) throw new ArgumentException("ค่า Serial ไม่ถูกต้อง");
        if (h.TolPct is < 0 or > 100) throw new ArgumentException("% รับเกิน / ขาด ต้องอยู่ระหว่าง 0-100");
        if (h.Cutoff is { Length: > 0 } cut && !TimeSpan.TryParse(cut, out _)) throw new ArgumentException("ตัดรอบส่งต้องเป็นเวลา เช่น 15:00");
        var type = h.Kind switch { "own" => "Self", "vmi" => "VMI", _ => "Customer3PL" };
        var people = (body.People ?? new()).Where(p => !string.IsNullOrWhiteSpace(p.Name)).ToList();
        var first = people.FirstOrDefault();
        var args = new
        {
            id = body.Id ?? Guid.NewGuid(), code, name = h.Name.Trim(), nameEn = Blank(h.NameEn), type, status = h.Status,
            taxId = Blank(h.TaxId), branch = Blank(h.Branch), business = Blank(h.Business), since = h.Since?.Date, contractEnd = h.ContractEnd?.Date,
            zip = Blank(h.Zip), sub = Blank(h.Sub), district = Blank(h.District), province = Blank(h.Province), line = Blank(h.Line),
            address = Blank(Addr(h.Line, h.Sub, h.District, h.Province, h.Zip)),
            rotation = h.Rotation, lot = h.Lot == "none" ? "none" : "lotexp", serial = h.Serial, tol = h.TolPct, blind = h.Blind, over = h.OverRecv,
            qc = h.QcHold, lpn = h.Lpn, mix = h.MixLot, video = h.Video, carrier = Blank(h.Carrier), cutoff = Blank(h.Cutoff),
            contact = Blank(first?.Name), phone = Blank(first?.Phone), email = Blank(first?.Email), portal = people.Any(p => p.Portal),
            active = h.Status is "Active" or "Onboarding", user = userId,
            minShelf = Math.Max(0, h.MinShelf), allocMode = h.AllocMode == "partial" ? "Partial" : "FullOnly",
            docLang = h.DocLang is "en" or "both" ? h.DocLang : "th",
        };
        using var scope = Tx();
        if (body.Id is null)
        {
            if (await _db.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM master.Owners WHERE Code = @code", new { code }, cancellationToken: ct)) > 0)
                throw new InvalidOperationException($"รหัส {code} มีอยู่แล้ว");
            await _db.ExecuteAsync(new CommandDefinition(@"
                INSERT INTO master.Owners (Id, Code, Name, LegalName, OwnerType, ContactName, Email, Phone, Address, TaxId, HasPortalAccess, IsActive, CreatedAt, CreatedBy,
                    NameEn, Status, Branch, Business, ContractStart, ContractEnd, AddrLine, Zip, SubDistrict, District, Province,
                    Rotation, LotControl, SerialControl, RecvTolPct, BlindReceive, OverReceive, QcHold, LpnRequired, MixLot, PackVideo, DefaultCarrier, CutoffTime)
                VALUES (@id, @code, @name, @name, @type, @contact, @email, @phone, @address, @taxId, @portal, @active, SYSUTCDATETIME(), @user,
                    @nameEn, @status, @branch, @business, @since, @contractEnd, @line, @zip, @sub, @district, @province,
                    @rotation, @lot, @serial, @tol, @blind, @over, @qc, @lpn, @mix, @video, @carrier, @cutoff);", args, cancellationToken: ct));
        }
        else
        {
            var n = await _db.ExecuteAsync(new CommandDefinition(@"
                UPDATE master.Owners SET Name = @name, OwnerType = @type, ContactName = @contact, Email = @email, Phone = @phone, Address = @address,
                    TaxId = @taxId, HasPortalAccess = @portal, IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user,
                    NameEn = @nameEn, Status = @status, Branch = @branch, Business = @business, ContractStart = @since, ContractEnd = @contractEnd,
                    AddrLine = @line, Zip = @zip, SubDistrict = @sub, District = @district, Province = @province,
                    Rotation = @rotation, LotControl = CASE WHEN @lot = 'none' THEN 'none' WHEN LotControl = 'none' THEN @lot ELSE LotControl END,
                    SerialControl = @serial, RecvTolPct = @tol, BlindReceive = @blind, OverReceive = @over, QcHold = @qc, LpnRequired = @lpn,
                    MixLot = @mix, PackVideo = @video, DefaultCarrier = @carrier, CutoffTime = @cutoff
                WHERE Id = @id AND OwnerType IN ('Self','Customer3PL','VMI');", args, cancellationToken: ct));
            if (n == 0) throw new InvalidOperationException("ไม่พบเจ้าของสินค้า");
        }
        await _db.ExecuteAsync(new CommandDefinition(@"
            UPDATE oms.OwnerSettings SET MinShelfLifeDaysForSale = @minShelf, AllocateMode = @allocMode, DocLanguage = @docLang,
                UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user
            WHERE OwnerId = @id AND (ISNULL(MinShelfLifeDaysForSale, -1) <> @minShelf OR AllocateMode <> @allocMode OR DocLanguage <> @docLang);
            IF NOT EXISTS (SELECT 1 FROM oms.OwnerSettings WHERE OwnerId = @id)
                INSERT INTO oms.OwnerSettings (Id, OwnerId, MinShelfLifeDaysForSale, AllocateMode, DocLanguage, AutoAllocate, CreatedBy)
                VALUES (NEWID(), @id, @minShelf, @allocMode, @docLang, 0, @user);", args, cancellationToken: ct));
        await ReplaceContactsAsync(args.id, people, userId, ct);
        scope.Complete();
        return args.id;
    }

    private async Task ReplaceContactsAsync(Guid ownerId, List<PartyContact> people, Guid? userId, CancellationToken ct)
    {
        var old = (await _db.QueryAsync<ContactRow>(
            new CommandDefinition("SELECT Id, SortNo, Name, Role, Phone, Email, PortalAccess, Notify FROM master.OwnerContacts WHERE OwnerId = @ownerId ORDER BY SortNo",
                new { ownerId }, cancellationToken: ct))).ToList();
        // Update in place by position so the audit log shows field changes, not delete + insert.
        for (var i = 0; i < people.Count; i++)
        {
            var p = people[i];
            var a = new { ownerId, sort = i + 1, name = p.Name.Trim(), role = Blank(p.Role), phone = Blank(p.Phone), email = Blank(p.Email), portal = p.Portal, notify = Blank(p.Notify), user = userId };
            if (i < old.Count)
            {
                var o = old[i];
                if (o.SortNo == a.sort && o.Name == a.name && o.Role == a.role && o.Phone == a.phone && o.Email == a.email && o.PortalAccess == a.portal && o.Notify == a.notify) continue;
                await _db.ExecuteAsync(new CommandDefinition(@"UPDATE master.OwnerContacts SET SortNo = @sort, Name = @name, Role = @role, Phone = @phone, Email = @email,
                    PortalAccess = @portal, Notify = @notify, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user WHERE Id = @id;", new { a.sort, a.name, a.role, a.phone, a.email, a.portal, a.notify, a.user, id = o.Id }, cancellationToken: ct));
            }
            else
                await _db.ExecuteAsync(new CommandDefinition(@"INSERT INTO master.OwnerContacts (Id, OwnerId, SortNo, Name, Role, Phone, Email, PortalAccess, Notify, CreatedAt, CreatedBy)
                    VALUES (@id, @ownerId, @sort, @name, @role, @phone, @email, @portal, @notify, SYSUTCDATETIME(), @user);", new { id = Guid.NewGuid(), a.ownerId, a.sort, a.name, a.role, a.phone, a.email, a.portal, a.notify, a.user }, cancellationToken: ct));
        }
        if (old.Count > people.Count)
            await _db.ExecuteAsync(new CommandDefinition("DELETE FROM master.OwnerContacts WHERE Id IN @ids",
                new { ids = old.Skip(people.Count).Select(x => x.Id).ToList() }, cancellationToken: ct));
    }
}

internal sealed class RateCardPick { public Guid Id { get; set; } public string Code { get; set; } = ""; public decimal? MinimumMonthlyCharge { get; set; } }
internal sealed class ContactRow
{
    public Guid Id { get; set; }
    public int SortNo { get; set; }
    public string Name { get; set; } = "";
    public string? Role { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public bool PortalAccess { get; set; }
    public string? Notify { get; set; }
}

public sealed class PartyRepositoryFactory : IPartyRepositoryFactory
{
    private readonly ITenantConnectionFactory _connections;
    public PartyRepositoryFactory(ITenantConnectionFactory connections) => _connections = connections;
    public IPartyRepository For(Guid tenantId) => new PartyRepository(_connections.CreateConnection(tenantId));
}
