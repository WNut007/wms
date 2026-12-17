// MOCKUP (waiting for OK): Storer / Consignee / Supplier master screens. Data: MasterPartiesMockController (sample only).
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var n = function (v) { return v == null || v === '' ? '—' : Number(v).toLocaleString('en-US', { maximumFractionDigits: 2 }); };
    var dt = function (d) { if (!d) return '—'; var x = new Date(d); return ('0' + x.getDate()).slice(-2) + '/' + ('0' + (x.getMonth() + 1)).slice(-2) + '/' + String(x.getFullYear()).slice(-2); };
    var OWNERS = [['SAMPLE', 'ร้านตัวอย่าง'], ['GRN', 'กรีนฟาร์ม ฟู้ดส์'], ['BEA', 'บิวตี้แล็บ'], ['ELC', 'อีเลคโทรมาร์ท'], ['TXT', 'ไทยเท็กซ์ไทล์'], ['SELF', 'ของคลังเอง']];
    var ST = { Active: ['ใช้งาน', 'ok'], Onboarding: ['กำลังเริ่มใช้', 'info'], Suspended: ['ระงับ', 'error'], Inactive: ['ไม่ใช้งาน', 'mute'] };
    var common = {
        n: n, dt: dt, OWNERS: OWNERS,
        mock: function (msg) { oms.toast('ตัวอย่างหน้าจอ · ' + msg); },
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
        save: function () { this.saveMock(); },
        saveMock: function () { this.mock('บันทึก ' + ((this.rec && this.rec.head.code) || 'รายการใหม่')); },
    };
    var keys = function (extra) { P.keys = [['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิด'], ['N', 'เพิ่มใหม่']].concat(extra || [])], ['แผง', [['F11', 'เต็มจอ ↔ แผงข้าง'], ['Alt+↑ / Alt+↓', 'ก่อนหน้า / ถัดไป'], ['Ctrl+1..5', 'ไปส่วนที่ 1..5'], ['Ctrl+S', 'บันทึก'], ['Esc', 'ปิด']]]]; };
    var page = function (o, ext) {
        var base = P.listPane({ fullKey: o.fullKey, dataUrl: o.dataUrl, getUrl: o.getUrl, histUrl: '', saveUrl: '', histTab: -1 });
        return Object.assign(base, common, {
            stage: 'all', counts: {}, owner: '', FILTERS: ['q', 'owner'],
            params: function () { var p = { tab: this.stage }; if (this.q) p.q = this.q; if (this.owner) p.owner = this.owner; return p; },
            setTab: function (k) { this.stage = k; this.search(); },
            fromServer: function (j) { return j; }, payload: function () { return this.rec ? this.rec.head : {}; },
            loadHistory: function () { }, afterOpen: function () { this.subs = []; }, validate: function () { return true; }, firstBadTab: function () { return 0; },
            init: function () {
                var self = this; keys();
                P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.code || 'ใหม่ ยังไม่บันทึก' } : null; };
                self.load();
            },
        }, ext);
    };

    window.storerPage = function () {
        return page({ fullKey: 'wms.storer.full', dataUrl: '/Master/Storers/Data', getUrl: '/Master/Storers/Get/' }, {
            tabs: function () { return ['บริษัท', 'ผู้ติดต่อ', 'กฎการทำงาน', 'ค่าบริการ', 'ประวัติ']; },
            ROT: [['FIFO', 'FIFO · เข้าก่อนออกก่อน'], ['FEFO', 'FEFO · หมดอายุก่อนออกก่อน'], ['LIFO', 'LIFO · เข้าหลังออกก่อน']],
            ALLOC: [['instant', 'ทันทีที่ออเดอร์เข้า'], ['schedule', 'ตามรอบ'], ['manual', 'กดเอง']],
            contractCls: function (d) { return d == null ? '' : d < 0 ? 'bad' : d <= 60 ? 'warn' : ''; },
            contractText: function (r) { return r.contractEnd ? dt(r.contractEnd) + (r.daysLeft != null && r.daysLeft <= 60 ? (r.daysLeft < 0 ? ' · หมดแล้ว' : ' · อีก ' + r.daysLeft + ' วัน') : '') : 'ไม่มีกำหนด'; },
            add: function () {
                this.startNew({ id: null, head: { code: '', name: '', nameEn: '', kind: '3pl', status: 'Onboarding', taxId: '', branch: 'สำนักงานใหญ่', business: '', since: null, contractEnd: null,
                    contact: '', phone: '', email: '', zip: '', sub: '', district: '', province: '', line: '', billSame: true, rotation: 'FIFO', minShelf: 0, lot: 'none', serial: 'none', tolPct: 0,
                    blind: false, overRecv: false, qcHold: false, alloc: 'manual', allocMode: 'full', video: false, docLang: 'th', carrier: '', cutoff: '15:00', lpn: false, mixLot: true, skus: 0, qty: 0, pallets: 0, openSo: 0, openIn: 0, shops: 0, users: 0 },
                    rates: [], people: [], hist: [] });
                this.goTab(0);
            },
        });
    };

    var CTYPE = [['mt', 'ห้าง (Modern Trade)'], ['store', 'ร้านค้า / สาขา'], ['dist', 'ตัวแทนจำหน่าย'], ['b2b', 'ลูกค้าองค์กร']];
    window.consigneePage = function () {
        return page({ fullKey: 'wms.cons.full', dataUrl: '/Master/Consignees/Data', getUrl: '/Master/Consignees/Get/' }, {
            CTYPE: CTYPE, to: null,
            afterOpen: function () { this.subs = []; this.to = (this.rec && this.rec.tos && this.rec.tos[0]) || null; },
            tabs: function () { return ['ข้อมูล', 'สาขาปลายทาง', 'ข้อกำหนดการส่ง', 'ประวัติ']; },
            typeText: function (t) { var x = CTYPE.filter(function (c) { return c[0] === t; })[0]; return x ? x[1] : t; },
            idle: function (r) { return !r.last || (Date.now() - new Date(r.last)) / 864e5 > 90; },
            addTo: function () { var t = { code: 'BR' + ('0' + (this.rec.tos.length + 1)).slice(-2), name: '', line: '', zip: '', sub: '', district: '', province: '', window: this.rec.head.window, contact: '', phone: '', isDefault: !this.rec.tos.length }; this.rec.tos.push(t); this.to = t; },
            add: function () {
                this.startNew({ id: null, head: { code: '', name: '', owner: this.owner || 'GRN', type: 'mt', status: 'Active', taxId: '', window: '', appt: false, apptLead: 24, asn: false, minShelfPct: 0,
                    label: '', pallet: '', maxHeight: 0, carrier: '', pod: 'ลายเซ็น', docs: 'ใบส่งของ 1 ชุด', singleLot: false, note: '', orders30: 0, last: null }, tos: [], hist: [] });
                this.goTab(0);
            },
        });
    };

    var QC = [['none', 'ไม่ตรวจ'], ['aql', 'สุ่มตรวจ (AQL)'], ['full', 'ตรวจทุกชิ้น']];
    window.supplierPage = function () {
        return page({ fullKey: 'wms.sup.full', dataUrl: '/Master/Suppliers/Data', getUrl: '/Master/Suppliers/Get/' }, {
            QC: QC,
            tabs: function () { return ['ข้อมูล', 'การรับเข้า', 'รหัสสินค้าของผู้ขาย', 'ผลงานส่งของ', 'ประวัติ']; },
            qcText: function (q) { var x = QC.filter(function (c) { return c[0] === q; })[0]; return x ? x[1] : q; },
            otCls: function (v) { return v == null ? '' : v < 80 ? 'bad' : v < 90 ? 'warn' : ''; },
            addSku: function () { this.rec.skus.push({ supSku: '', sku: '', name: '', uom: '', moq: 0, lead: this.rec.head.lead, barcode: '' }); },
            add: function () {
                this.startNew({ id: null, head: { code: '', name: '', owner: this.owner || 'SAMPLE', country: 'TH', status: 'Active', taxId: '', lead: 7, asn: false, asnLead: 24, tol: 0, overRecv: false,
                    qc: 'none', aql: '', lpn: false, labelReq: 'ไม่บังคับ', minShelfPct: 0, dock: '', appt: false, incoterm: '', contact: '', phone: '', email: '', line: '', zip: '', sub: '', district: '', province: '',
                    openPo: 0, onTime: null, last: null }, skus: [], perf: [], hist: [] });
                this.goTab(0);
            },
        });
    };
})();
