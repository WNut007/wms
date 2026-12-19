using System.Text.Json;

namespace WMS.Web.Services.Printing;

// Shared print form template (vault pattern patterns/shipcode-print-document.md, model from ShipCode Account
// Printing/DocTemplate.cs). Each document type declares its parts; users toggle parts, rename captions, pick
// paper (A4 / A4 landscape / half A4) and density (full = external docs, compact = internal docs).
// Settings JSON: { "paper":"a5l", "density":"compact", "show":{"po":false}, "captions":{"title":"..."}, "note":"..." }
// Resolve: Storer override -> warehouse standard -> defaults. Unknown keys / values are dropped (whitelist).
public sealed record PrintPart(string Key, string Group, string Label, bool On = true, string? Caption = null, bool Toggle = true);

public sealed record PrintDocDef(string Key, string Name, string Kind, string Paper, string Density, IReadOnlyList<PrintPart> Parts)
{
    public PrintPart? Part(string key) => Parts.FirstOrDefault(p => p.Key == key);
    // Documents that mix Storers (load manifest, count sheet by location) only use the warehouse standard.
    public bool PerOwner => Key is not ("manifest" or "count" or "putaway");
}

public sealed class PrintSettings
{
    public string? Paper { get; set; }
    public string? Density { get; set; }
    public Dictionary<string, bool>? Show { get; set; }
    public Dictionary<string, string?>? Captions { get; set; }
    public string? Note { get; set; }
}

// The resolved form a print view renders with.
public sealed class PrintForm
{
    public PrintDocDef Def { get; }
    public string Paper { get; }
    public string Density { get; }
    public string? Note { get; }
    public string Source { get; }   // default | standard | owner
    private readonly Dictionary<string, bool> _show;
    private readonly Dictionary<string, string> _cap;

    internal PrintForm(PrintDocDef def, string paper, string density, Dictionary<string, bool> show, Dictionary<string, string> cap, string? note, string source)
    { Def = def; Paper = paper; Density = density; _show = show; _cap = cap; Note = note; Source = source; }

    public bool Show(string key) => _show.TryGetValue(key, out var v) ? v : Def.Part(key)?.On ?? true;
    public string Cap(string key) => _cap.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : Def.Part(key)?.Caption ?? Def.Part(key)?.Label ?? key;
    public bool Compact => Density == "compact";
    public string PaperClass => Paper switch { "a4l" => "a4l", "a5l" => "a5", "a5p" => "a5p", _ => "" };
    public string PageSize => Paper switch { "a4l" => "A4 landscape", "a5l" => "A5 landscape", "a5p" => "A5 portrait", _ => "A4 portrait" };
    public string PaperLabel => PrintForms.PaperLabel(Paper);
    public PrintSettings ToSettings() => new() { Paper = Paper, Density = Density, Show = new(_show), Captions = _cap.ToDictionary(k => k.Key, k => (string?)k.Value), Note = Note };
}

public static class PrintForms
{
    public static readonly string[] Papers = { "a4", "a4l", "a5l", "a5p" };
    public static readonly string[] Densities = { "full", "compact" };
    public static string PaperLabel(string p) => p switch { "a4l" => "A4 นอน", "a5l" => "½ A4 นอน", "a5p" => "½ A4 ตั้ง", _ => "A4 ตั้ง" };

    private const string Head = "หัวเอกสาร", Ref = "ข้อมูลอ้างอิง", Cols = "คอลัมน์ในตาราง", Foot = "ท้ายเอกสาร", Sign = "ช่องเซ็น";

    public static readonly PrintDocDef Grn = new("grn", "ใบรับสินค้า (GRN)", "external", "a4", "full", new PrintPart[]
    {
        new("title", Head, "ชื่อเอกสาร", Caption: "ใบรับสินค้า", Toggle: false),
        new("subtitle", Head, "ชื่อรอง", Caption: "GOODS RECEIPT NOTE"),
        new("brand", Head, "โลโก้ + ชื่อบริษัท"),
        new("copy", Head, "คำว่า ต้นฉบับ", Caption: "ต้นฉบับ"),
        new("storer", Ref, "ผู้ฝากสินค้า", Caption: "ผู้ฝาก"),
        new("supplier", Ref, "ผู้ส่งสินค้า", Caption: "ผู้ส่ง"),
        new("warehouse", Ref, "คลังที่รับ", Caption: "คลังรับ"),
        new("contact", Ref, "ที่อยู่ / โทร / เลขภาษี", On: true),
        new("po", Ref, "เลขที่ PO", Caption: "PO"),
        new("asn", Ref, "เลขที่ ASN", Caption: "ASN"),
        new("ref", Ref, "เลขอ้างอิงผู้ส่ง", Caption: "อ้างอิง"),
        new("vehicle", Ref, "ทะเบียนรถ", Caption: "ทะเบียนรถ"),
        new("mode", Ref, "ประเภทการรับ", Caption: "ประเภท"),
        new("loc", Cols, "โลเคชัน", Caption: "โลเคชัน"),
        new("lot", Cols, "Lot", Caption: "Lot"),
        new("exp", Cols, "วันหมดอายุ", Caption: "หมดอายุ"),
        new("pallet", Cols, "พาเลท", On: false, Caption: "พาเลท"),
        new("ordered", Cols, "จำนวนสั่ง / ส่วนต่าง", Caption: "สั่ง"),
        new("summary", Foot, "สรุปจำนวน", Caption: "สรุป"),
        new("notes", Foot, "หมายเหตุ", Caption: "หมายเหตุ"),
        new("qr", Foot, "QR เปิดเอกสาร"),
        new("sReceiver", Sign, "ผู้รับสินค้า", Caption: "ผู้รับสินค้า"),
        new("sChecker", Sign, "ผู้ตรวจนับ", Caption: "ผู้ตรวจนับ"),
        new("sDriver", Sign, "ผู้ส่ง / คนขับ", Caption: "ผู้ส่ง / คนขับ"),
        new("sApprover", Sign, "ผู้อนุมัติ", On: false, Caption: "ผู้อนุมัติ"),
        new("stamp", Sign, "ช่องตราประทับ"),
        new("pageFoot", Foot, "ท้ายกระดาษ (พิมพ์โดย / หน้า)"),
    });

    public static readonly PrintDocDef Pick = new("pick", "ใบหยิบสินค้า", "internal", "a5l", "compact", new PrintPart[]
    {
        new("title", Head, "ชื่อเอกสาร", Caption: "ใบหยิบสินค้า", Toggle: false),
        new("subtitle", Head, "ชื่อรอง", Caption: "PICK LIST"),
        new("brand", Head, "โลโก้", On: false),
        new("qr", Head, "QR / บาร์โค้ดงาน"),
        new("wh", Ref, "คลัง", Caption: "คลัง"),
        new("picker", Ref, "คนหยิบ", Caption: "คนหยิบ"),
        new("method", Ref, "วิธีหยิบ", Caption: "วิธี"),
        new("strategy", Ref, "กลยุทธ์หยิบ", On: false, Caption: "กลยุทธ์"),
        new("orders", Ref, "จำนวนออเดอร์ / จุดหยิบ", Caption: "ออเดอร์"),
        new("customer", Ref, "ผู้รับ / ขนส่ง (ใบต่อออเดอร์)", Caption: "ผู้รับ"),
        new("created", Ref, "วันที่สร้าง", Caption: "สร้าง"),
        new("zone", Cols, "โซน", Caption: "โซน"),
        new("lot", Cols, "Lot / หมดอายุ", Caption: "Lot"),
        new("tote", Cols, "ลงตะกร้า (งานรวม)", Caption: "ลงตะกร้า"),
        new("picked", Cols, "ช่องเขียนจำนวนที่หยิบได้", Caption: "หยิบได้"),
        new("check", Cols, "ช่องติ๊ก", Caption: "✓"),
        new("total", Foot, "รวมจำนวน", Caption: "รวม"),
        new("note", Foot, "ข้อความท้ายใบ", On: false),
        new("sPicker", Sign, "ผู้หยิบ", Caption: "ผู้หยิบ"),
        new("sChecker", Sign, "ผู้ตรวจ", Caption: "ผู้ตรวจ"),
        new("sTime", Sign, "เวลาเสร็จ", Caption: "เวลาเสร็จ"),
        new("pageFoot", Foot, "ท้ายกระดาษ (พิมพ์เมื่อ / หน้า)"),
    });

    public static readonly PrintDocDef Manifest = new("manifest", "ใบส่งมอบให้ขนส่ง", "external", "a4", "full", new PrintPart[]
    {
        new("title", Head, "ชื่อเอกสาร", Caption: "ใบส่งมอบสินค้าให้ขนส่ง", Toggle: false),
        new("subtitle", Head, "ชื่อรอง", Caption: "SHIPPING MANIFEST"),
        new("brand", Head, "โลโก้ + ชื่อบริษัท"),
        new("copy", Head, "คำว่า ต้นฉบับ / สำเนา", Caption: "ต้นฉบับ"),
        new("carrier", Ref, "ขนส่ง", Caption: "ขนส่ง"),
        new("driver", Ref, "คนขับ / โทร", Caption: "คนขับ"),
        new("warehouse", Ref, "คลังที่ส่ง", Caption: "คลัง"),
        new("contact", Ref, "ที่อยู่คลัง"),
        new("dock", Ref, "ช่องโหลด", Caption: "ช่องโหลด"),
        new("plate", Ref, "ทะเบียนรถ", Caption: "ทะเบียนรถ"),
        new("seal", Ref, "เลขซีล", Caption: "ซีล"),
        new("cutoff", Ref, "เวลา Cut-off", Caption: "Cut-off"),
        new("tracking", Cols, "เลขพัสดุ", Caption: "เลขพัสดุ"),
        new("customer", Cols, "ผู้รับ / จังหวัด", Caption: "ผู้รับ"),
        new("cartons", Cols, "เลขกล่อง", Caption: "กล่อง"),
        new("weight", Cols, "น้ำหนัก", Caption: "กก."),
        new("cod", Cols, "ยอด COD", Caption: "COD"),
        new("check", Cols, "ช่องติ๊ก", Caption: "✓"),
        new("summary", Foot, "สรุปจำนวน", Caption: "สรุป"),
        new("terms", Foot, "ข้อความรับรองของคนขับ", Caption: "เงื่อนไข"),
        new("qr", Foot, "QR เปิดเอกสาร"),
        new("sDispatcher", Sign, "ผู้จ่ายของ (คลัง)", Caption: "ผู้จ่ายของ (คลัง)"),
        new("sChecker", Sign, "ผู้ตรวจ", Caption: "ผู้ตรวจ"),
        new("sDriver", Sign, "คนขับ / ผู้รับของ", Caption: "คนขับ / ผู้รับของ"),
        new("stamp", Sign, "ช่องตราประทับ", On: false),
        new("pageFoot", Foot, "ท้ายกระดาษ (พิมพ์โดย / หน้า)"),
    });

    public const string ManifestTerms = "คนขับตรวจนับจำนวนกล่องตามใบนี้ครบถ้วน สภาพกล่องปกติ ก่อนเซ็นรับ · พิมพ์ 2 ชุด: คลังเก็บ 1 คนขับเก็บ 1";

    public static readonly PrintDocDef PackList = new("packlist", "ใบรายการสินค้าในกล่อง", "internal", "a5p", "compact", new PrintPart[]
    {
        new("title", Head, "ชื่อเอกสาร", Caption: "ใบรายการสินค้าในกล่อง", Toggle: false),
        new("subtitle", Head, "ชื่อรอง", Caption: "PACKING LIST"),
        new("brand", Head, "โลโก้", On: false),
        new("barcode", Head, "บาร์โค้ดเลขกล่อง"),
        new("owner", Ref, "เจ้าของสินค้า", Caption: "เจ้าของ"),
        new("order", Ref, "เลขออเดอร์ / ช่องทาง", Caption: "ออเดอร์"),
        new("recipient", Ref, "ผู้รับ / จังหวัด", Caption: "ผู้รับ"),
        new("box", Ref, "ขนาดกล่อง / น้ำหนัก", Caption: "กล่อง"),
        new("packer", Ref, "ผู้แพ็ก / เวลาปิดกล่อง", Caption: "แพ็กโดย"),
        new("code", Cols, "รหัสสินค้า", Caption: "SKU"),
        new("serial", Cols, "Serial", Caption: "SN"),
        new("total", Foot, "รวมจำนวน", Caption: "รวมในกล่องนี้"),
        new("note", Foot, "ข้อความท้ายใบ", On: false),
        new("sPacker", Sign, "ผู้แพ็ก", Caption: "ผู้แพ็ก"),
        new("sChecker", Sign, "ผู้ตรวจ", Caption: "ผู้ตรวจ"),
        new("pageFoot", Foot, "ท้ายกระดาษ (พิมพ์เมื่อ)"),
    });

    public static readonly PrintDocDef Count = new("count", "ใบนับสต็อก", "internal", "a4", "compact", new PrintPart[]
    {
        new("title", Head, "ชื่อเอกสาร", Caption: "ใบนับสต็อก", Toggle: false),
        new("subtitle", Head, "ชื่อรอง", Caption: "COUNT SHEET"),
        new("brand", Head, "โลโก้", On: false),
        new("qr", Head, "QR รอบนับ"),
        new("wh", Ref, "คลัง", Caption: "คลัง"),
        new("type", Ref, "ประเภท / ขอบเขต", Caption: "ขอบเขต"),
        new("round", Ref, "รอบที่", Caption: "รอบ"),
        new("due", Ref, "กำหนดเสร็จ", Caption: "กำหนด"),
        new("counter", Ref, "ช่องเขียนชื่อคนนับ", Caption: "คนนับ"),
        new("owner", Cols, "ผู้ฝาก", On: false, Caption: "ผู้ฝาก"),
        new("lot", Cols, "Lot", Caption: "Lot"),
        new("lpn", Cols, "พาเลท / LPN", On: false, Caption: "LPN"),
        new("sys", Cols, "ยอดในระบบ (ไม่แสดงเมื่อนับแบบไม่เห็นยอด)", Caption: "ในระบบ"),
        new("counted", Cols, "ช่องเขียนยอดนับ", Caption: "นับได้"),
        new("noteCol", Cols, "ช่องหมายเหตุ", Caption: "หมายเหตุ"),
        new("total", Foot, "จำนวนรายการ", Caption: "รวม"),
        new("note", Foot, "ข้อความท้ายใบ", On: false),
        new("sCounter", Sign, "ผู้นับ", Caption: "ผู้นับ"),
        new("sChecker", Sign, "ผู้ตรวจ", Caption: "ผู้ตรวจ"),
        new("sTime", Sign, "เวลาเสร็จ", Caption: "เวลาเสร็จ"),
        new("pageFoot", Foot, "ท้ายกระดาษ (พิมพ์เมื่อ)"),
    });

    // Putaway list: the desk queue (wait / late tab + search) on paper, suggested bin + a box to write the bin actually used.
    public static readonly PrintDocDef Putaway = new("putaway", "ใบจัดเก็บสินค้า", "internal", "a4", "compact", new PrintPart[]
    {
        new("title", Head, "ชื่อเอกสาร", Caption: "ใบจัดเก็บสินค้า", Toggle: false),
        new("subtitle", Head, "ชื่อรอง", Caption: "PUTAWAY LIST"),
        new("brand", Head, "โลโก้", On: false),
        new("qr", Head, "QR เปิดหน้าจัดเก็บ"),
        new("wh", Ref, "คลัง", Caption: "คลัง"),
        new("filter", Ref, "รายการที่พิมพ์ (แท็บ / คำค้น)", Caption: "รายการ"),
        new("putter", Ref, "ช่องเขียนชื่อคนเก็บ", Caption: "คนเก็บ"),
        new("gr", Cols, "เลขใบรับ", Caption: "ใบรับ"),
        new("owner", Cols, "ผู้ฝาก", On: false, Caption: "ผู้ฝาก"),
        new("lpn", Cols, "พาเลท / LPN", Caption: "LPN"),
        new("lot", Cols, "Lot / หมดอายุ", Caption: "Lot"),
        new("age", Cols, "รอมานาน", On: false, Caption: "รอมา"),
        new("suggest", Cols, "ช่องแนะนำ", Caption: "ช่องแนะนำ"),
        new("actual", Cols, "ช่องเขียนช่องที่เก็บจริง", Caption: "เก็บจริง"),
        new("check", Cols, "ช่องติ๊ก", Caption: "✓"),
        new("total", Foot, "จำนวนรายการ", Caption: "รวม"),
        new("note", Foot, "ข้อความท้ายใบ", On: false),
        new("sPutter", Sign, "ผู้จัดเก็บ", Caption: "ผู้จัดเก็บ"),
        new("sChecker", Sign, "ผู้ตรวจ", Caption: "ผู้ตรวจ"),
        new("pageFoot", Foot, "ท้ายกระดาษ (พิมพ์เมื่อ)"),
    });

    public static readonly PrintDocDef Adjust = new("adjust", "ใบปรับยอดสต็อก", "internal", "a4", "compact", new PrintPart[]
    {
        new("title", Head, "ชื่อเอกสาร", Caption: "ใบปรับยอดสต็อก", Toggle: false),
        new("subtitle", Head, "ชื่อรอง", Caption: "STOCK ADJUSTMENT"),
        new("brand", Head, "โลโก้", On: false),
        new("qr", Head, "QR เปิดเอกสาร"),
        new("owner", Ref, "ผู้ฝาก", Caption: "ผู้ฝาก"),
        new("reason", Ref, "เหตุผล", Caption: "เหตุผล"),
        new("ref", Ref, "เอกสารอ้างอิง", Caption: "อ้างอิง"),
        new("by", Ref, "ผู้ขอ / ผู้อนุมัติ", Caption: "ผู้ขอ"),
        new("lot", Cols, "Lot / หมดอายุ", Caption: "Lot"),
        new("lpn", Cols, "พาเลท / LPN", On: false, Caption: "LPN"),
        new("sys", Cols, "ยอดก่อนปรับ / หลังปรับ", Caption: "ก่อน → หลัง"),
        new("value", Cols, "มูลค่า", Caption: "มูลค่า"),
        new("lineNote", Cols, "หมายเหตุรายการ", Caption: "หมายเหตุ"),
        new("total", Foot, "สรุปเพิ่ม / ลด / มูลค่า", Caption: "รวม"),
        new("note", Foot, "หมายเหตุใบ", Caption: "หมายเหตุ"),
        new("sRequester", Sign, "ผู้ขอ", Caption: "ผู้ขอ"),
        new("sApprover", Sign, "ผู้อนุมัติ", Caption: "ผู้อนุมัติ"),
        new("sStock", Sign, "ผู้ปรับสต็อก", On: false, Caption: "ผู้ปรับสต็อก"),
        new("pageFoot", Foot, "ท้ายกระดาษ (พิมพ์โดย)"),
    });

    public static readonly IReadOnlyList<PrintDocDef> All = new[] { Grn, Manifest, Pick, PackList, Putaway, Count, Adjust };
    public static PrintDocDef? Find(string? key) => All.FirstOrDefault(d => d.Key == key);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static PrintSettings? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<PrintSettings>(json, Json); } catch (JsonException) { return null; }
    }

    // Layers applied in order (later wins). Whitelists keys against the document definition.
    public static PrintForm Resolve(PrintDocDef def, string? standardJson, string? ownerJson, PrintSettings? live = null)
    {
        string paper = def.Paper, density = def.Density; string? note = null; var source = "default";
        var show = new Dictionary<string, bool>();
        var cap = new Dictionary<string, string>();
        void Apply(PrintSettings? s, string src)
        {
            if (s is null) return;
            source = src;
            if (s.Paper is { } p && Papers.Contains(p)) paper = p;
            if (s.Density is { } d && Densities.Contains(d)) density = d;
            foreach (var kv in s.Show ?? new())
                if (def.Part(kv.Key) is { Toggle: true }) show[kv.Key] = kv.Value;
            foreach (var kv in s.Captions ?? new())
            {
                if (def.Part(kv.Key) is null) continue;
                var v = (kv.Value ?? "").Trim();
                if (v.Length == 0) cap.Remove(kv.Key); else cap[kv.Key] = v.Length > 60 ? v[..60] : v;
            }
            if (s.Note is not null) note = s.Note.Trim() is { Length: > 0 } n ? (n.Length > 300 ? n[..300] : n) : null;
        }
        Apply(Parse(standardJson), "standard");
        Apply(Parse(ownerJson), "owner");
        Apply(live, source);
        return new PrintForm(def, paper, density, show, cap, note, source);
    }

    // Clean JSON to store: only values that differ from the definition defaults.
    public static string ToJson(PrintDocDef def, PrintSettings s)
    {
        var f = Resolve(def, null, null, s);
        var outp = new PrintSettings
        {
            Paper = f.Paper, Density = f.Density, Note = f.Note,
            Show = def.Parts.Where(p => p.Toggle && f.Show(p.Key) != p.On).ToDictionary(p => p.Key, p => f.Show(p.Key)),
            Captions = def.Parts.Where(p => f.Cap(p.Key) != (p.Caption ?? p.Label)).ToDictionary(p => p.Key, p => (string?)f.Cap(p.Key)),
        };
        return JsonSerializer.Serialize(outp, Json);
    }
}
