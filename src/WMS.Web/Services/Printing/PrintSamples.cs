using WMS.DAL.Repositories.Inbound.Docs;
using WMS.DAL.Repositories.Outbound.PackStation;
using WMS.DAL.Repositories.Printing;
using WMS.Web.Controllers;

namespace WMS.Web.Services.Printing;

// Sample documents for the print form preview (no real data needed to design a form).
public static class PrintSamples
{
    public static PrintParty Storer() => new()
    {
        Code = "SAMPLE", Name = "บริษัท ตัวอย่าง ฟู้ดส์ จำกัด", TaxId = "0105559876543", Branch = "สำนักงานใหญ่",
        Address = "88/12 ถ.บางนา-ตราด ต.บางพลีใหญ่ อ.บางพลี จ.สมุทรปราการ 10540", Phone = "02-118-4400", Email = "wh@sample.co.th",
    };

    public static PrintParty Supplier() => new()
    {
        Code = "SUP-001", Name = "บริษัท ไทยแพ็ค อินดัสทรี จำกัด", TaxId = "0115547001122",
        Address = "99 หมู่ 4 นิคมอุตสาหกรรมบางปู ต.แพรกษา อ.เมือง จ.สมุทรปราการ 10280", Phone = "02-709-3300", Email = "sales@thaipack.co.th",
    };

    public static ReceiptEdit Receipt()
    {
        var d = new ReceiptEdit
        {
            ReceivingNumber = "GR-2612-0042", Status = "Posted", Mode = "PO", PoNumber = "PO-2612-0031", AsnNumber = "ASN-2612-0017",
            ExternalRef = "INV-889120", VehicleRef = "70-1234 กทม.", ReceivedAt = DateTime.UtcNow, SupplierName = "บริษัท ไทยแพ็ค อินดัสทรี จำกัด",
            Notes = "ถุงขาด 12 ถุง ส่งคืนกับรถ",
        };
        (string Code, string Name, string Uom, decimal Ord, decimal Rec, string Loc, string? Lot, int? ExpDays, string? Pal)[] rows =
        {
            ("SMP-001", "ข้าวหอมมะลิ 5 กก.", "ถุง", 400, 388, "A-01-02-01", "L2612A", 365, "P-0091"),
            ("SMP-002", "น้ำปลาแท้ 700 มล.", "ขวด", 480, 492, "A-01-03-02", "L2611C", 540, "P-0092"),
            ("SMP-003", "ซอสหอยนางรม 300 มล.", "ขวด", 360, 360, "A-02-01-01", "L2612B", 300, "P-0093"),
            ("SMP-004", "น้ำมันพืช 1 ลิตร", "ขวด", 240, 240, "B-01-01-01", null, null, "P-0094"),
            ("SMP-005", "แป้งสาลีอเนกประสงค์ 1 กก.", "ถุง", 240, 240, "B-01-02-03", "L2612D", 180, "P-0095"),
        };
        var n = 0;
        foreach (var r in rows)
            d.Lines.Add(new ReceiptLine
            {
                LineNumber = ++n, ProductCode = r.Code, ProductName = r.Name, BaseUomCode = r.Uom, Ordered = r.Ord, ReceivedQuantity = r.Rec,
                LocationCode = r.Loc, LotNumber = r.Lot, ExpiryDate = r.ExpDays is null ? null : DateTime.Today.AddDays(r.ExpDays.Value), PalletNumber = r.Pal,
            });
        return d;
    }

    public static PickSheet Pick(string? wh)
    {
        var orders = new List<PickSheetOrder>
        {
            new("T01", "SO-2612-0101", "Shopee", "คุณสมหญิง ใจดี", "Flash", DateTime.UtcNow.AddHours(5)),
            new("T02", "SO-2612-0102", "Lazada", "คุณวิชัย มีสุข", "Kerry", DateTime.UtcNow.AddHours(6)),
        };
        (int Seq, string Loc, string Zone, string Code, string Name, string Unit, string? Lot, int? Exp, string Tote, string So, decimal Qty)[] l =
        {
            (1, "A-01-02-01", "A", "SMP-001", "ข้าวหอมมะลิ 5 กก.", "ถุง", "L2612A", 365, "T01", "SO-2612-0101", 2),
            (2, "A-01-03-02", "A", "SMP-002", "น้ำปลาแท้ 700 มล.", "ขวด", null, null, "T01", "SO-2612-0101", 3),
            (2, "A-01-03-02", "A", "SMP-002", "น้ำปลาแท้ 700 มล.", "ขวด", null, null, "T02", "SO-2612-0102", 1),
            (3, "A-02-01-01", "A", "SMP-003", "ซอสหอยนางรม 300 มล.", "ขวด", "L2612B", 300, "T02", "SO-2612-0102", 4),
            (4, "B-01-01-01", "B", "SMP-004", "น้ำมันพืช 1 ลิตร", "ขวด", null, null, "T01", "SO-2612-0101", 6),
            (5, "B-01-02-03", "B", "SMP-005", "แป้งสาลีอเนกประสงค์ 1 กก.", "ถุง", "L2612D", 180, "T02", "SO-2612-0102", 2),
        };
        var lines = l.Select(x => new PickSheetLine(x.Seq, x.Loc, x.Zone, x.Code, x.Name, x.Unit, x.Lot, x.Exp is null ? null : DateTime.Today.AddDays(x.Exp.Value), x.Tote, x.So, x.Qty)).ToList();
        var merged = lines.GroupBy(x => (x.Seq, x.Loc, x.Code)).Select(g => new PickSheetMerged(g.Key.Seq, g.Key.Loc, g.First().Zone, g.Key.Code, g.First().Name,
            g.First().Unit, g.First().Lot, g.First().Exp, g.Sum(x => x.Qty), string.Join("  ", g.Select(x => x.Tote + " ×" + x.Qty.ToString("0.##"))))).ToList();
        return new PickSheet("PW-2612-0007", "batch", false, "รวมงาน (Batch)", "STD-BATCH · หยิบรวมมาตรฐาน", "สมชาย", DateTime.UtcNow.AddMinutes(-20),
            orders, merged, lines, wh ?? "WH-DM01");
    }

    public static LoadManifest Manifest(string? wh)
    {
        (string Ctn, string So, string Trk, string Cust, string Prov, decimal Kg, decimal Cod, bool Loaded)[] l =
        {
            ("CT-2612-0301", "SO-2612-0101", "TH0123456789A", "คุณสมหญิง ใจดี", "กรุงเทพฯ", 2.40m, 0, true),
            ("CT-2612-0302", "SO-2612-0102", "TH0123456790B", "คุณวิชัย มีสุข", "นนทบุรี", 1.15m, 590, true),
            ("CT-2612-0303", "SO-2612-0103", "TH0123456791C", "บจก. ร้านดีดี", "ชลบุรี", 6.80m, 0, true),
            ("CT-2612-0304", "SO-2612-0103", "TH0123456791C", "บจก. ร้านดีดี", "ชลบุรี", 5.20m, 0, true),
            ("CT-2612-0305", "SO-2612-0104", "TH0123456792D", "คุณนภา แสงทอง", "เชียงใหม่", 0.85m, 1290, false),
        };
        return new LoadManifest("LD-2612-0007", wh ?? "WH-DM01", "D2", "Flash Express · สายเหนือ", "3ฒก-4521 กทม.", "สมพงษ์ รักดี", "081-234-5678", "SL-77812",
            DateTime.UtcNow.AddHours(1), DateTime.UtcNow, l.Select(x => new LoadManifestLine(x.Ctn, x.So, x.Trk, x.Cust, x.Prov, x.Kg, x.Cod, x.Loaded)).ToList());
    }

    public static (CartonRow Carton, PackOrderHeader Order, IReadOnlyList<CartonItemRow> Items) PackList()
    {
        var c = new CartonRow { CartonNumber = "CT-2612-0302", Seq = 1, BoxCode = "BOX-M", BoxName = "กล่อง M", WeightKg = 1.15m, ClosedByName = "สมศรี", ClosedAt = DateTime.UtcNow };
        var o = new PackOrderHeader { SoNumber = "SO-2612-0102", ExternalOrderNumber = "2612180045XYZ", ChannelName = "Lazada", OwnerCode = "SAMPLE",
            OwnerName = "บริษัท ตัวอย่าง ฟู้ดส์ จำกัด", RecipientName = "คุณวิชัย มีสุข", Province = "นนทบุรี" };
        var items = new List<CartonItemRow>
        {
            new() { ProductCode = "SMP-002", ProductName = "น้ำปลาแท้ 700 มล.", UomCode = "ขวด", Quantity = 1 },
            new() { ProductCode = "SMP-003", ProductName = "ซอสหอยนางรม 300 มล.", UomCode = "ขวด", Quantity = 4 },
            new() { ProductCode = "SMP-009", ProductName = "หม้อหุงข้าว 1.8 ลิตร", UomCode = "เครื่อง", Quantity = 1, Serials = "RC18-2612-00451" },
        };
        return (c, o, items);
    }

    public static (WMS.DAL.Repositories.Counts.CountHead, List<WMS.DAL.Repositories.Counts.CountLineView>) Count()
    {
        var h = new WMS.DAL.Repositories.Counts.CountHead { No = "CC-2612-0009", Status = "Counting", Type = "loc", Scope = "โซน A", Blind = true, Round = 1, Due = DateTime.Today.AddDays(1) };
        (string Loc, string Sku, string Name, string Uom, string? Lot, decimal Sys)[] r =
        {
            ("A-01-01-01", "SMP-001", "ข้าวหอมมะลิ 5 กก.", "ถุง", "L2612A", 120), ("A-01-01-02", "SMP-002", "น้ำปลาแท้ 700 มล.", "ขวด", null, 96),
            ("A-01-02-01", "SMP-003", "ซอสหอยนางรม 300 มล.", "ขวด", "L2612B", 60), ("A-01-02-02", "SMP-004", "น้ำมันพืช 1 ลิตร", "ขวด", null, 48),
            ("A-02-01-01", "SMP-005", "แป้งสาลีอเนกประสงค์ 1 กก.", "ถุง", "L2612D", 36),
        };
        var n = 0;
        return (h, r.Select(x => new WMS.DAL.Repositories.Counts.CountLineView { LineNo = ++n, Loc = x.Loc, Sku = x.Sku, Name = x.Name, Uom = x.Uom, Lot = x.Lot, Sys = x.Sys, Status = "Pending", Owner = "SAMPLE" }).ToList());
    }

    public static (WMS.DAL.Repositories.Inventory.AdjustDocs.AdjHead, List<WMS.DAL.Repositories.Inventory.AdjustDocs.AdjLineView>) Adjust()
    {
        var h = new WMS.DAL.Repositories.Inventory.AdjustDocs.AdjHead { No = "ADJ-2612-0004", Status = "Pending", Reason = "Damaged", Owner = "SAMPLE", OwnerName = "บริษัท ตัวอย่าง ฟู้ดส์ จำกัด",
            RefDoc = "CC-2612-0009", Notes = "ถุงขาดจากการขนย้าย", At = DateTime.UtcNow, By = "สมชาย", TotalValue = 1240 };
        var l = new List<WMS.DAL.Repositories.Inventory.AdjustDocs.AdjLineView>
        {
            new() { LineNo = 1, Loc = "A-01-01-01", Sku = "SMP-001", Name = "ข้าวหอมมะลิ 5 กก.", Uom = "ถุง", Lot = "L2612A", Exp = DateTime.Today.AddDays(300), SystemQty = 120, Delta = -6, Cost = 165, Notes = "ถุงขาด" },
            new() { LineNo = 2, Loc = "A-01-02-01", Sku = "SMP-003", Name = "ซอสหอยนางรม 300 มล.", Uom = "ขวด", Lot = "L2612B", SystemQty = 60, Delta = -2, Cost = 125, Notes = "ขวดแตก" },
        };
        return (h, l);
    }

    public static List<PutawayPrintRow> Putaway() => new()
    {
        new("LPN-2612-0041", "GR-2612-0012", "SMP-001", "ข้าวหอมมะลิ 5 กก.", 1, "SAMPLE", "L2612A", DateTime.Today.AddDays(300), 40, "ถุง", "RCV-01", "A-01-02-01", 95, false),
        new("LPN-2612-0042", "GR-2612-0012", "SMP-003", "ซอสหอยนางรม 300 มล.", 1, "SAMPLE", "L2612B", DateTime.Today.AddDays(200), 120, "ขวด", "RCV-01", "A-02-01-03", 95, false),
        new("LPN-2612-0043", "GR-2612-0012", "SMP-005", "น้ำปลาแท้ 700 มล.", 2, "SAMPLE", null, null, 60, "ขวด", "RCV-02", null, 320, true),
        new(null, "GR-2612-0010", "SMP-008", "เส้นหมี่อบแห้ง 200 ก.", 1, "SAMPLE", "L2611C", DateTime.Today.AddDays(150), 24, "ห่อ", "RCV-03", "B-01-01-02", 410, true),
        new(null, "GR-2612-0013", "SMP-010", "น้ำมันพืช 1 ลิตร", 1, "SAMPLE", null, null, 12, "ขวด", "STG-01", "B-03-02-01", 30, false),
    };

    // ---- OMS financial docs (preview on the settings page) ----
    private static readonly WMS.DAL.Repositories.Oms.IssuerProfileRow SampleIssuer = new("บริษัท ชิปโค้ด โลจิสติกส์ จำกัด", "0105566012345", "00000",
        "99/9 หมู่ 5 ถ.บางนา-ตราด กม.18 ต.บางโฉลง อ.บางพลี จ.สมุทรปราการ 10540", "02-123-4567", "billing@shipcode.co.th",
        "ธนาคารกสิกรไทย สาขาบางนา\nชื่อบัญชี บริษัท ชิปโค้ด โลจิสติกส์ จำกัด\nเลขที่บัญชี xxx-x-xxxxx-x", 1);

    private static WMS.DAL.Repositories.Oms.InvoiceDetail SampleInvoice()
    {
        var d = DateTime.Today;
        var inv = new WMS.DAL.Repositories.Oms.InvoiceRow(Guid.NewGuid(), "INV-2612-0007", Guid.Empty, Guid.Empty, d, d.AddDays(30),
            18450m, 7, 1291.50m, 3, 553.50m, 19741.50m, 19188m, "Issued", "BR-2611-01", new DateTime(d.Year, d.Month, 1).AddMonths(-1), new DateTime(d.Year, d.Month, 1).AddDays(-1),
            "SAMPLE", "Sample Foods", "บริษัท ตัวอย่าง ฟู้ดส์ จำกัด", "0105560099887", "88 ถ.พระราม 9 แขวงห้วยขวาง เขตห้วยขวาง กรุงเทพฯ 10310");
        var l = new List<WMS.DAL.Repositories.Oms.InvoiceLineRow>
        {
            new(1, "Storage", "ค่าเช่าพื้นที่จัดเก็บ (พาเลท-วัน)", 620, 15, 9300),
            new(2, "Pick", "ค่าหยิบสินค้า (ชิ้น)", 3200, 1.5m, 4800),
            new(3, "Pack", "ค่าแพ็กสินค้า (ออเดอร์)", 1150, 3, 3450),
            new(4, "Receive", "ค่ารับสินค้าเข้า (พาเลท)", 30, 30, 900),
        };
        return new(inv, l);
    }

    public static MoneyDoc Invoice() => OmsPrintMap.Invoice(SampleInvoice(), SampleIssuer, "https://wms.shipcode.app/sample");

    public static MoneyDoc CreditNote()
    {
        var inv = SampleInvoice();
        var cn = new WMS.DAL.Repositories.Oms.BillingCreditNoteRow(Guid.NewGuid(), "CN-2612-0002", inv.Invoice.Id, inv.Invoice.InvoiceNumber, DateTime.Today, 3,
            "คิดค่าแพ็กซ้ำ 120 ออเดอร์", 360, 25.20m, 10.80m, "Issued", null, DateTime.UtcNow);
        return OmsPrintMap.CreditNote(cn, inv, 0, SampleIssuer, "https://wms.shipcode.app/sample");
    }

    public static MoneyDoc TaxDoc()
    {
        var d = new WMS.DAL.Repositories.Oms.BuyerDocumentFull(Guid.NewGuid(), Guid.Empty, Guid.Empty, "FullTaxInvoice", "TX-2612-00045", DateTime.Today,
            1158.88m, 81.12m, 1240m, 7, 40, 0, "Issued", null, null, null,
            "บริษัท ตัวอย่าง ฟู้ดส์ จำกัด", "0105560099887", "00000", "88 ถ.พระราม 9 แขวงห้วยขวาง เขตห้วยขวาง กรุงเทพฯ 10310",
            "SB-2041", DateTime.Today, "สมหญิง ใจดี", "12/3 ถ.สุขุมวิท 50 กรุงเทพฯ 10260",
            "Company", "บริษัท ร้านดีมีสุข จำกัด", "4421", null, "00001", "45 ถ.ลาดพร้าว แขวงจอมพล เขตจตุจักร กรุงเทพฯ 10900", null, null, null);
        var l = new List<WMS.DAL.Repositories.Oms.BuyerDocumentLineRow>
        {
            new(1, "SMP-001", "ข้าวหอมมะลิ 5 กก.", 4, 165, 0, 660),
            new(2, "SMP-003", "ซอสหอยนางรม 300 มล.", 6, 45, 20, 250),
            new(3, "SMP-005", "น้ำปลาแท้ 700 มล.", 6, 50, 10, 290),
        };
        return OmsPrintMap.TaxDoc(d, l, "0105561234421", null, null, null);
    }

    public static MoneyDoc CodPayout()
    {
        var p = new WMS.DAL.Repositories.Oms.CodPayoutRow { PayoutNumber = "CODP-2612-0003", PeriodFrom = DateTime.Today.AddDays(-7), PeriodTo = DateTime.Today.AddDays(-1),
            ItemCount = 4, GrossCod = 3870, Deductions = 77.40m, DeductionNote = "ค่าธรรมเนียม COD 2%", NetAmount = 3792.60m, Status = "Approved", CreatedAt = DateTime.UtcNow };
        var l = new List<WMS.DAL.Repositories.Oms.CodPayoutLine>
        {
            new() { OrderNumber = "SB-2031", RecipientName = "สมชาย ใจดี", TrackingNumber = "TH0123456789", CarrierName = "Flash", RemittedAt = DateTime.Today.AddDays(-5), Amount = 890 },
            new() { OrderNumber = "SB-2033", RecipientName = "วิภา สุขใจ", TrackingNumber = "TH0123456790", CarrierName = "Flash", RemittedAt = DateTime.Today.AddDays(-5), Amount = 1250 },
            new() { OrderNumber = "SB-2036", RecipientName = "อนันต์ พรมดี", TrackingNumber = "KER88812345", CarrierName = "Kerry", RemittedAt = DateTime.Today.AddDays(-3), Amount = 540 },
            new() { OrderNumber = "SB-2040", RecipientName = "มาลี ศรีสุข", TrackingNumber = "KER88812399", CarrierName = "Kerry", RemittedAt = DateTime.Today.AddDays(-2), Amount = 1190 },
        };
        return OmsPrintMap.CodPayout(p, l, null, "บริษัท ตัวอย่าง ฟู้ดส์ จำกัด", "SAMPLE", SampleIssuer, null);
    }
}
