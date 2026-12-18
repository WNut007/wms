// Storer / Consignee / Supplier master screens (MasterPartiesController, migration 080).
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var n = function (v) { return v == null || v === '' ? '—' : Number(v).toLocaleString('en-US', { maximumFractionDigits: 2 }); };
    var dt = function (d) { if (!d) return '—'; var x = new Date(d); return ('0' + x.getDate()).slice(-2) + '/' + ('0' + (x.getMonth() + 1)).slice(-2) + '/' + String(x.getFullYear()).slice(-2); };
    var OWNERS = window.WMS_OWNERS || [];
    var ST = { Active: ['ใช้งาน', 'ok'], Onboarding: ['กำลังเริ่มใช้', 'info'], Suspended: ['ระงับ', 'error'], Inactive: ['ไม่ใช้งาน', 'mute'], Draft: ['ร่าง', 'warn'] };

    // ---- payload coercion: inputs give strings, the server wants numbers / bools / null dates
    var toNum = function (v) { if (v === '' || v == null) return null; var x = Number(String(v).replace(/,/g, '')); return isNaN(x) ? null : x; };
    var toBool = function (v) { return v === true || v === 'true' || v === 1 || v === '1'; };
    var toDate = function (v) { return v ? String(v).slice(0, 10) : null; };
    var coerce = function (o, spec) {
        var r = Object.assign({}, o);
        (spec.num || []).forEach(function (k) { r[k] = toNum(r[k]); });
        (spec.int0 || []).forEach(function (k) { r[k] = toNum(r[k]) || 0; });
        (spec.bool || []).forEach(function (k) { r[k] = toBool(r[k]); });
        (spec.date || []).forEach(function (k) { r[k] = toDate(r[k]); });
        return r;
    };

    Object.assign(P.histField || {}, {
        OwnerType: 'ประเภท', LegalName: 'ชื่อนิติบุคคล', ContactName: 'ผู้ติดต่อ', Phone: 'โทร', Address: 'ที่อยู่', TaxId: 'เลขผู้เสียภาษี',
        HasPortalAccess: 'เข้าพอร์ทัล', Branch: 'สาขา', Business: 'ธุรกิจ', ContractStart: 'เริ่มใช้บริการ', ContractEnd: 'สัญญาถึง', AddrLine: 'ที่อยู่',
        Zip: 'รหัสไปรษณีย์', SubDistrict: 'ตำบล', District: 'อำเภอ', Province: 'จังหวัด', Country: 'ประเทศ', Rotation: 'การหมุนเวียน', LotControl: 'ล็อต',
        SerialControl: 'Serial', RecvTolPct: 'รับเกิน / ขาด %', BlindReceive: 'นับแบบไม่เห็นยอด', OverReceive: 'รับเกินได้', QcHold: 'กัก QC',
        LpnRequired: 'ติด LPN', MixLot: 'หลายล็อตในช่อง', PackVideo: 'วิดีโอแพ็ก', DefaultCarrier: 'ขนส่งหลัก', CutoffTime: 'ตัดรอบส่ง',
        ParentOwnerId: 'Storer', LeadDays: 'Lead time (วัน)', AsnRequired: 'บังคับ ASN', AsnLeadHours: 'ASN ล่วงหน้า (ชม.)', QcMode: 'การตรวจ QC',
        Aql: 'AQL', LabelReq: 'ฉลาก', MinShelfPct: 'อายุคงเหลือขั้นต่ำ %', DockHint: 'ประตูรับ', ApptRequired: 'ต้องนัดหมาย', Incoterm: 'Incoterm',
        SortNo: 'ลำดับ', Role: 'หน้าที่', PortalAccess: 'เข้าพอร์ทัล', Notify: 'แจ้งเตือน', CustomerType: 'ประเภทลูกค้า', CompanyName: 'บริษัท',
        ConsigneeType: 'ประเภทผู้รับ', ReceiveWindow: 'เวลารับของ', ApptLeadHours: 'นัดล่วงหน้า (ชม.)', PalletReq: 'พาเลท', MaxHeightCm: 'สูงสุด (ซม.)',
        PodReq: 'หลักฐานส่ง', DocsReq: 'เอกสาร', SingleLot: 'ล็อตเดียวต่อรายการ', DeliveryNote: 'หมายเหตุการส่ง', IsDefault: 'หลัก',
        SupplierSku: 'รหัสของผู้ขาย', PackText: 'หน่วยบรรจุ', Moq: 'สั่งขั้นต่ำ', CustomerId: 'ผู้รับ', SupplierId: 'ผู้ขาย'
    });
    Object.assign(P.histSkip || {}, { Address: 1, LegalName: 1, OwnerId: 1, CustomerId: 1, SupplierId: 1 });
    Object.assign(P.histEnt || {}, { 'master.Owners': 'ข้อมูลหลัก', 'master.OwnerContacts': 'ผู้ติดต่อ', 'master.Customers': 'ข้อมูลหลัก', 'master.CustomerShipTos': 'สาขาปลายทาง', 'master.SupplierProducts': 'รหัสสินค้าของผู้ขาย' });

    var common = {
        n: n, dt: dt, OWNERS: OWNERS,
        stText: function (s) { return (ST[s] || [s])[0]; }, stChip: function (s) { return (ST[s] || ['', 'mute'])[1]; },
        ownerName: function (c) { var o = OWNERS.filter(function (x) { return x[0] === c; })[0]; return o ? o[1] : c; },
        // postcode first -> sub-district / district / province (same lookup as the OMS order form)
        subs: [], zipBusy: false,
        zip: function (h) {
            var self = this, code = String(h.zip || '').replace(/\D/g, '');
            if (code.length !== 5) { self.subs = []; return; }
            self.zipBusy = true;
            fetch('/Oms/Orders/Postal/' + code, { headers: { Accept: 'application/json' } }).then(function (r) { return r.ok ? r.json() : []; })
                .then(function (l) { self.zipBusy = false; self.subs = l || []; if (self.subs.length === 1) self.pickSub(h, self.subs[0].id); });
        },
        pickSub: function (h, id) { var s = this.subs.filter(function (x) { return String(x.id) === String(id); })[0]; if (s) { h.sub = s.sub; h.district = s.district; h.province = s.province; } },
        excel: function () { var p = this.params(); delete p.page; delete p.size; location.href = this.exportUrl + '?' + new URLSearchParams(p).toString(); },
    };
    var keys = function () { P.keys = [['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิด'], ['N', 'เพิ่มใหม่']]], ['แผง', [['F11', 'เต็มจอ ↔ แผงข้าง'], ['Alt+↑ / Alt+↓', 'ก่อนหน้า / ถัดไป'], ['Ctrl+1..5', 'ไปส่วนที่ 1..5'], ['Ctrl+S', 'บันทึก'], ['Esc', 'ปิด']]]]; };
    var page = function (o, ext) {
        var base = P.listPane({ fullKey: o.fullKey, dataUrl: o.base + '/Data', getUrl: o.base + '/Get/', histUrl: o.base + '/History/', saveUrl: o.base + '/Save', histTab: o.histTab });
        return Object.assign(base, common, {
            stage: 'all', counts: {}, owner: '', FILTERS: ['q', 'owner'], exportUrl: o.base + '/Export',
            params: function () { var p = { tab: this.stage, page: this.page, size: this.size }; if (this.q) p.q = this.q; if (this.owner) p.owner = this.owner; return p; },
            setTab: function (k) { this.stage = k; this.search(); },
            fromServer: function (j) { j.code = j.head.code; return j; },
            afterOpen: function () { this.subs = []; this.entReset(); },
            carry: function () { return {}; },
            validate: function () { var h = this.rec.head; this.errs = {}; if (!h.code) this.errs.code = 1; if (!h.name) this.errs.name = 1; return !Object.keys(this.errs).length; },
            firstBadTab: function () { return 0; },
            init: function () {
                var self = this; keys();
                P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.code || 'ใหม่ ยังไม่บันทึก' } : null; };
                var u = new URLSearchParams(location.search);
                if (u.get('owner')) self.owner = u.get('owner');
                self.load().then(function () { if (u.get('id')) self.fetchRec(u.get('id')); else if (u.get('new')) self.add(); });
            },
        }, ext);
    };

    var STORER_SPEC = { num: [], int0: ['minShelf', 'tolPct'], bool: ['blind', 'overRecv', 'qcHold', 'lpn', 'mixLot', 'video', 'serialCheckLoc', 'serialCheckLot'], date: ['since', 'contractEnd'] };
    window.storerPage = function () {
        return page({ fullKey: 'wms.storer.full', base: '/Master/Storers', histTab: 4 }, {
            tabs: function () { return ['บริษัท', 'ผู้ติดต่อ', 'กฎการทำงาน', 'ค่าบริการ', 'ประวัติ']; },
            ent: { ppl: {} },
            entNew: function () { return { name: '', role: '', phone: '', email: '', portal: false, notify: '' }; },
            ROT: [['FIFO', 'FIFO · เข้าก่อนออกก่อน'], ['FEFO', 'FEFO · หมดอายุก่อนออกก่อน'], ['LIFO', 'LIFO · เข้าหลังออกก่อน']],
            ALLOC: { instant: 'ทันทีที่ออเดอร์เข้า', schedule: 'ตามรอบ', manual: 'กดเอง' },
            // Lot attribute template = Storer default (Owner-level InventoryPolicies row). Shared + this Storer's own templates.
            lotTpls: [],
            afterOpen: function () {
                var self = this;
                if (self.lotTpls.length) return;
                fetch('/Master/Storers/LotTpls', { headers: { Accept: 'application/json' } }).then(function (r) { return r.ok ? r.json() : []; })
                    .then(function (l) { self.lotTpls = l || []; });
            },
            applyConfirm: function (k, v) { if (k === 'serialLegacy') this.rec.head.serialLegacy = v; },
            lotTplOpts: function () { var id = this.rec && this.rec.id; return this.lotTpls.filter(function (t) { return !t.ownerId || t.ownerId === id; }); },
            contractCls: function (d) { return d == null ? '' : d < 0 ? 'bad' : d <= 60 ? 'warn' : ''; },
            contractText: function (r) { return r.contractEnd ? dt(r.contractEnd) + (r.daysLeft != null && r.daysLeft <= 60 ? (r.daysLeft < 0 ? ' · หมดแล้ว' : ' · อีก ' + r.daysLeft + ' วัน') : '') : 'ไม่มีกำหนด'; },
            fromServer: function (j) {
                j.code = j.head.code; j.head.since = toDate(j.head.since) || ''; j.head.contractEnd = toDate(j.head.contractEnd) || '';
                j.head.lotTpl = j.head.lotTpl || '';
                j.head.serialIn = j.head.serialIn || ''; j.head.serialOut = j.head.serialOut || ''; j.head.serialCheck = j.head.serialCheck || ''; j.head.serialSkus = j.head.serialSkus || [];
                j.people = j.people || []; j.rates = j.rates || []; return j;
            },
            payload: function () {
                if (!this.rec) return {};
                this.rec.code = this.rec.head.code;
                var head = coerce(this.rec.head, STORER_SPEC); head.lotTpl = head.lotTpl || null; head.serialIn = head.serialIn || null; head.serialOut = head.serialOut || null; head.serialCheck = head.serialCheck || null; delete head.serialSkus;
                return { id: this.rec.id, head: head, people: this.rec.people.map(function (p) { return { name: p.name, role: p.role, phone: p.phone, email: p.email, portal: toBool(p.portal), notify: p.notify }; }) };
            },
            add: function () {
                this.startNew({ id: null, code: '', head: { code: '', name: '', nameEn: '', kind: '3pl', status: 'Onboarding', taxId: '', branch: 'สำนักงานใหญ่', business: '', since: '', contractEnd: '',
                    zip: '', sub: '', district: '', province: '', line: '', rotation: 'FIFO', minShelf: 0, lot: 'none', lotTpl: '', serial: 'none', serialIn: '', serialOut: '', serialCheck: '', serialCheckLoc: false, serialCheckLot: false, serialSkus: [], tolPct: 0,
                    blind: false, overRecv: false, qcHold: false, alloc: 'manual', allocMode: 'full', video: false, docLang: 'th', carrier: '', cutoff: '15:00', lpn: false, mixLot: true,
                    skus: 0, qty: 0, pallets: 0, openSo: 0, openIn: 0, shops: 0, users: 0 }, rates: [], people: [] });
                this.afterOpen(); this.goTab(0);
            },
        });
    };

    var CTYPE = [['mt', 'ห้าง (Modern Trade)'], ['store', 'ร้านค้า / สาขา'], ['dist', 'ตัวแทนจำหน่าย'], ['b2b', 'ลูกค้าองค์กร']];
    var CONS_SPEC = { num: ['apptLead', 'minShelfPct', 'maxHeight'], int0: [], bool: ['appt', 'asn', 'singleLot'], date: [] };
    window.consigneePage = function () {
        return page({ fullKey: 'wms.cons.full', base: '/Master/Consignees', histTab: 3 }, {
            CTYPE: CTYPE, to: null,
            ent: { to: {} },
            entNew: function () { var n = this.rec.tos.length + 1, c; do { c = 'BR' + ('0' + n).slice(-2); n++; } while (this.rec.tos.some(function (t) { return t.code === c; })); return { code: c, name: '', province: '' }; },
            afterOpen: function () { this.subs = []; this.entReset(); this.to = (this.rec && this.rec.tos && this.rec.tos[0]) || null; },
            tabs: function () { return ['ข้อมูล', 'สาขาปลายทาง', 'ข้อกำหนดการส่ง', 'ประวัติ']; },
            typeText: function (t) { var x = CTYPE.filter(function (c) { return c[0] === t; })[0]; return x ? x[1] : (t || '—'); },
            idle: function (r) { return !r.last || (Date.now() - new Date(r.last)) / 864e5 > 90; },
            fromServer: function (j) { j.code = j.head.code; j.tos = j.tos || []; return j; },
            validate: function () { var h = this.rec.head; this.errs = {}; if (!h.code) this.errs.code = 1; if (!h.name) this.errs.name = 1; if (!h.owner) this.errs.owner = 1; return !Object.keys(this.errs).length; },
            payload: function () {
                if (!this.rec) return {};
                this.rec.code = this.rec.head.code;
                return { id: this.rec.id, head: coerce(this.rec.head, CONS_SPEC), tos: this.rec.tos.map(function (t) { return Object.assign({}, t, { isDefault: toBool(t.isDefault) }); }) };
            },
            setDefault: function (t) { this.rec.tos.forEach(function (x) { x.isDefault = x === t; }); },
            addTo: function () {
                var e = this.ent.to; e.code = String(e.code || '').trim().toUpperCase();
                if (e.code && this.rec.tos.some(function (t) { return t.code === e.code; })) { oms.toast('รหัสสาขา ' + e.code + ' มีแล้ว'); return; }
                var t = this.gridAdd('to', this.rec.tos, ['code', 'name']); if (!t) return;
                Object.assign(t, { line: '', zip: '', sub: '', district: '', window: this.rec.head.window, contact: '', phone: '', isDefault: this.rec.tos.length === 1 });
                this.to = t; this.subs = [];
            },
            delTo: function (k) { var self = this, t = self.rec.tos[k]; oms.ask({ title: 'เอาสาขา ' + t.code + ' ออก?', message: 'สาขาที่เคยใช้ในออเดอร์จะถูกปิดใช้ ไม่ลบประวัติ · มีผลเมื่อกดบันทึก', ok: 'เอาออก', cancel: 'ยกเลิก', danger: true })
                .then(function (y) { if (!y) return; var i = self.rec.tos.indexOf(t); if (i < 0) return; self.rec.tos.splice(i, 1); if (t.isDefault && self.rec.tos[0]) self.rec.tos[0].isDefault = true; if (self.to === t) self.to = self.rec.tos[0] || null; }); },
            add: function () {
                this.startNew({ id: null, code: '', head: { code: '', name: '', owner: this.owner || (OWNERS[0] || [''])[0], type: 'mt', status: 'Active', taxId: '', window: '', appt: false, apptLead: 24, asn: false, minShelfPct: null,
                    label: '', pallet: '', maxHeight: null, carrier: '', pod: 'ลายเซ็น', docs: 'ใบส่งของ 1 ชุด', singleLot: false, note: '', orders30: 0, last: null }, tos: [] });
                this.goTab(0);
            },
        });
    };

    var QC = [['none', 'ไม่ตรวจ'], ['aql', 'สุ่มตรวจ (AQL)'], ['full', 'ตรวจทุกชิ้น']];
    var SUP_SPEC = { num: ['lead', 'asnLead', 'minShelfPct'], int0: ['tol'], bool: ['asn', 'overRecv', 'lpn', 'appt'], date: [] };
    window.supplierPage = function () {
        return page({ fullKey: 'wms.sup.full', base: '/Master/Suppliers', histTab: 4 }, {
            QC: QC,
            tabs: function () { return ['ข้อมูล', 'การรับเข้า', 'รหัสสินค้าของผู้ขาย', 'ผลงานส่งของ', 'ประวัติ']; },
            qcText: function (q) { var x = QC.filter(function (c) { return c[0] === q; })[0]; return x ? x[1] : q; },
            otCls: function (v) { return v == null ? '' : v < 80 ? 'bad' : v < 90 ? 'warn' : ''; },
            fromServer: function (j) { j.code = j.head.code; j.skus = j.skus || []; j.perf = j.perf || []; return j; },
            validate: function () { var h = this.rec.head; this.errs = {}; if (!h.code) this.errs.code = 1; if (!h.name) this.errs.name = 1; if (!h.owner) this.errs.owner = 1; return !Object.keys(this.errs).length; },
            payload: function () {
                if (!this.rec) return {};
                this.rec.code = this.rec.head.code;
                return { id: this.rec.id, head: coerce(this.rec.head, SUP_SPEC), skus: this.rec.skus.map(function (x) { return { supSku: x.supSku, sku: x.sku, uom: x.uom, moq: toNum(x.moq), lead: toNum(x.lead), barcode: x.barcode }; }) };
            },
            skuName: function (x) {
                x.name = ''; if (!x.sku) return;
                P.getJson('/Master/Skus/Data?' + new URLSearchParams({ q: x.sku, size: 5 })).then(function (j) {
                    var m = (j.items || []).filter(function (r) { return String(r.code).toUpperCase() === x.sku.toUpperCase(); })[0];
                    x.name = m ? m.name : 'ไม่พบ SKU นี้'; if (m) x.sku = m.code;
                });
            },
            ent: { sku: {} },
            entNew: function () { return { supSku: '', sku: '', name: '', uom: '', moq: '', lead: this.rec.head.lead, barcode: '' }; },
            addSku: function () { var e = this.ent.sku, up = function (v) { return String(v || '').trim().toUpperCase(); }; if (e.sku && this.rec.skus.some(function (x) { return up(x.sku) === up(e.sku); })) { oms.toast('SKU ' + e.sku + ' ผูกไว้แล้ว'); return; } if (e.supSku && this.rec.skus.some(function (x) { return up(x.supSku) === up(e.supSku); })) { oms.toast('รหัสผู้ขาย ' + e.supSku + ' มีแล้ว'); return; } this.gridAdd('sku', this.rec.skus, ['supSku', 'sku']); },
            add: function () {
                this.startNew({ id: null, code: '', head: { code: '', name: '', owner: this.owner || (OWNERS[0] || [''])[0], country: 'TH', status: 'Active', taxId: '', lead: 7, asn: false, asnLead: 24, tol: 0, overRecv: false,
                    qc: 'none', aql: '', lpn: false, labelReq: 'ไม่บังคับ', minShelfPct: null, dock: '', appt: false, incoterm: '', contact: '', phone: '', email: '', line: '', zip: '', sub: '', district: '', province: '',
                    openPo: 0, onTime: null, last: null }, skus: [], perf: [] });
                this.goTab(0);
            },
        });
    };
})();
