// MOCKUP (waiting for OK): warehouse + zones / locations screens. Data: MasterSiteMockController (sample only).
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var n = function (v) { return v == null || v === '' ? '—' : Number(v).toLocaleString('en-US', { maximumFractionDigits: 2 }); };
    var dt = function (d) { if (!d) return '—'; var x = new Date(d); return ('0' + x.getDate()).slice(-2) + '/' + ('0' + (x.getMonth() + 1)).slice(-2) + '/' + String(x.getFullYear()).slice(-2); };
    var ST = { Active: ['ใช้งาน', 'ok'], Onboarding: ['กำลังเปิด', 'info'], Inactive: ['ปิดใช้งาน', 'mute'], Blocked: ['บล็อก', 'error'], Maintenance: ['ซ่อมบำรุง', 'warn'] };
    var ZT = { Receiving: 'รับเข้า', Storage: 'จัดเก็บ', Picking: 'หน้าหยิบ', Packing: 'แพ็ก', Staging: 'พักรอส่ง', Shipping: 'ส่งออก', Quarantine: 'กักตรวจ', Returns: 'รับคืน', Transit: 'ระหว่างทาง' };
    var KIND = { rack: 'ชั้นวางพาเลท', shelf: 'ชั้นหยิบ', floor: 'พื้นวางกอง', lane: 'ช่องพักพื้น', station: 'สถานี' };
    var common = {
        n: n, dt: dt, ZT: ZT, KIND: KIND,
        mock: function (msg) { oms.toast('ตัวอย่างหน้าจอ · ' + msg); },
        stText: function (s) { return (ST[s] || [s])[0]; }, stChip: function (s) { return (ST[s] || ['', 'mute'])[1]; },
        ztText: function (t) { return ZT[t] || t; }, kindText: function (k) { return KIND[k] || k; },
        fillCls: function (p) { return p >= 90 ? 'bad' : p >= 75 ? 'warn' : ''; },
        fillBar: function (p) { return { width: Math.max(0, Math.min(100, p || 0)) + '%', background: p >= 90 ? 'var(--error)' : p >= 75 ? 'var(--warn, #b45309)' : 'var(--ok, #1f7a4d)' }; },
        subs: [], zipBusy: false,
        zip: function (h) {
            var self = this, code = String(h.zip || '').replace(/\D/g, '');
            if (code.length !== 5) { self.subs = []; return; }
            fetch('/Oms/Orders/Postal/' + code, { headers: { Accept: 'application/json' } }).then(function (r) { return r.ok ? r.json() : []; })
                .then(function (l) { self.subs = l || []; if (self.subs.length === 1) self.pickSub(h, self.subs[0].id); });
        },
        pickSub: function (h, id) { var s = this.subs.filter(function (x) { return String(x.id) === String(id); })[0]; if (s) { h.sub = s.sub; h.district = s.district; h.province = s.province; } },
        saveMock: function () { this.mock('บันทึก ' + ((this.rec && this.rec.head.code) || 'รายการใหม่')); },
    };
    var keys = function (extra) { P.keys = [['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิด'], ['N', 'เพิ่มใหม่']].concat(extra || [])], ['แผง', [['F11', 'เต็มจอ ↔ แผงข้าง'], ['Alt+↑ / Alt+↓', 'ก่อนหน้า / ถัดไป'], ['Ctrl+1..6', 'ไปส่วนที่ 1..6'], ['Ctrl+S', 'บันทึก'], ['Esc', 'ปิด']]]]; };
    var page = function (o, ext) {
        var base = P.listPane({ fullKey: o.fullKey, dataUrl: o.dataUrl, getUrl: o.getUrl, histUrl: '', saveUrl: '', histTab: -1 });
        return Object.assign(base, common, {
            stage: 'all', counts: {}, FILTERS: ['q'],
            params: function () { var p = { tab: this.stage }; if (this.q) p.q = this.q; return p; },
            setTab: function (k) { this.stage = k; this.search(); },
            fromServer: function (j) { return j; }, payload: function () { return this.rec ? this.rec.head : {}; },
            loadHistory: function () { }, afterOpen: function () { this.subs = []; }, validate: function () { return true; }, firstBadTab: function () { return 0; },
            sum: function (k) { return this.rows.reduce(function (a, r) { return a + (Number(r[k]) || 0); }, 0); },
        }, ext);
    };

    P.mockPage = page; P.mockKeys = keys;

    // ---------------- Warehouses ----------------
    window.whPage = function () {
        return page({ fullKey: 'wms.wh.full', dataUrl: '/Master/Warehouses/Data', getUrl: '/Master/Warehouses/Get/' }, {
            TYPES: [['dc', 'ศูนย์กระจายสินค้า'], ['cold', 'ห้องเย็น'], ['small', 'คลังย่อย / หน้าร้าน'], ['bonded', 'คลังทัณฑ์บน']],
            typeText: function (t) { var x = this.TYPES.filter(function (o) { return o[0] === t; })[0]; return x ? x[1] : t; },
            init: function () { var self = this; keys(); P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.code || 'ใหม่ ยังไม่บันทึก' } : null; }; self.load(); },
            tabs: function () { return ['ข้อมูลคลัง', 'เวลาทำการ + รอบตัด', 'โซน', 'ประตูรับ-ส่ง', 'Storer ในคลัง', 'ประวัติ']; },
            add: function () {
                this.startNew({ id: null, head: { code: '', name: '', nameEn: '', type: 'dc', status: 'Onboarding', line: '', zip: '', sub: '', district: '', province: '', floors: 1, area: 0, zones: 0, locs: 0, used: 0, docks: 0, storers: 0, staff: 0,
                    manager: '', phone: '', tz: 'Asia/Bangkok (UTC+7)', isDefault: false, cutoff: '15:00', transitLoc: 'IN-TRANSIT', recvZone: 'RCV', shipZone: 'STG', returnZone: 'RET', qcZone: 'QC', codePattern: 'AA-RR-LL-PP', video: true, temp: 'อุณหภูมิห้อง' },
                    hours: ['จันทร์', 'อังคาร', 'พุธ', 'พฤหัสบดี', 'ศุกร์', 'เสาร์', 'อาทิตย์'].map(function (d, i) { return { day: d, open: i < 6, from: '08:00', to: '17:00', cutoff: i < 6 ? '15:00' : '—', rounds: '' }; }),
                    holidays: [], zones: [], docks: [], storers: [], hist: [] });
                this.goTab(0);
            },
        });
    };

    // ---------------- Zones + locations ----------------
    window.locPage = function () {
        return page({ fullKey: 'wms.loc.full', dataUrl: '/Master/Locations/Data', getUrl: '/Master/Locations/Get?id=' }, {
            view: 'loc', zone: '', kind: '', FILTERS: ['q', 'zone', 'kind'],
            gen: { open: false, zone: 'A', aFrom: 2, aTo: 3, rFrom: 1, rTo: 12, lFrom: 1, lTo: 5, pFrom: 1, pTo: 2, kind: 'rack', maxQty: 960, maxKg: 1000, maxLpn: 1, single: true, skipOdd: false, skipExisting: true, level1Floor: true, prefix: '' },
            ZONES: ['RCV', 'A', 'B', 'PF', 'CHL', 'BULK', 'QC', 'PACK', 'STG', 'RET'],
            init: function () { var self = this, u = new URLSearchParams(location.search); if (u.get('zone')) self.zone = u.get('zone'); if (u.get('view') === 'zone') self.view = 'zone'; keys([['V', 'สลับ โซน / ตำแหน่ง'], ['G', 'สร้างตำแหน่งอัตโนมัติ']]); P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.code || 'ใหม่ ยังไม่บันทึก' } : null; }; self.load(); },
            params: function () { var p = { view: this.view, tab: this.stage, page: this.page, size: this.size }; if (this.q) p.q = this.q; if (this.zone) p.zone = this.zone; if (this.kind) p.kind = this.kind; return p; },
            setView: function (v) { if (this.view === v) return; this.rows = []; this.view = v; this.stage = 'all'; this.sel = []; if (this.open) this.close(); this.search(); },
            isZone: function () { return this.rec && this.rec.kind === 'zone'; },
            tabs: function () { return this.isZone() ? ['ข้อมูลโซน', 'กฎจัดเก็บ / หยิบ', 'ชั้น + ความจุ', 'ประวัติ'] : ['ตำแหน่ง', 'ความจุ + ข้อจำกัด', 'ของในช่อง', 'ความเคลื่อนไหว']; },
            openZone: function (code) { this.setView('loc'); this.zone = code; this.search(); },
            add: function () {
                if (this.view === 'zone') {
                    this.startNew({ id: null, kind: 'zone', head: { code: '', name: '', type: 'Storage', temp: 'ห้อง', locs: 0, used: 0, blocked: 0, fill: 0, storers: 'ทุกราย', pickSeq: 9, rotation: 'ตาม Storer', mixSku: false, mixLot: true, maxKg: 1000, allowPick: true, allowPutaway: true, replenFrom: '', minMax: false, aisles: 1, racks: 1, levels: 1, pos: 1, floor: 1, camera: '', sensor: '', abc: 'C' }, levels: [], hist: [] });
                } else {
                    this.startNew({ id: null, kind: 'loc', head: { code: '', zone: this.zone || 'A', zoneType: 'Storage', kind: 'rack', status: 'Active', aisle: '', rack: '', level: '', pos: '', barcode: '', check: '', maxQty: 960, maxLpn: 1, maxKg: 1000, w: 120, d: 100, h: 140, qty: 0, kg: 0, fill: 0, lpn: 0, singleSku: true, mixLot: true, rank: 0, pickSeq: 0, abc: 'B', blockReason: '', x: 0, y: 0, z: 0 }, stock: [], moves: [] });
                }
                this.goTab(0);
            },
            codeOf: function (h) { var p = [h.aisle, h.rack, h.level, h.pos].map(function (x) { return x ? ('0' + String(x).replace(/\D/g, '')).slice(-2) : '__'; }); return p.join('-'); },
            // ---- generate locations ----
            genOpen: function () { this.gen.open = true; },
            pad: function (x) { return ('0' + x).slice(-2); },
            genRange: function (a, b) { var r = []; for (var i = Number(a); i <= Number(b) && r.length < 99; i++) r.push(i); return r; },
            genCodes: function () {
                var g = this.gen, self = this, out = [];
                self.genRange(g.aFrom, g.aTo).forEach(function (a) { self.genRange(g.rFrom, g.rTo).forEach(function (r) {
                    if (g.skipOdd && r % 2 === 0) return;
                    self.genRange(g.lFrom, g.lTo).forEach(function (l) { self.genRange(g.pFrom, g.pTo).forEach(function (p) { out.push((g.prefix || '') + [a, r, l, p].map(self.pad).join('-')); }); }); }); });
                return out;
            },
            genHas: function (c) { var g = this.gen; return g.zone === 'A' && Number(String(c).slice((g.prefix || '').length, (g.prefix || '').length + 2)) <= 2; },
            genExisting: function () { var self = this; return self.genCodes().filter(function (c) { return self.genHas(c); }).length; },
            genPreview: function () { var self = this, c = self.genCodes(), n = c.filter(function (x) { return !self.genHas(x); }), o = c.filter(function (x) { return self.genHas(x); }); return n.slice(0, 40).concat(o.slice(0, 8)); },
            genRun: function () {
                var self = this, c = self.genCodes(), dup = self.gen.skipExisting ? self.genExisting() : 0;
                oms.ask({ title: 'สร้าง ' + (c.length - dup).toLocaleString() + ' ตำแหน่งในโซน ' + self.gen.zone + '?', message: dup ? 'มีอยู่แล้ว ' + dup + ' ช่อง ระบบจะข้ามไม่สร้างซ้ำ' : 'ตำแหน่งใหม่ทั้งหมดจะพร้อมใช้ทันที และพิมพ์ป้ายบาร์โค้ดได้', ok: 'สร้าง', cancel: 'ยกเลิก' })
                    .then(function (y) { if (y) { self.gen.open = false; self.mock('สร้างตำแหน่ง ' + c[0] + ' ถึง ' + c[c.length - 1]); } });
            },
            bulk: function (what) {
                var self = this, k = self.sel.length;
                if (what === 'block') oms.ask({ title: 'บล็อก ' + k + ' ตำแหน่ง?', message: 'ห้ามเก็บและหยิบจนกว่าจะปลด ของที่อยู่ในช่องยังนับเป็นสต็อก แต่จัดสรรให้ออเดอร์ไม่ได้', ok: 'บล็อก', cancel: 'ยกเลิก', danger: true, input: { label: 'เหตุผล', min: 3 } }).then(function (y) { if (y) self.mock('บล็อก ' + k + ' ตำแหน่ง'); });
                else self.mock({ unblock: 'ปลดบล็อก ', label: 'พิมพ์ป้ายบาร์โค้ด ', cap: 'แก้ความจุพร้อมกัน ', count: 'สร้างรอบนับ ' }[what] + k + ' ตำแหน่ง');
            },
        });
    };
})();
