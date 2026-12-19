// Warehouse + zones / locations screens (MasterSiteController, migration 081).
// P.realPage / P.realKeys are shared with the stock flow pages (wms-flow.js); P.mockPage stays for pages still on sample data.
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

    // ---- real pages ----
    var toNum = function (v) { if (v === '' || v == null) return null; var x = Number(String(v).replace(/,/g, '')); return isNaN(x) ? null : x; };
    var toBool = function (v) { return v === true || v === 'true' || v === 1 || v === '1'; };
    var isTime = function (v) { return !v || /^([01]\d|2[0-3]):[0-5]\d$/.test(String(v).trim()); };
    var ymd = function (d) { if (!d) return ''; return String(d).slice(0, 10); };
    Object.assign(P.histField || {}, {
        NameEn: 'ชื่ออังกฤษ', Type: 'ประเภท', AddrLine: 'ที่อยู่', Zip: 'รหัสไปรษณีย์', SubDistrict: 'ตำบล', District: 'อำเภอ', Province: 'จังหวัด',
        Floors: 'ชั้นอาคาร', AreaSqm: 'พื้นที่ ตร.ม.', ManagerName: 'ผู้จัดการ', PhoneNumber: 'โทร', TimeZoneId: 'เขตเวลา', IsDefault: 'คลังหลัก',
        CutoffTime: 'ตัดรอบส่ง', TempNote: 'อุณหภูมิ', PackVideo: 'วิดีโอแพ็ก', RecvZone: 'โซนรับเข้า', ShipZone: 'โซนพักส่ง', ReturnZone: 'โซนรับคืน',
        QcZone: 'โซนกักตรวจ', TransitLoc: 'ตำแหน่งระหว่างทาง', DayNo: 'วัน', IsOpen: 'เปิด', OpenTime: 'เริ่ม', CloseTime: 'ปิด', Rounds: 'รอบรถออก',
        HasLeveller: 'แผ่นปรับระดับ', TruckSize: 'รถใหญ่สุด', Temperature: 'อุณหภูมิ', LotCommingleAllowed: 'หลายล็อตในช่อง', PickSequence: 'ลำดับหยิบ',
        Rotation: 'การหมุนเวียน', AllowMixSku: 'หลาย SKU ในช่อง', MaxWeightKg: 'น้ำหนักสูงสุด', AllowPick: 'จัดสรรจากโซนนี้', AllowPutaway: 'แนะนำให้เก็บ',
        ReplenFrom: 'เติมจากโซน', MinMax: 'เติมอัตโนมัติ', AbcClass: 'ABC', FloorNo: 'ชั้นอาคาร', CameraCode: 'กล้อง', SensorCode: 'เซนเซอร์',
        StorerCodes: 'Storer ที่เก็บได้', LocKind: 'ชนิด', BlockReason: 'เหตุผลบล็อก', AllowMixLot: 'หลายล็อตในช่อง', ZoneId: 'โซน', Aisle: 'ทางเดิน',
        Bay: 'แร็ก', Level: 'ชั้น', PositionNo: 'ช่อง', MaxQuantity: 'จุได้ (ชิ้น)', MaxLpnCount: 'จุได้ (LPN)', CapacityWeightKg: 'น้ำหนักสูงสุด',
        AllowMultipleItems: 'หลาย SKU ในช่อง', BinRank: 'ลำดับเติม', PositionX: 'X', PositionY: 'Y', PositionZ: 'Z'
    });
    Object.assign(P.histSkip || {}, { Address: 1, WarehouseId: 1, Show3D: 1, CapacityPolicy: 1, Rotation_: 1 });
    Object.assign(P.histEnt || {}, { 'master.Warehouses': 'ข้อมูลคลัง', 'master.WarehouseHours': 'เวลาทำการ', 'master.WarehouseDocks': 'ประตู', 'master.Zones': 'โซน', 'master.Locations': 'ตำแหน่ง' });
    var real = function (o, ext) {
        var base = P.listPane({ fullKey: o.fullKey, dataUrl: o.base + '/Data', getUrl: o.getUrl, histUrl: o.histUrl, saveUrl: o.base + '/Save', histTab: o.histTab });
        return Object.assign(base, common, {
            stage: 'all', counts: {}, FILTERS: ['q'], exportUrl: o.base + '/Export',
            params: function () { var p = { tab: this.stage, page: this.page, size: this.size }; if (this.q) p.q = this.q; return p; },
            setTab: function (k) { this.stage = k; this.search(); },
            afterOpen: function () { this.subs = []; this.entReset(); },
            sum: function (k) { return this.rows.reduce(function (a, r) { return a + (Number(r[k]) || 0); }, 0); },
            excel: function () { var p = this.params(); delete p.page; delete p.size; location.href = this.exportUrl + '?' + new URLSearchParams(p).toString(); },
            today: function () { var d = new Date(); return d.getFullYear() + '-' + ('0' + (d.getMonth() + 1)).slice(-2) + '-' + ('0' + d.getDate()).slice(-2); },
        }, ext);
    };

    P.realPage = real; P.realKeys = keys;

    // ---------------- Warehouses ----------------
    window.whPage = function () {
        return real({ fullKey: 'wms.wh.full', base: '/Master/Warehouses', getUrl: '/Master/Warehouses/Get/', histUrl: '/Master/Warehouses/History/', histTab: 5 }, {
            TYPES: [['dc', 'ศูนย์กระจายสินค้า'], ['sat', 'คลังดาวเทียม'], ['small', 'คลังย่อย / หน้าร้าน'], ['cold', 'ห้องเย็น'], ['bonded', 'คลังทัณฑ์บน']],
            typeText: function (t) { var x = this.TYPES.filter(function (o) { return o[0] === t; })[0]; return x ? x[1] : t; },
            init: function () { var self = this; keys(); P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.code || 'ใหม่ ยังไม่บันทึก' } : null; }; self.load(); },
            tabs: function () { var t = ['ข้อมูลคลัง', 'เวลาทำการ + รอบตัด', 'โซน', 'ประตูรับ-ส่ง', 'Storer ในคลัง']; if (!this.isNew) t.push('ประวัติ'); return t; },
            fromServer: function (j) {
                j.code = j.head.code;
                j.head.tz = j.head.tz || 'Asia/Bangkok';
                j.holidays = (j.holidays || []).map(function (h) { return { date: ymd(h.date), name: h.name || '', note: h.note || '' }; });
                j.hours.forEach(function (h) { h.from = h.from || ''; h.to = h.to || ''; h.cutoff = h.cutoff || ''; h.rounds = h.rounds || ''; });
                return j;
            },
            payload: function () {
                var r = this.rec, h = Object.assign({}, r.head);
                h.floors = toNum(h.floors) || 1; h.area = toNum(h.area); h.isDefault = toBool(h.isDefault); h.video = toBool(h.video);
                ['zones', 'locs', 'used', 'docks', 'storers', 'staff'].forEach(function (k) { delete h[k]; });
                return {
                    id: r.id || null, head: h,
                    hours: r.hours.map(function (x) { return { dayNo: x.dayNo, open: toBool(x.open), from: x.from, to: x.to, cutoff: x.cutoff, rounds: x.rounds }; }),
                    holidays: r.holidays.map(function (x) { return { date: x.date || null, name: x.name, note: x.note }; }),
                    docks: r.docks.map(function (x) { return { code: x.code, kind: x.kind, leveller: toBool(x.leveller), truck: x.truck, status: x.status }; }),
                };
            },
            validate: function () {
                var r = this.rec, h = r.head, e = {};
                if (!h.code) e.code = 1; if (!h.name) e.name = 1;
                if (!isTime(h.cutoff)) e.cutoff = 1;
                r.hours.forEach(function (x, k) { if (!toBool(x.open)) return; ['from', 'to', 'cutoff'].forEach(function (f) { if (x[f] !== '—' && !isTime(x[f])) e['h' + k + f] = 1; }); });
                this.errs = e; return !Object.keys(e).length;
            },
            firstBadTab: function () { return Object.keys(this.errs).some(function (k) { return k[0] === 'h' && /^h\d/.test(k); }) && !this.errs.code && !this.errs.name ? 1 : 0; },
            ent: { hol: {}, dock: {} },
            entNew: function (k) { return k === 'hol' ? { date: '', name: '', note: '' } : { code: this.nextDock(), kind: 'both', truck: '6 ล้อ', leveller: true, status: 'Active' }; },
            addDock: function () { var e = this.ent.dock; e.code = String(e.code || '').trim().toUpperCase(); if (this.rec.docks.some(function (d) { return d.code === e.code; })) { oms.toast('ประตู ' + e.code + ' มีแล้ว'); return; } this.gridAdd('dock', this.rec.docks, ['code']); },
            addHol: function () { var e = this.ent.hol; if (e.date && this.rec.holidays.some(function (h) { return h.date === e.date; })) { oms.toast('วันที่นี้มีในรายการแล้ว'); return; } this.gridAdd('hol', this.rec.holidays, ['date', 'name']); },
            nextDock: function () { var used = this.rec.docks.map(function (d) { return d.code; }), i = 1; while (used.indexOf('D' + ('0' + i).slice(-2)) >= 0) i++; return 'D' + ('0' + i).slice(-2); },
            add: function () {
                this.startNew({ id: null, code: '', head: { code: '', name: '', nameEn: '', type: 'dc', status: 'Onboarding', line: '', zip: '', sub: '', district: '', province: '', floors: 1, area: null,
                    zones: 0, locs: 0, used: 0, docks: 0, storers: 0, manager: '', phone: '', tz: 'Asia/Bangkok', isDefault: false, cutoff: '15:00', transitLoc: 'IN-TRANSIT',
                    recvZone: 'RCV', shipZone: 'STG', returnZone: 'RET', qcZone: 'QC', codePattern: 'AA-RR-LL-PP', video: true, temp: 'อุณหภูมิห้อง' },
                    hours: ['จันทร์', 'อังคาร', 'พุธ', 'พฤหัสบดี', 'ศุกร์', 'เสาร์', 'อาทิตย์'].map(function (d, i) { return { dayNo: i + 1, day: d, open: i < 6, from: '08:00', to: '17:00', cutoff: i < 6 ? '15:00' : '', rounds: '' }; }),
                    holidays: [], zones: [], docks: [], storers: [] });
                this.goTab(0);
            },
        });
    };

    // ---------------- Zones + locations ----------------
    var ZONES = window.WMS_ZONES || [];
    window.locPage = function () {
        return real({ fullKey: 'wms.loc.full', base: '/Master/Locations', getUrl: '/Master/Locations/Get?id=', histUrl: '/Master/Locations/History?id=', histTab: function () { return this.isZone() ? 3 : 4; } }, {
            view: 'loc', zone: '', kind: '', FILTERS: ['q', 'zone', 'kind'], codes: null,
            gen: { open: false, busy: false, zone: '', aFrom: 1, aTo: 1, rFrom: 1, rTo: 12, lFrom: 1, lTo: 5, pFrom: 1, pTo: 2, kind: 'rack', maxQty: 960, maxKg: 1000, maxLpn: 1, single: true, skipOdd: false, skipExisting: true, level1Floor: true, prefix: '' },
            cap: { open: false, maxQty: '', maxKg: '', maxLpn: '' },
            ZONES: ZONES.map(function (z) { return z[0]; }), ZINFO: ZONES,
            zoneName: function (c) { var z = ZONES.filter(function (x) { return x[0] === c; })[0]; return z ? z[1] : c; },
            init: function () {
                var self = this, u = new URLSearchParams(location.search);
                if (u.get('zone')) self.zone = u.get('zone'); if (u.get('view') === 'zone') self.view = 'zone';
                self.gen.zone = self.ZONES.filter(function (c) { var z = ZONES.filter(function (x) { return x[0] === c; })[0]; return z && z[2] === 'Storage'; })[0] || self.ZONES[0] || '';
                keys([['V', 'สลับ โซน / ตำแหน่ง'], ['G', 'สร้างตำแหน่งอัตโนมัติ']]);
                P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.code || 'ใหม่ ยังไม่บันทึก' } : null; };
                window.addEventListener('keydown', function (e) {
                    if (self.open || e.ctrlKey || e.metaKey || e.altKey || /^(INPUT|SELECT|TEXTAREA)$/.test(e.target.tagName) || document.querySelector('.mdl, .kb')) return;
                    if (e.key === 'v' || e.key === 'V') { e.preventDefault(); self.setView(self.view === 'zone' ? 'loc' : 'zone'); }
                    if ((e.key === 'g' || e.key === 'G') && self.view === 'loc') { e.preventDefault(); self.genOpen(); }
                });
                self.load();
            },
            params: function () { var p = { view: this.view, tab: this.stage, page: this.page, size: this.size }; if (this.q) p.q = this.q; if (this.view === 'loc') { if (this.zone) p.zone = this.zone; if (this.kind) p.kind = this.kind; } return p; },
            setView: function (v) { if (this.view === v) return; this.rows = []; this.view = v; this.stage = 'all'; this.sel = []; this.page = 1; if (this.open) this.close(); this.search(); },
            isZone: function () { return this.rec && this.rec.kind === 'zone'; },
            tabs: function () { var t = this.isZone() ? ['ข้อมูลโซน', 'กฎจัดเก็บ / หยิบ', 'ชั้น + ความจุ'] : ['ตำแหน่ง', 'ความจุ + ข้อจำกัด', 'ของในช่อง', 'ความเคลื่อนไหว']; if (!this.isNew) t.push('ประวัติ'); return t; },
            openZone: function (code) { this.setView('loc'); this.zone = code; this.search(); },
            fromServer: function (j) {
                j.code = j.head.code;
                if (j.kind === 'zone') { j.head.storers = j.head.storers || ''; j.head.rotation = j.head.rotation || ''; }
                else { ['maxQty', 'maxLpn', 'maxKg', 'w', 'd', 'h', 'x', 'y', 'z', 'pickSeq'].forEach(function (k) { if (j.head[k] == null) j.head[k] = ''; }); j.head.blockReason = j.head.blockReason || ''; j.head.abc = j.head.abc || ''; }
                return j;
            },
            payload: function () {
                var r = this.rec, h = Object.assign({}, r.head), id = r.id ? String(r.id).slice(2) : null;
                if (r.kind === 'zone') {
                    h.pickSeq = toNum(h.pickSeq); h.maxKg = toNum(h.maxKg); h.floor = toNum(h.floor) || 1;
                    ['mixSku', 'mixLot', 'allowPick', 'allowPutaway', 'minMax'].forEach(function (k) { h[k] = toBool(h[k]); });
                    ['locs', 'used', 'blocked', 'fill', 'aisles', 'racks', 'levels', 'pos'].forEach(function (k) { delete h[k]; });
                    return { kind: 'zone', id: id, head: h, levels: (r.levels || []).map(function (l) { return { level: l.level, maxKg: toNum(l.maxKg), height: toNum(l.height) }; }) };
                }
                ['maxQty', 'maxKg', 'w', 'd', 'h', 'x', 'y', 'z'].forEach(function (k) { h[k] = toNum(h[k]); });
                h.maxLpn = toNum(h.maxLpn); h.pickSeq = toNum(h.pickSeq); h.rank = toNum(h.rank) || 0;
                h.singleSku = toBool(h.singleSku); h.mixLot = toBool(h.mixLot);
                ['qty', 'kg', 'fill', 'lpn', 'owner', 'lastMove', 'lastCount', 'barcode', 'check', 'zoneType'].forEach(function (k) { delete h[k]; });
                return { kind: 'loc', id: id, head: h };
            },
            validate: function () {
                var h = this.rec.head, e = {};
                if (this.isZone()) { if (!h.code) e.code = 1; if (!h.name) e.name = 1; }
                else {
                    if (this.isNew) ['aisle', 'rack', 'level', 'pos'].forEach(function (k) { if (!/^\d{1,2}$/.test(String(h[k] || '').trim())) e[k] = 1; });
                    if (!h.zone) e.zone = 1;
                    if (h.status !== 'Active' && !String(h.blockReason || '').trim()) e.blockReason = 1;
                }
                this.errs = e; return !Object.keys(e).length;
            },
            firstBadTab: function () { return this.errs.blockReason && Object.keys(this.errs).length === 1 ? 1 : 0; },
            add: function () {
                if (this.view === 'zone') {
                    this.startNew({ id: null, code: '', kind: 'zone', head: { code: '', name: '', type: 'Storage', temp: 'Ambient', locs: 0, used: 0, blocked: 0, fill: 0, storers: '', pickSeq: '', rotation: '', mixSku: false, mixLot: true, maxKg: '', allowPick: true, allowPutaway: true, replenFrom: '', minMax: false, aisles: 0, racks: 0, levels: 0, pos: 0, floor: 1, camera: '', sensor: '', abc: 'C' }, levels: [] });
                } else {
                    this.startNew({ id: null, code: '', kind: 'loc', head: { code: '', zone: this.zone || this.gen.zone || this.ZONES[0] || '', kind: 'rack', status: 'Active', aisle: '', rack: '', level: '', pos: '', barcode: '', check: '', maxQty: 960, maxLpn: 1, maxKg: 1000, w: 120, d: 100, h: 140, qty: 0, kg: null, fill: 0, lpn: 0, singleSku: true, mixLot: true, rank: 0, pickSeq: '', abc: '', blockReason: '', x: '', y: '', z: '' }, stock: [], moves: [] });
                }
                this.goTab(0);
            },
            codeOf: function (h) { var p = [h.aisle, h.rack, h.level, h.pos].map(function (x) { return x ? ('0' + String(x).replace(/\D/g, '')).slice(-2) : '__'; }); return p.join('-'); },
            // ---- generate locations ----
            genOpen: function () {
                var self = this; self.gen.open = true;
                if (!self.codes) P.getJson('/Master/Locations/Codes').then(function (l) { var m = {}; (l || []).forEach(function (c) { m[c] = 1; }); self.codes = m; }).catch(function () { self.codes = {}; });
            },
            pad: function (x) { return ('0' + x).slice(-2); },
            genRange: function (a, b) { var r = []; for (var i = Number(a); i <= Number(b) && r.length < 99; i++) r.push(i); return r; },
            genCodes: function () {
                var g = this.gen, self = this, out = [];
                self.genRange(g.aFrom, g.aTo).forEach(function (a) { self.genRange(g.rFrom, g.rTo).forEach(function (r) {
                    if (g.skipOdd && r % 2 === 0) return;
                    self.genRange(g.lFrom, g.lTo).forEach(function (l) { self.genRange(g.pFrom, g.pTo).forEach(function (p) { if (out.length < 20000) out.push((g.prefix || '').toUpperCase() + [a, r, l, p].map(self.pad).join('-')); }); }); }); });
                return out;
            },
            genHas: function (c) { return !!(this.codes && this.codes[c]); },
            genExisting: function () { var self = this; return self.genCodes().filter(function (c) { return self.genHas(c); }).length; },
            genPreview: function () { var self = this, c = self.genCodes(), n = c.filter(function (x) { return !self.genHas(x); }), o = c.filter(function (x) { return self.genHas(x); }); return n.slice(0, 40).concat(o.slice(0, 8)); },
            genRun: function () {
                var self = this, g = self.gen, c = self.genCodes(), dup = self.genExisting(), make = c.length - dup;
                if (!g.zone) { oms.toast('เลือกโซนก่อน'); return; }
                if (!make) { oms.toast('ทุกตำแหน่งในช่วงนี้มีอยู่แล้ว'); return; }
                if (make > 5000) { oms.toast('สร้างได้ครั้งละไม่เกิน 5,000 ตำแหน่ง'); return; }
                oms.ask({ title: 'สร้าง ' + make.toLocaleString() + ' ตำแหน่งในโซน ' + g.zone + '?', message: dup ? 'มีอยู่แล้ว ' + dup + ' ช่อง ระบบจะข้ามไม่สร้างซ้ำ' : 'ตำแหน่งใหม่ทั้งหมดจะพร้อมใช้ทันที และพิมพ์ป้ายบาร์โค้ดได้', ok: 'สร้าง', cancel: 'ยกเลิก' })
                    .then(function (y) {
                        if (!y) return;
                        g.busy = true;
                        P.postJson('/Master/Locations/Generate', { zone: g.zone, aFrom: +g.aFrom, aTo: +g.aTo, rFrom: +g.rFrom, rTo: +g.rTo, lFrom: +g.lFrom, lTo: +g.lTo, pFrom: +g.pFrom, pTo: +g.pTo,
                            kind: g.kind, maxQty: toNum(g.maxQty), maxKg: toNum(g.maxKg), maxLpn: toNum(g.maxLpn), single: toBool(g.single), skipOdd: toBool(g.skipOdd), level1Floor: toBool(g.level1Floor), prefix: g.prefix || null })
                            .then(function (j) { g.open = false; self.codes = null; oms.toast('สร้างตำแหน่ง ' + j.created.toLocaleString() + ' ช่องในโซน ' + g.zone + ' แล้ว'); self.zone = g.zone; self.search(); })
                            .catch(function (e) { oms.toast(e.message); }).finally(function () { g.busy = false; });
                    });
            },
            bulkPost: function (body, msg) {
                var self = this;
                return P.postJson('/Master/Locations/Bulk', body).then(function (j) { oms.toast(msg + ' ' + j.changed + ' ตำแหน่งแล้ว'); self.sel = []; self.load(); })
                    .catch(function (e) { oms.toast(e.message); });
            },
            bulk: function (what) {
                var self = this, k = self.sel.length, ids = self.sel.slice();
                if (what === 'block') oms.ask({ title: 'บล็อก ' + k + ' ตำแหน่ง?', message: 'ห้ามเก็บและหยิบจนกว่าจะปลด ของที่อยู่ในช่องยังนับเป็นสต็อก แต่จัดสรรให้ออเดอร์ไม่ได้', ok: 'บล็อก', cancel: 'ยกเลิก', danger: true, input: { label: 'เหตุผล', min: 3 } })
                    .then(function (y) { if (y) self.bulkPost({ action: 'block', ids: ids, reason: typeof y === 'string' ? y : (y.value || y.input || '') }, 'บล็อก'); });
                else if (what === 'unblock') oms.ask({ title: 'ปลดบล็อก ' + k + ' ตำแหน่ง?', message: 'ตำแหน่งจะกลับมาเก็บและหยิบได้ทันที', ok: 'ปลดบล็อก', cancel: 'ยกเลิก' })
                    .then(function (y) { if (y) self.bulkPost({ action: 'unblock', ids: ids }, 'ปลดบล็อก'); });
                else if (what === 'cap') { self.cap = { open: true, maxQty: '', maxKg: '', maxLpn: '' }; }
                else oms.toast({ label: 'พิมพ์ป้ายบาร์โค้ด', count: 'สร้างรอบนับ' }[what] + ' จะเปิดใช้พร้อมหน้าพิมพ์ป้าย / รอบนับ');
            },
            capRun: function () {
                var self = this, c = self.cap;
                self.bulkPost({ action: 'cap', ids: self.sel.slice(), maxQty: toNum(c.maxQty), maxKg: toNum(c.maxKg), maxLpn: toNum(c.maxLpn) }, 'แก้ความจุ').then(function () { c.open = false; });
            },
        });
    };
})();
