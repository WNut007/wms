using Dapper;

namespace WMS.DAL.Repositories.Master.Parties;

// Consignees (master.Customers + CustomerShipTos) and Suppliers (master.Owners Supplier/VMI + SupplierProducts).
internal sealed partial class PartyRepository
{
    // ======================= Consignees =======================
    public async Task<PartyPage<ConsigneeListRow>> GetConsigneesAsync(PartyFilter f, CancellationToken ct = default)
    {
        var size = Math.Clamp(f.PageSize, 1, WMS.DAL.Common.ExportLimit.Max);
        var args = new
        {
            search = Blank(f.Search), like = $"%{f.Search?.Trim()}%", owner = f.OwnerId, d30 = Today.AddDays(-30), d90 = Today.AddDays(-90),
            skip = (Math.Max(1, f.Page) - 1) * size, take = size,
        };
        const string from = @"FROM master.Customers c
            OUTER APPLY (SELECT TOP 1 so.OrderDate FROM outbound.SalesOrders so WHERE so.CustomerId = c.Id ORDER BY so.OrderDate DESC) lo
            WHERE (@owner IS NULL OR c.OwnerId = @owner)
              AND (@search IS NULL OR c.Code LIKE @like OR c.Name LIKE @like OR c.TaxId LIKE @like
                   OR EXISTS (SELECT 1 FROM master.CustomerShipTos t WHERE t.CustomerId = c.Id AND (t.Name LIKE @like OR t.Province LIKE @like)))";
        var tab = f.Tab switch
        {
            "mt" => "AND c.ConsigneeType = 'mt'",
            "dist" => "AND c.ConsigneeType IN ('dist','store','b2b')",
            "appt" => "AND c.ApptRequired = 1",
            "idle" => "AND (lo.OrderDate IS NULL OR lo.OrderDate < @d90)",
            _ => "",
        };
        using var m = await _db.QueryMultipleAsync(new CommandDefinition($@"
            SELECT COUNT(*) AS [all], SUM(CASE WHEN c.ConsigneeType = 'mt' THEN 1 ELSE 0 END) AS mt,
                   SUM(CASE WHEN c.ConsigneeType IN ('dist','store','b2b') THEN 1 ELSE 0 END) AS dist,
                   SUM(CASE WHEN c.ApptRequired = 1 THEN 1 ELSE 0 END) AS appt,
                   SUM(CASE WHEN lo.OrderDate IS NULL OR lo.OrderDate < @d90 THEN 1 ELSE 0 END) AS idle
            {from};
            SELECT COUNT(*) {from} {tab};
            SELECT c.Id, c.Code, c.Name, o.Code AS Owner, c.ConsigneeType AS Type, c.Status, c.ReceiveWindow AS Window, c.ApptRequired AS Appt,
                   c.AsnRequired AS Asn, c.MinShelfPct, CAST(lo.OrderDate AS datetime2) AS Last, ISNULL(n30.n, 0) AS Orders30,
                   ISNULL(t.n, 0) AS ShipTos,
                   CASE WHEN t.n > 1 THEN CONCAT(t.prov, ' +', t.n - 1) ELSE t.prov END AS Province
            {from.Replace("WHERE (@owner", @"LEFT JOIN master.Owners o ON o.Id = c.OwnerId
            OUTER APPLY (SELECT COUNT(*) AS n, MAX(CASE WHEN x.IsDefault = 1 THEN x.Province END) AS prov
                         FROM master.CustomerShipTos x WHERE x.CustomerId = c.Id AND x.IsActive = 1) t
            OUTER APPLY (SELECT COUNT(*) AS n FROM outbound.SalesOrders so WHERE so.CustomerId = c.Id AND so.OrderDate >= @d30) n30
            WHERE (@owner")} {tab}
            ORDER BY c.Code OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;", args, cancellationToken: ct));
        var counts = CountsOf((IDictionary<string, object>)await m.ReadSingleAsync());
        var total = await m.ReadSingleAsync<int>();
        return Page(f, size, total, await m.ReadAsync<ConsigneeListRow>(), counts);
    }

    public async Task<ConsigneeDetail?> GetConsigneeAsync(Guid id, CancellationToken ct = default)
    {
        using var m = await _db.QueryMultipleAsync(new CommandDefinition(@"
            SELECT c.Code, c.Name, o.Code AS Owner, c.ConsigneeType AS Type, c.Status, c.TaxId, c.ReceiveWindow AS Window, c.ApptRequired AS Appt,
                   c.ApptLeadHours AS ApptLead, c.AsnRequired AS Asn, c.MinShelfPct, c.LabelReq AS Label, c.PalletReq AS Pallet, c.MaxHeightCm AS MaxHeight,
                   c.DefaultCarrier AS Carrier, c.PodReq AS Pod, c.DocsReq AS Docs, c.SingleLot, c.DeliveryNote AS Note,
                   (SELECT COUNT(*) FROM outbound.SalesOrders so WHERE so.CustomerId = c.Id AND so.OrderDate >= @d30) AS Orders30,
                   (SELECT CAST(MAX(so.OrderDate) AS datetime2) FROM outbound.SalesOrders so WHERE so.CustomerId = c.Id) AS Last
            FROM master.Customers c LEFT JOIN master.Owners o ON o.Id = c.OwnerId WHERE c.Id = @id;
            SELECT Code, Name, AddrLine AS Line, Zip, SubDistrict AS Sub, District, Province, ReceiveWindow AS Window, ContactName AS Contact, Phone, IsDefault
            FROM master.CustomerShipTos WHERE CustomerId = @id AND IsActive = 1 ORDER BY IsDefault DESC, Code;",
            new { id, d30 = Today.AddDays(-30) }, cancellationToken: ct));
        var head = await m.ReadSingleOrDefaultAsync<ConsigneeHead>();
        return head is null ? null : new ConsigneeDetail { Id = id, Head = head, Tos = (await m.ReadAsync<ConsigneeShipTo>()).ToList() };
    }

    public async Task<Guid> SaveConsigneeAsync(ConsigneeDetail body, Guid? userId, CancellationToken ct = default)
    {
        var h = body.Head ?? throw new ArgumentException("ไม่มีข้อมูล");
        var code = Blank(h.Code)?.ToUpperInvariant() ?? throw new ArgumentException("กรอกรหัสผู้รับ");
        if (Blank(h.Name) is null) throw new ArgumentException("กรอกชื่อผู้รับ");
        if (h.Status is not ("Active" or "Inactive" or "Suspended" or "Draft")) throw new ArgumentException("สถานะไม่ถูกต้อง");
        if (h.Type is not (null or "mt" or "store" or "dist" or "b2b")) throw new ArgumentException("ประเภทไม่ถูกต้อง");
        var ownerId = await OwnerIdAsync(h.Owner, ct) ?? throw new ArgumentException("เลือกเจ้าของสินค้า (Storer)");
        var tos = (body.Tos ?? new()).Where(t => !string.IsNullOrWhiteSpace(t.Code) || !string.IsNullOrWhiteSpace(t.Name)).ToList();
        foreach (var t in tos)
        {
            t.Code = Blank(t.Code)?.ToUpperInvariant() ?? throw new ArgumentException("สาขาปลายทางต้องมีรหัส");
            if (Blank(t.Name) is null) throw new ArgumentException($"สาขา {t.Code}: กรอกชื่อ");
        }
        var dup = tos.GroupBy(t => t.Code).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null) throw new ArgumentException($"รหัสสาขา {dup.Key} ซ้ำ");
        if (tos.Count > 0 && !tos.Any(t => t.IsDefault)) tos[0].IsDefault = true;
        var args = new
        {
            id = body.Id ?? Guid.NewGuid(), code, name = h.Name.Trim(), ownerId, type = h.Type, status = h.Status, taxId = Blank(h.TaxId),
            window = Blank(h.Window), appt = h.Appt, apptLead = h.Appt ? h.ApptLead : null, asn = h.Asn, minShelf = h.MinShelfPct is > 0 ? h.MinShelfPct : null,
            label = Blank(h.Label), pallet = Blank(h.Pallet), maxH = h.MaxHeight is > 0 ? h.MaxHeight : null, carrier = Blank(h.Carrier),
            pod = Blank(h.Pod), docs = Blank(h.Docs), single = h.SingleLot, note = Blank(h.Note), user = userId,
        };
        using var scope = Tx();
        if (body.Id is null)
        {
            if (await _db.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM master.Customers WHERE Code = @code", new { code }, cancellationToken: ct)) > 0)
                throw new InvalidOperationException($"รหัส {code} มีอยู่แล้ว");
            await _db.ExecuteAsync(new CommandDefinition(@"
                INSERT INTO master.Customers (Id, Code, Name, CustomerType, CompanyName, TaxId, IsKeyAccount, IsStrategic, Status, CreatedAt, CreatedBy,
                    OwnerId, ConsigneeType, ReceiveWindow, ApptRequired, ApptLeadHours, AsnRequired, MinShelfPct, LabelReq, PalletReq, MaxHeightCm,
                    DefaultCarrier, PodReq, DocsReq, SingleLot, DeliveryNote)
                VALUES (@id, @code, @name, 'B2B', @name, @taxId, 0, 0, @status, SYSUTCDATETIME(), @user,
                    @ownerId, @type, @window, @appt, @apptLead, @asn, @minShelf, @label, @pallet, @maxH, @carrier, @pod, @docs, @single, @note);", args, cancellationToken: ct));
        }
        else
        {
            var n = await _db.ExecuteAsync(new CommandDefinition(@"
                UPDATE master.Customers SET Name = @name, TaxId = @taxId, Status = @status, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user,
                    OwnerId = @ownerId, ConsigneeType = @type, ReceiveWindow = @window, ApptRequired = @appt, ApptLeadHours = @apptLead, AsnRequired = @asn,
                    MinShelfPct = @minShelf, LabelReq = @label, PalletReq = @pallet, MaxHeightCm = @maxH, DefaultCarrier = @carrier, PodReq = @pod,
                    DocsReq = @docs, SingleLot = @single, DeliveryNote = @note
                WHERE Id = @id;", args, cancellationToken: ct));
            if (n == 0) throw new InvalidOperationException("ไม่พบผู้รับ");
        }
        // Ship-tos keyed by code: update / insert / deactivate (sales orders may point at them later, so no hard delete).
        var old = (await _db.QueryAsync<(Guid Id, string Code)>(new CommandDefinition("SELECT Id, Code FROM master.CustomerShipTos WHERE CustomerId = @id",
            new { args.id }, cancellationToken: ct))).ToDictionary(x => x.Code, x => x.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var t in tos)
        {
            var a = new { cid = args.id, t.Code, name = t.Name.Trim(), line = Blank(t.Line), zip = Blank(t.Zip), sub = Blank(t.Sub), district = Blank(t.District),
                province = Blank(t.Province), window = Blank(t.Window), contact = Blank(t.Contact), phone = Blank(t.Phone), def = t.IsDefault, user = userId,
                tid = old.TryGetValue(t.Code, out var e) ? e : Guid.NewGuid() };
            await _db.ExecuteAsync(new CommandDefinition(old.ContainsKey(t.Code) ? @"
                UPDATE master.CustomerShipTos SET Name = @name, AddrLine = @line, Zip = @zip, SubDistrict = @sub, District = @district, Province = @province,
                    ReceiveWindow = @window, ContactName = @contact, Phone = @phone, IsDefault = @def, IsActive = 1, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user
                WHERE Id = @tid AND (Name <> @name OR ISNULL(AddrLine,'') <> ISNULL(@line,'') OR ISNULL(Zip,'') <> ISNULL(@zip,'') OR ISNULL(SubDistrict,'') <> ISNULL(@sub,'')
                    OR ISNULL(District,'') <> ISNULL(@district,'') OR ISNULL(Province,'') <> ISNULL(@province,'') OR ISNULL(ReceiveWindow,'') <> ISNULL(@window,'')
                    OR ISNULL(ContactName,'') <> ISNULL(@contact,'') OR ISNULL(Phone,'') <> ISNULL(@phone,'') OR IsDefault <> @def OR IsActive = 0);" : @"
                INSERT INTO master.CustomerShipTos (Id, CustomerId, Code, Name, AddrLine, Zip, SubDistrict, District, Province, ReceiveWindow, ContactName, Phone,
                    IsDefault, IsActive, CreatedAt, CreatedBy)
                VALUES (@tid, @cid, @Code, @name, @line, @zip, @sub, @district, @province, @window, @contact, @phone, @def, 1, SYSUTCDATETIME(), @user);", a, cancellationToken: ct));
        }
        var gone = old.Where(kv => !tos.Any(t => string.Equals(t.Code, kv.Key, StringComparison.OrdinalIgnoreCase))).Select(kv => kv.Value).ToList();
        if (gone.Count > 0)
            await _db.ExecuteAsync(new CommandDefinition("UPDATE master.CustomerShipTos SET IsActive = 0, IsDefault = 0, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user WHERE Id IN @gone AND IsActive = 1",
                new { gone, user = userId }, cancellationToken: ct));
        scope.Complete();
        return args.id;
    }

    // ======================= Suppliers =======================
    private const string SupplierStats = @"
            OUTER APPLY (SELECT COUNT(*) AS n FROM inbound.PurchaseOrders po WHERE po.SupplierId = s.Id AND po.Status IN ('Open','Receiving')) op
            OUTER APPLY (SELECT COUNT(*) AS n,
                                SUM(CASE WHEN po.ExpectedDate IS NULL OR CAST(r.ReceivedAt AS date) <= po.ExpectedDate THEN 1 ELSE 0 END) AS ok,
                                MAX(r.ReceivedAt) AS last
                         FROM inbound.PurchaseOrders po JOIN inbound.ReceivingHeaders r ON r.PurchaseOrderId = po.Id AND r.Status = 'Posted'
                         WHERE po.SupplierId = s.Id AND r.ReceivedAt >= @d180) rc";

    public async Task<PartyPage<SupplierListRow>> GetSuppliersAsync(PartyFilter f, CancellationToken ct = default)
    {
        var size = Math.Clamp(f.PageSize, 1, WMS.DAL.Common.ExportLimit.Max);
        var args = new
        {
            search = Blank(f.Search), like = $"%{f.Search?.Trim()}%", owner = f.OwnerId, d180 = Today.AddDays(-180),
            skip = (Math.Max(1, f.Page) - 1) * size, take = size,
        };
        var from = $@"FROM master.Owners s {SupplierStats}
            WHERE s.OwnerType IN ('Supplier','VMI') AND (@owner IS NULL OR s.ParentOwnerId = @owner OR s.Id = @owner)
              AND (@search IS NULL OR s.Code LIKE @like OR s.Name LIKE @like OR s.ContactName LIKE @like OR s.Email LIKE @like
                   OR EXISTS (SELECT 1 FROM master.SupplierProducts x WHERE x.SupplierId = s.Id AND x.SupplierSku LIKE @like))";
        var tab = f.Tab switch
        {
            "po" => "AND op.n > 0",
            "asn" => "AND s.AsnRequired = 1",
            "qc" => "AND s.QcMode <> 'none'",
            "late" => "AND rc.n > 0 AND rc.ok * 100 < 85 * rc.n",
            _ => "",
        };
        using var m = await _db.QueryMultipleAsync(new CommandDefinition($@"
            SELECT COUNT(*) AS [all], SUM(CASE WHEN op.n > 0 THEN 1 ELSE 0 END) AS po, SUM(CASE WHEN s.AsnRequired = 1 THEN 1 ELSE 0 END) AS asn,
                   SUM(CASE WHEN s.QcMode <> 'none' THEN 1 ELSE 0 END) AS qc, SUM(CASE WHEN rc.n > 0 AND rc.ok * 100 < 85 * rc.n THEN 1 ELSE 0 END) AS late
            {from};
            SELECT COUNT(*) {from} {tab};
            SELECT s.Id, s.Code, s.Name, ISNULL(p.Code, CASE WHEN s.OwnerType = 'VMI' THEN s.Code END) AS Owner, s.Country, s.Status, s.LeadDays AS Lead,
                   s.AsnRequired AS Asn, s.RecvTolPct AS Tol, s.QcMode AS Qc, s.LpnRequired AS Lpn, op.n AS OpenPo,
                   CASE WHEN rc.n > 0 THEN CAST(ROUND(100.0 * rc.ok / rc.n, 0) AS decimal(5,0)) END AS OnTime, rc.last AS Last
            {from.Replace("FROM master.Owners s", "FROM master.Owners s LEFT JOIN master.Owners p ON p.Id = s.ParentOwnerId")} {tab}
            ORDER BY s.Code OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;", args, cancellationToken: ct));
        var counts = CountsOf((IDictionary<string, object>)await m.ReadSingleAsync());
        var total = await m.ReadSingleAsync<int>();
        return Page(f, size, total, await m.ReadAsync<SupplierListRow>(), counts);
    }

    public async Task<SupplierDetail?> GetSupplierAsync(Guid id, CancellationToken ct = default)
    {
        var from = Today.AddDays(1 - Today.Day).AddMonths(-5);
        using var m = await _db.QueryMultipleAsync(new CommandDefinition($@"
            SELECT s.Code, s.Name, ISNULL(p.Code, CASE WHEN s.OwnerType = 'VMI' THEN s.Code END) AS Owner, s.Country, s.Status, s.TaxId, s.LeadDays AS Lead,
                   s.AsnRequired AS Asn, s.AsnLeadHours AS AsnLead, s.RecvTolPct AS Tol, s.OverReceive AS OverRecv, s.QcMode AS Qc, s.Aql,
                   s.LpnRequired AS Lpn, s.LabelReq, s.MinShelfPct, s.DockHint AS Dock, s.ApptRequired AS Appt, s.Incoterm,
                   s.ContactName AS Contact, s.Phone, s.Email, s.AddrLine AS Line, s.Zip, s.SubDistrict AS Sub, s.District, s.Province,
                   op.n AS OpenPo, CASE WHEN rc.n > 0 THEN CAST(ROUND(100.0 * rc.ok / rc.n, 0) AS decimal(5,0)) END AS OnTime, rc.last AS Last
            FROM master.Owners s LEFT JOIN master.Owners p ON p.Id = s.ParentOwnerId {SupplierStats}
            WHERE s.Id = @id AND s.OwnerType IN ('Supplier','VMI');
            SELECT x.SupplierSku AS SupSku, pr.Code AS Sku, pr.Name, x.PackText AS Uom, x.Moq, x.LeadDays AS Lead, x.Barcode
            FROM master.SupplierProducts x JOIN master.Products pr ON pr.Id = x.ProductId WHERE x.SupplierId = @id ORDER BY pr.Code;
            SELECT FORMAT(DATEFROMPARTS(YEAR(r.ReceivedAt), MONTH(r.ReceivedAt), 1), 'MM/yy') AS Month, COUNT(*) AS Receipts,
                   CAST(ROUND(100.0 * SUM(CASE WHEN po.ExpectedDate IS NULL OR CAST(r.ReceivedAt AS date) <= po.ExpectedDate THEN 1 ELSE 0 END) / COUNT(*), 0) AS decimal(5,0)) AS OnTime
            FROM inbound.PurchaseOrders po JOIN inbound.ReceivingHeaders r ON r.PurchaseOrderId = po.Id AND r.Status = 'Posted'
            WHERE po.SupplierId = @id AND r.ReceivedAt >= @from
            GROUP BY YEAR(r.ReceivedAt), MONTH(r.ReceivedAt) ORDER BY YEAR(r.ReceivedAt), MONTH(r.ReceivedAt);",
            new { id, d180 = Today.AddDays(-180), from }, cancellationToken: ct));
        var head = await m.ReadSingleOrDefaultAsync<SupplierHead>();
        if (head is null) return null;
        return new SupplierDetail { Id = id, Head = head, Skus = (await m.ReadAsync<SupplierSku>()).ToList(), Perf = (await m.ReadAsync<SupplierPerf>()).ToList() };
    }

    public async Task<Guid> SaveSupplierAsync(SupplierDetail body, Guid? userId, CancellationToken ct = default)
    {
        var h = body.Head ?? throw new ArgumentException("ไม่มีข้อมูล");
        var code = Blank(h.Code)?.ToUpperInvariant() ?? throw new ArgumentException("กรอกรหัสผู้ขาย");
        if (Blank(h.Name) is null) throw new ArgumentException("กรอกชื่อผู้ขาย");
        if (h.Status is not ("Active" or "Onboarding" or "Suspended" or "Inactive")) throw new ArgumentException("สถานะไม่ถูกต้อง");
        if (h.Qc is not ("none" or "aql" or "full")) throw new ArgumentException("วิธีตรวจ QC ไม่ถูกต้อง");
        if (h.Tol is < 0 or > 100) throw new ArgumentException("% รับเกิน ต้องอยู่ระหว่าง 0-100");
        var parent = await OwnerIdAsync(h.Owner, ct);
        if (parent is null && body.Id is null) throw new ArgumentException("เลือกเจ้าของสินค้า (Storer) ที่ผู้ขายรายนี้ส่งของให้");
        var skus = (body.Skus ?? new()).Where(x => !string.IsNullOrWhiteSpace(x.Sku)).ToList();
        var codes = skus.Select(x => x.Sku.Trim().ToUpperInvariant()).Distinct().ToList();
        if (codes.Count != skus.Count) throw new ArgumentException("SKU ซ้ำในรายการรหัสสินค้าของผู้ขาย");
        var prod = codes.Count == 0 ? new Dictionary<string, Guid>() :
            (await _db.QueryAsync<(Guid Id, string Code)>(new CommandDefinition("SELECT Id, Code FROM master.Products WHERE Code IN @codes", new { codes }, cancellationToken: ct)))
                .ToDictionary(x => x.Code, x => x.Id, StringComparer.OrdinalIgnoreCase);
        var miss = codes.FirstOrDefault(c => !prod.ContainsKey(c));
        if (miss is not null) throw new ArgumentException($"ไม่พบ SKU {miss}");
        var args = new
        {
            id = body.Id ?? Guid.NewGuid(), code, name = h.Name.Trim(), parent, country = Blank(h.Country)?.ToUpperInvariant() ?? "TH", status = h.Status,
            taxId = Blank(h.TaxId), lead = h.Lead, asn = h.Asn, asnLead = h.Asn ? h.AsnLead : null, tol = h.Tol, over = h.OverRecv, qc = h.Qc,
            aql = h.Qc == "aql" ? Blank(h.Aql) : null, lpn = h.Lpn, label = Blank(h.LabelReq), minShelf = h.MinShelfPct is > 0 ? h.MinShelfPct : null,
            dock = Blank(h.Dock), appt = h.Appt, incoterm = Blank(h.Incoterm), contact = Blank(h.Contact), phone = Blank(h.Phone), email = Blank(h.Email),
            line = Blank(h.Line), zip = Blank(h.Zip), sub = Blank(h.Sub), district = Blank(h.District), province = Blank(h.Province),
            address = Blank(Addr(h.Line, h.Sub, h.District, h.Province, h.Zip)), active = h.Status is "Active" or "Onboarding", user = userId,
        };
        using var scope = Tx();
        if (body.Id is null)
        {
            if (await _db.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM master.Owners WHERE Code = @code", new { code }, cancellationToken: ct)) > 0)
                throw new InvalidOperationException($"รหัส {code} มีอยู่แล้ว");
            await _db.ExecuteAsync(new CommandDefinition(@"
                INSERT INTO master.Owners (Id, Code, Name, LegalName, OwnerType, ContactName, Email, Phone, Address, TaxId, HasPortalAccess, IsActive, CreatedAt, CreatedBy,
                    Status, ParentOwnerId, AddrLine, Zip, SubDistrict, District, Province, Country, RecvTolPct, OverReceive, LpnRequired,
                    LeadDays, AsnRequired, AsnLeadHours, QcMode, Aql, LabelReq, MinShelfPct, DockHint, ApptRequired, Incoterm)
                VALUES (@id, @code, @name, @name, 'Supplier', @contact, @email, @phone, @address, @taxId, 0, @active, SYSUTCDATETIME(), @user,
                    @status, @parent, @line, @zip, @sub, @district, @province, @country, @tol, @over, @lpn,
                    @lead, @asn, @asnLead, @qc, @aql, @label, @minShelf, @dock, @appt, @incoterm);", args, cancellationToken: ct));
        }
        else
        {
            var n = await _db.ExecuteAsync(new CommandDefinition(@"
                UPDATE master.Owners SET Name = @name, ContactName = @contact, Email = @email, Phone = @phone, Address = @address, TaxId = @taxId,
                    IsActive = @active, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user, Status = @status,
                    ParentOwnerId = CASE WHEN OwnerType = 'VMI' THEN ParentOwnerId ELSE ISNULL(@parent, ParentOwnerId) END,
                    AddrLine = @line, Zip = @zip, SubDistrict = @sub, District = @district, Province = @province, Country = @country,
                    RecvTolPct = @tol, OverReceive = @over, LpnRequired = @lpn, LeadDays = @lead, AsnRequired = @asn, AsnLeadHours = @asnLead,
                    QcMode = @qc, Aql = @aql, LabelReq = @label, MinShelfPct = @minShelf, DockHint = @dock, ApptRequired = @appt, Incoterm = @incoterm
                WHERE Id = @id AND OwnerType IN ('Supplier','VMI');", args, cancellationToken: ct));
            if (n == 0) throw new InvalidOperationException("ไม่พบผู้ขาย");
        }
        var old = (await _db.QueryAsync<(Guid Id, Guid ProductId)>(new CommandDefinition("SELECT Id, ProductId FROM master.SupplierProducts WHERE SupplierId = @id",
            new { args.id }, cancellationToken: ct))).ToDictionary(x => x.ProductId, x => x.Id);
        foreach (var x in skus)
        {
            var pid = prod[x.Sku.Trim()];
            var a = new { sid = args.id, pid, sup = Blank(x.SupSku), pack = Blank(x.Uom), moq = x.Moq, lead = x.Lead, bc = Blank(x.Barcode), user = userId,
                xid = old.TryGetValue(pid, out var e) ? e : Guid.NewGuid() };
            await _db.ExecuteAsync(new CommandDefinition(old.ContainsKey(pid) ? @"
                UPDATE master.SupplierProducts SET SupplierSku = @sup, PackText = @pack, Moq = @moq, LeadDays = @lead, Barcode = @bc, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @user
                WHERE Id = @xid AND (ISNULL(SupplierSku,'') <> ISNULL(@sup,'') OR ISNULL(PackText,'') <> ISNULL(@pack,'') OR ISNULL(Moq,-1) <> ISNULL(@moq,-1)
                    OR ISNULL(LeadDays,-1) <> ISNULL(@lead,-1) OR ISNULL(Barcode,'') <> ISNULL(@bc,''));" : @"
                INSERT INTO master.SupplierProducts (Id, SupplierId, ProductId, SupplierSku, PackText, Moq, LeadDays, Barcode, CreatedAt, CreatedBy)
                VALUES (@xid, @sid, @pid, @sup, @pack, @moq, @lead, @bc, SYSUTCDATETIME(), @user);", a, cancellationToken: ct));
        }
        var gone = old.Where(kv => !prod.Values.Contains(kv.Key)).Select(kv => kv.Value).ToList();
        if (gone.Count > 0)
            await _db.ExecuteAsync(new CommandDefinition("DELETE FROM master.SupplierProducts WHERE Id IN @gone", new { gone }, cancellationToken: ct));
        scope.Complete();
        return args.id;
    }
}
