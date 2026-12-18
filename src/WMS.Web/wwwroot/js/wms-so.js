// Outbound orders (new WMS shell): KPI strip by work stage, sortable list with row checkboxes +
// bulk bar, right pane / full form, batch allocation by criteria with a stock preview.
// Uses listPane from wms-master.js.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var fmt = function (n) { return n == null || n === '' ? '' : Number(n).toLocaleString('en-US', { maximumFractionDigits: 4 }); };
    var utc = function (d) { return new Date(/Z$|[+-]\d\d:\d\d$/.test(d) ? d : d + 'Z'); };
    var dt = function (d) { if (!d) return ''; var s = String(d).slice(0, 10); return s.slice(8, 10) + '/' + s.slice(5, 7) + '/' + s.slice(0, 4); };
    var when = function (d) { return d ? utc(d).toLocaleString('th-TH', { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' }) : ''; };
    var hm = function (d) { return d ? utc(d).toLocaleTimeString('th-TH', { hour: '2-digit', minute: '2-digit' }) : ''; };
    var dloc = function (d) { return d ? utc(d).toLocaleDateString('en-GB') : ''; };
    var typing = function (e) { var t = e.target; return t && (t.isContentEditable || /^(INPUT|SELECT|TEXTAREA)$/.test(t.tagName)); };

    var STATUS = {
        Draft: ['ร่าง', 'mute'], Open: ['รอจัดสรร', 'warn'], Allocating: ['จัดสรรไม่ครบ', 'warn'], Allocated: ['พร้อมหยิบ', 'info'],
        Picking: ['กำลังหยิบ', 'info'], Picked: ['รอแพ็ก', 'info'], PartiallyPicked: ['หยิบขาด · รอแพ็ก', 'warn'],
        Packed: ['รอส่ง', 'ok'], Shipped: ['ส่งแล้ว', 'ok'], Cancelled: ['ยกเลิก', 'mute']
    };
    var STAGES = { all: ['Open', 'Allocating', 'Allocated', 'Picking', 'Picked', 'PartiallyPicked', 'Packed'], alloc: ['Open', 'Allocating'], ready: ['Allocated'], pick: ['Picking'], pack: ['Picked', 'PartiallyPicked'], ship: ['Packed'] };
    var KEYS = [
        ['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิดออเดอร์'], ['Space', 'ติ๊กเลือกแถวนี้'], ['B', 'จัดสรรแบบกลุ่ม'], ['1..6', 'สลับขั้นงาน (การ์ดด้านบน)']]],
        ['รายการสินค้า', [['Space', 'กาง / หุบพาเลทที่จัดสรรของแถวที่เลือก'], ['Ctrl+Shift+↓', 'กาง / หุบทุกแถว']]],
        ['แผง', [['Ctrl+1..4', 'ไปที่กล่อง'], ['F11', 'เต็มจอ ↔ แผงข้าง'], ['Alt+←', 'ฟอร์มเต็ม: ปิดกลับไปหน้ารายการ'], ['Alt+↑ / Alt+↓', 'ออเดอร์ก่อนหน้า / ถัดไป'], ['Ctrl+Enter', 'ขั้นถัดไป (จัดสรร / สร้างใบหยิบ)'], ['Esc', 'ปิด']]],
        ['จัดสรรแบบกลุ่ม', [['Ctrl+Enter', 'จัดสรรตามพรีวิว'], ['Esc', 'ปิด']]]
    ];

    window.soPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.so.full', dataUrl: '/Outbound/Orders/Data', getUrl: '/Outbound/Orders/Get/', histUrl: '', saveUrl: '', histTab: -1 });
        var baseKey = base.listKey;
        return Object.assign(base, {
            cfg: cfg, stage: 'all', other: '', owner: '', channel: '', carrier: '', due: '', counts: {}, lq: '', aq: '', lineIdx: -1, lotPop: null, lx: {}, asel: {}, sx: {}, aBusy: false,
            FILTERS: ['q', 'owner', 'channel', 'carrier', 'due', 'other'],
            bt: { open: false, c: {}, p: null, slow: false, busy: false, t: 0, run: null, res: {}, timer: null, sel: false },
            init: function () {
                var self = this, u = new URLSearchParams(location.search);
                self.q = u.get('q') || ''; self.stage = u.get('stage') || 'all';
                P.keys = KEYS;
                P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.soNumber + ' (' + self.statusLabel(self.rec.head.status) + ')' } : null; };
                self.load().then(function () { if (u.get('id')) self.fetchRec(u.get('id')); if (u.get('batch')) self.openBatch(); });
                document.addEventListener('wms:rounds-done', function () { self.load(); if (self.open && self.rec) self.fetchRec(self.rec.head.id); });
            },
            params: function () {
                var p = { page: this.page, size: this.size, tab: this.stage };
                ['q', 'owner', 'channel', 'carrier', 'due'].forEach(function (k) { if (this[k]) p[k] = this[k]; }, this);
                return p;
            },
            // counts per DB status -> KPI card numbers
            cnt: function (s) { return this.counts[s] || 0; },
            kpi: function (k) { var self = this; return (STAGES[k] || []).reduce(function (a, s) { return a + self.cnt(s); }, 0); },
            setTab: function (k) { this.stage = k; this.other = STAGES[k] ? '' : k; this.clearSel(); this.search(); },
            clearAll: function () { this.stage = 'all'; this.clearFilters(); },
            statusLabel: function (s) { return (STATUS[s] || [s])[0]; },
            statusChip: function (s) { return (STATUS[s] || ['', 'mute'])[1]; },
            fmt: fmt, dloc: dloc, dt: function (d) { return /T/.test(String(d)) ? dloc(d) : dt(d); }, when: when, hm: hm,
            pct: function (a, b) { return b > 0 ? Math.min(100, Math.round(a / b * 100)) : 0; },
            sum: function (k) { return this.rows.reduce(function (a, r) { return a + (Number(r[k]) || 0); }, 0); },
            closed: function (r) { return /Shipped|Cancelled/.test(r.status || ''); },
            dueCls: function (r) {
                if (!r.shipByDeadline || this.closed(r)) return '';
                var h = (utc(r.shipByDeadline) - new Date()) / 36e5;
                return h < 0 ? 'late' : h < 24 ? 'soon' : '';
            },
            dueText: function (r) {
                if (!r.shipByDeadline) return '—';
                if (this.closed(r)) return dloc(r.shipByDeadline);
                var h = (utc(r.shipByDeadline) - new Date()) / 36e5;
                if (h < 0) return 'เลย ' + (h > -24 ? Math.ceil(-h) + ' ชม.' : Math.ceil(-h / 24) + ' วัน');
                if (h < 24) return 'อีก ' + Math.max(1, Math.floor(h)) + ' ชม.';
                return dloc(r.shipByDeadline) + ' ' + hm(r.shipByDeadline);
            },

            // ---------- pane ----------
            fromServer: function (j) { j.id = j.head.id; return j; },
            payload: function () { return {}; },
            afterOpen: function () { this.lq = ''; this.lineIdx = -1; this.lotPop = null; this.lx = {}; this.aq = ''; this.asel = {}; this.sx = {}; },
            loadHistory: function () { },
            validate: function () { return true; },
            save: function () { },
            add: function () { },
            tabs: function () { return ['หัวออเดอร์', 'รายการสินค้า', 'การจัดสรร', 'หยิบ / แพ็ก / ส่ง']; },
            subText: function () {
                var h = this.rec && this.rec.head; if (!h) return '';
                // the auto-created consignee of an OMS shop is often named "<channel> · <shop>": show each part once
                var seen = {}, out = [];
                [h.customerName, h.channelName || 'คีย์ในคลัง', h.shopName, h.warehouseCode].forEach(function (x) {
                    String(x || '').split(' · ').forEach(function (t) { t = t.trim(); if (t && !seen[t]) { seen[t] = 1; out.push(t); } });
                });
                return out.join(' · ');
            },
            footText: function () { var h = this.rec.head; return h.lineCount + ' รายการ · จัดสรร ' + this.pct(h.allocated, h.ordered) + '% · หยิบ ' + this.pct(h.picked, h.ordered) + '%'; },
            baseCodes: function () { var s = {}; (this.rec ? this.rec.lines : []).forEach(function (l) { s[l.baseUomCode] = 1; }); var k = Object.keys(s); return k.length === 1 ? k[0] : 'หน่วยฐาน'; },
            kitHead: function (i) { var v = this.viewLines(), l = v[i]; return !!(l && l.kitGroupNo) && (i === 0 || v[i - 1].kitGroupNo !== l.kitGroupNo); },
            viewLines: function () {
                var q = (this.lq || '').trim().toLowerCase();
                return q ? this.rec.lines.filter(function (l) { return (l.productCode + ' ' + l.productName).toLowerCase().indexOf(q) >= 0; }) : this.rec.lines;
            },
            shortLines: function () { if (this.rec.head.status === 'Open' || this.rec.head.status === 'Draft') return 0; return this.rec.lines.filter(function (l) { return l.allocated < l.ordered && l.picked < l.ordered; }).length; },
            lineLabel: function (l) {
                if (l.picked >= l.ordered) return 'หยิบครบ';
                if (l.allocated >= l.ordered) return 'จัดสรรครบ';
                if (l.free < l.ordered - l.allocated) return l.allocated > 0 ? 'ขาด ' + fmt(l.ordered - l.allocated - Math.max(0, l.free)) : 'สต็อกไม่พอ';
                return l.allocated > 0 ? 'จัดสรรบางส่วน' : 'รอจัดสรร';
            },
            lineChip: function (l) { return l.picked >= l.ordered || l.allocated >= l.ordered ? 'ok' : l.free < l.ordered - l.allocated ? 'error' : 'warn'; },
            // Lot match (order line criteria): columns = keys used on this order, in template order.
            lotKeys: function () {
                var o = ['ExpiryDate', 'ManufactureDate', 'SupplierLotNumber', 'Attr01', 'Attr02', 'Attr03', 'Attr04', 'Attr05', 'Attr06', 'Attr07', 'Attr08', 'Attr09', 'Attr10'];
                var L = (this.rec && this.rec.lotLabels) || {};
                return o.filter(function (k) { return L[k]; });
            },
            lotKeyName: function (k) { var m = /^Attr(\d+)$/.exec(k); return m ? 'LOT ' + (+m[1]) : { ExpiryDate: 'EXPIRY', ManufactureDate: 'MFG', SupplierLotNumber: 'SUPPLIER LOT' }[k] || k; },
            hasLot: function (l) { return l.lot && Object.keys(l.lot).length > 0; },
            lotText: function (l) {
                var L = this.rec.lotLabels || {}, lot = l.lot || {};
                return Object.keys(lot).map(function (k) { return (L[k] || k) + ' = ' + lot[k]; }).join(' · ');
            },
            lotVal: function (x, k) { return k === 'ExpiryDate' ? (x.expiryDate ? dloc(x.expiryDate) : '—') : (x[k.charAt(0).toLowerCase() + k.slice(1)] || '—'); },
            openLots: function (l, ev) {
                var self = this;
                if (this.lotPop && this.lotPop.line.id === l.id) { this.lotPop = null; return; }
                // Floats under the clicked figure (fixed, so no scroll box clips it), flips up near the bottom.
                var r = ev && ev.currentTarget ? ev.currentTarget.getBoundingClientRect() : { bottom: 200, top: 200, right: window.innerWidth - 40 };
                var w = Math.min(820, window.innerWidth - 40), below = window.innerHeight - r.bottom > 300;
                var pos = 'width:' + w + 'px;right:' + Math.max(20, window.innerWidth - r.right) + 'px;' + (below ? 'top:' + (r.bottom + 6) + 'px' : 'bottom:' + (window.innerHeight - r.top + 6) + 'px');
                this.lotPop = { line: l, rows: null, pos: pos };
                fetch('/Outbound/Orders/LotMatches/' + l.id, { headers: { Accept: 'application/json' } }).then(function (r) { return r.json(); })
                    .then(function (rows) { if (self.lotPop && self.lotPop.line.id === l.id) self.lotPop.rows = rows || []; },
                          function () { if (self.lotPop) self.lotPop.rows = []; });
            },
            // Allocations under each order line (one sub-row per stock row / LPN), expandable.
            allocsOf: function (l) { return (this.rec ? this.rec.allocations : []).filter(function (a) { return a.salesOrderLineId === l.id; }); },
            allocTag: function (l) {
                var a = this.allocsOf(l); if (!a.length) return '';
                var lpn = {}; a.forEach(function (x) { if (x.palletNumber) lpn[x.palletNumber] = 1; });
                var n = Object.keys(lpn).length;
                return n ? n + ' LPN' : a.length + ' ตำแหน่ง';
            },
            isLx: function (l) { return !!this.lx[l.id]; },
            togLx: function (l) { if (!this.allocsOf(l).length) return; var o = Object.assign({}, this.lx); if (o[l.id]) delete o[l.id]; else o[l.id] = 1; this.lx = o; },
            togAllLx: function () {
                var self = this, ls = (self.rec ? self.rec.lines : []).filter(function (l) { return self.allocsOf(l).length; });
                var all = ls.length && ls.every(function (l) { return self.lx[l.id]; }), o = {};
                if (!all) ls.forEach(function (l) { o[l.id] = 1; });
                self.lx = o;
            },
            allocNo: function (a) {
                var same = this.rec.allocations.filter(function (x) { return x.salesOrderLineId === a.salesOrderLineId; });
                return a.lineNumber + '.' + (same.indexOf(a) + 1);
            },
            // allocation tab: search by SKU / name, location, zone, LPN, lot (any part, case-insensitive)
            allocsF: function (l) {
                var q = (this.aq || '').trim().toLowerCase(), a = this.allocsOf(l);
                if (!q) return a;
                var lineHit = (l.productCode + ' ' + l.productName).toLowerCase().indexOf(q) >= 0;
                return lineHit ? a : a.filter(function (x) {
                    return [x.locationCode, x.zoneCode, x.palletNumber, x.lotNumber].some(function (v) { return v && String(v).toLowerCase().indexOf(q) >= 0; });
                });
            },
            allocLines: function () {
                var self = this; return (self.rec ? self.rec.lines : []).filter(function (l) { return self.allocsF(l).length; });
            },
            // flat row list for the allocation tab (one tbody each): h = line header, p = pack serials, a = allocation, s = its serials
            allocRows: function () {
                var self = this, r = [];
                self.allocLines().forEach(function (l) {
                    r.push({ k: 'h' + l.id, t: 'h', l: l });
                    if (self.sx['l' + l.id] && self.serPack(l).length) r.push({ k: 'p' + l.id, t: 'p', l: l });
                    self.allocsF(l).forEach(function (a) {
                        r.push({ k: 'a' + a.id, t: 'a', l: l, a: a });
                        if (self.sx[a.id] && self.serOf(a).length) r.push({ k: 's' + a.id, t: 's', l: l, a: a });
                    });
                });
                return r;
            },
            allocShown: function () { var self = this; return self.allocLines().reduce(function (n, l) { return n + self.allocsF(l).length; }, 0); },
            // ---- serials scanned for the order (read-only: scanning is at pick / pack station) ----
            serOf: function (a) { return (this.rec && this.rec.serials ? this.rec.serials : []).filter(function (x) { return x.allocationId === a.id; }); },
            // scanned at the pack station only (no LPN known): shown under the line
            serPack: function (l) { return (this.rec && this.rec.serials ? this.rec.serials : []).filter(function (x) { return !x.allocationId && x.salesOrderLineId === l.id; }); },
            serTip: function (list) { var t = list.slice(0, 30).map(function (x) { return x.serialNo; }).join('\n'); return list.length > 30 ? t + '\n… +' + (list.length - 30) : t; },
            serStage: function (x) { return { Picked: 'หยิบแล้ว', Packed: 'แพ็กแล้ว', Shipped: 'ส่งแล้ว' }[x.stage] || x.stage; },
            isSx: function (k) { return !!this.sx[k]; },
            togSx: function (k) { var o = Object.assign({}, this.sx); if (o[k]) delete o[k]; else o[k] = 1; this.sx = o; },
            // ---- delete allocations (tab 3): Active rows while the order has no pick task yet ----
            canDelAlloc: function () { return !!this.rec && /^(Allocating|Allocated)$/.test(this.rec.head.status); },
            aCan: function (a) { return this.canDelAlloc() && a.status === 'Active'; },
            isASel: function (a) { return !!this.asel[a.id]; },
            togASel: function (a) { if (!this.aCan(a)) return; var o = Object.assign({}, this.asel); if (o[a.id]) delete o[a.id]; else o[a.id] = 1; this.asel = o; },
            aSelIds: function () { var self = this; return (self.rec ? self.rec.allocations : []).filter(function (a) { return self.asel[a.id] && self.aCan(a); }).map(function (a) { return a.id; }); },
            aVisible: function () { var self = this, r = []; self.allocLines().forEach(function (l) { self.allocsF(l).forEach(function (a) { if (self.aCan(a)) r.push(a); }); }); return r; },
            aAllOn: function () { var self = this, v = self.aVisible(); return v.length > 0 && v.every(function (a) { return self.asel[a.id]; }); },
            togAAll: function () { var self = this, on = self.aAllOn(), o = Object.assign({}, self.asel); self.aVisible().forEach(function (a) { if (on) delete o[a.id]; else o[a.id] = 1; }); self.asel = o; },
            lineSelAll: function (l) { var self = this, v = self.allocsF(l).filter(function (a) { return self.aCan(a); }); return v.length > 0 && v.every(function (a) { return self.asel[a.id]; }); },
            togLineSel: function (l) { var self = this, on = self.lineSelAll(l), o = Object.assign({}, self.asel); self.allocsF(l).forEach(function (a) { if (!self.aCan(a)) return; if (on) delete o[a.id]; else o[a.id] = 1; }); self.asel = o; },
            delAllocs: function (list) {
                var self = this, rec = self.rec; if (!rec || self.aBusy) return;
                list = (list || []).filter(function (a) { return self.aCan(a); });
                if (!list.length) return;
                var qty = list.reduce(function (n, a) { return n + a.quantity; }, 0);
                var what = list.length === 1
                    ? list[0].productCode + ' · ' + list[0].locationCode + (list[0].palletNumber ? ' · ' + list[0].palletNumber : '') + ' · ' + fmt(qty)
                    : list.length + ' รายการ · รวม ' + fmt(qty);
                oms.ask({ title: 'ลบการจัดสรร?', message: what + '\nสต็อกจะถูกปลดล็อกกลับเป็นว่าง และสถานะออเดอร์คำนวณใหม่ตามที่เหลือ',
                    ok: 'ลบการจัดสรร', cancel: 'ไม่ใช่ตอนนี้', danger: true,
                    input: { label: 'เหตุผล (ไม่บังคับ)', placeholder: 'เช่น ลูกค้าขอเปลี่ยน lot', maxLength: 500 } }).then(function (why) {
                    if (why === null || why === false) return;
                    self.aBusy = true;
                    P.postJson('/Outbound/Orders/ReleaseAllocations', { id: rec.head.id, allocationIds: list.map(function (a) { return a.id; }), reason: why || null })
                        .then(function (j) {
                            oms.toast(rec.head.soNumber + ' · ลบการจัดสรร ' + j.released + ' รายการ (' + fmt(j.quantity) + ') · ' + ({ Allocated: 'จัดสรรครบ', Allocating: 'จัดสรรไม่ครบ', Open: 'รอจัดสรร' }[j.status] || j.status));
                            self.asel = {}; self.load(rec.head.id); return self.fetchRec(rec.head.id);
                        }).catch(function (e) { oms.toast(e.message); }).finally(function () { self.aBusy = false; });
                });
            },
            delSel: function () { var self = this, ids = self.aSelIds(); self.delAllocs(self.rec.allocations.filter(function (a) { return ids.indexOf(a.id) >= 0; })); },
            docCount: function (k) { return this.rec.docs.filter(function (d) { return d.kind === k; }).length; },
            docKind: function (k) { return { pick: 'ใบหยิบ', pack: 'แพ็ก', ship: 'จัดส่ง' }[k] || k; },
            payText: function () { var r = this.rec; if (!r.paymentMethod) return '—'; return r.paymentMethod + (r.codAmount ? ' · COD ' + fmt(r.codAmount) + ' ฿' : ''); },
            stack: function (kind, pct, tone, extra) { return window.QmsStacks ? QmsStacks.svg(kind, Math.max(0, Math.min(100, pct)), tone, extra || 0) : ''; },
            flow: function () {
                var st = this.rec.head.status, order = ['Open', 'Allocated', 'Picking', 'Packed', 'Shipped'];
                var at = { Draft: -1, Open: 0, Allocating: 0, Allocated: 1, Picking: 2, Picked: 3, PartiallyPicked: 3, Packed: 4, Shipped: 5, Cancelled: -2 }[st];
                var steps = [
                    ['open', 'ti-file-text', 'รับออเดอร์', 'Open'], ['alloc', 'ti-stack-2', 'จัดสรรสต็อก', 'Allocate'], ['pick', 'ti-hand-grab', 'หยิบ', 'Pick'],
                    ['pack', 'ti-package', 'แพ็ก', 'Pack'], ['ship', 'ti-truck-delivery', 'ส่ง', 'Ship']];
                return steps.map(function (s, i) { return { k: s[0], icon: s[1], label: s[2], sub: s[3], state: at === -2 ? 'off' : i < at ? 'done' : i === at ? 'now' : '' }; });
                void order;
            },
            canAlloc: function () { return /^(Open|Allocating)$/.test(this.rec.head.status); },
            canPick: function () { return this.rec.head.status === 'Allocated'; },
            canShip: function () { return this.rec.head.status === 'Packed'; },
            sd: { open: false, ids: [], no: '', method: 'pickup', receiver: '', note: '', busy: false },
            shipMethods: [['pickup', 'ลูกค้ามารับเอง', 'ที่หน้าคลัง'], ['counter', 'ขนส่งมารับที่คลัง', 'ไม่ได้สแกนขึ้นรอบรถ'], ['own', 'ส่งเอง', 'รถ/พนักงานของเรา ไม่เปิดรอบรถ'], ['other', 'อื่น ๆ', 'ระบุในหมายเหตุ']],
            openShip: function (ids) {
                if (!ids.length) return;
                var r = this.rec && this.rec.head && ids.length === 1 && this.rec.head.id === ids[0] ? this.rec.head : null;
                this.sd = { open: true, ids: ids, no: r ? r.soNumber : '', method: 'pickup', receiver: '', note: '', busy: false };
            },
            shipRun: function () {
                var self = this, d = self.sd; if (d.busy || !d.method) return;
                if (d.method === 'other' && !d.note.trim()) { oms.toast('ระบุหมายเหตุสำหรับวิธี "อื่น ๆ"'); return; }
                d.busy = true; self.bulkBusy = true;
                P.postJson('/Outbound/Orders/ShipDirect', { ids: d.ids, method: d.method, receiver: d.receiver, note: d.note }).then(function (j) {
                    var bad = (j.results || []).filter(function (r) { return !r.ok; });
                    self.sd.open = false;
                    if (d.ids.length === 1) oms.toast(((j.results || [])[0] || {}).message || 'เสร็จแล้ว');
                    else oms.toast('ส่งมอบแล้ว ' + j.ok + ' ออเดอร์' + (bad.length ? ' · ไม่สำเร็จ ' + bad.length : ''));
                    self.bulkFail = bad.map(function (r) { var x = self.rows.find(function (w) { return w.id === r.id; }); return { no: x ? x.soNumber : '', msg: r.message }; });
                    self.sel = bad.map(function (r) { return r.id; });
                    var cur = self.rec && self.rec.head && self.rec.head.id;
                    self.load(); if (cur && self.open) self.fetchRec(cur);
                }).catch(function (e) { oms.toast(e.message); }).finally(function () { self.sd.busy = false; self.bulkBusy = false; });
            },
            canCancel: function () { return /^(Draft|Open|Allocating|Allocated)$/.test(this.rec.head.status); },
            one: function (kind) {
                var self = this, id = self.rec.head.id, no = self.rec.head.soNumber;
                var o = {
                    alloc: { url: 'Allocate', title: 'จัดสรรสต็อก ' + no + '?', message: 'ล็อกสต็อกตามนโยบายของ Storer (FIFO / FEFO) ถ้าสต็อกไม่พอจะจัดสรรเท่าที่มี', ok: 'จัดสรร' },
                    pick: { url: 'GeneratePick', title: 'สร้างใบหยิบ ' + no + '?', message: 'สร้างใบหยิบจากสต็อกที่จัดสรรไว้ ออเดอร์จะเปลี่ยนเป็น "กำลังหยิบ"', ok: 'สร้างใบหยิบ' },
                    cancel: { url: 'Cancel', title: 'ยกเลิกออเดอร์ ' + no + '?', message: 'สต็อกที่จัดสรรไว้จะถูกคืนทั้งหมด ยกเลิกแล้วย้อนกลับไม่ได้', ok: 'ยกเลิกออเดอร์', danger: true }
                }[kind];
                oms.ask({ title: o.title, message: o.message, ok: o.ok, cancel: 'ไม่ใช่ตอนนี้', danger: !!o.danger }).then(function (y) {
                    if (!y) return;
                    self.bulkBusy = true;
                    P.postJson('/Outbound/Orders/' + o.url, { ids: [id] }).then(function (j) {
                        var r = (j.results || [])[0] || {};
                        oms.toast(r.ok ? no + ' · ' + r.message : r.message || 'ไม่สำเร็จ');
                        self.load(id); return self.fetchRec(id);
                    }).catch(function (e) { oms.toast(e.message); }).finally(function () { self.bulkBusy = false; });
                });
            },

            // ---------- bulk bar ----------
            // Selected orders = a server round too (same monitor + background rule as the batch dialog).
            bulkAllocate: function () {
                var self = this, n = self.sel.length;
                oms.ask({ title: 'จัดสรรสต็อก ' + n + ' ออเดอร์?', message: 'ทำเป็นรอบจัดสรรบนเซิร์ฟเวอร์ ตามลำดับวันที่สั่ง (FIFO) และค่าตั้ง "จองเท่าที่มี / เฉพาะที่ได้ครบ" ของแต่ละร้าน ออเดอร์ที่ไม่ได้รอจัดสรรจะถูกข้าม' + (n > self.cfg.live ? '\nเกิน ' + self.cfg.live + ' ใบ จะทำเป็นงานเบื้องหลัง ดูความคืบหน้าที่หน้ารอบจัดสรร' : ''), ok: 'จัดสรร', cancel: 'ไม่ใช่ตอนนี้' }).then(function (y) {
                    if (y) self.startRound({ ids: self.sel.slice(), order: 'fifo', fullMode: 'config' }, false);
                });
            },
            bulkPick: function () { this.bulkRun({ url: '/Outbound/Orders/GeneratePick', title: 'สร้างใบหยิบ ' + this.sel.length + ' ออเดอร์?', message: 'สร้างใบหยิบให้ออเดอร์ที่จัดสรรครบแล้ว ใบอื่นจะแจ้งว่าข้าม', ok: 'สร้างใบหยิบ', done: 'สร้างใบหยิบแล้ว' }); },
            bulkCancel: function () { this.bulkRun({ url: '/Outbound/Orders/Cancel', title: 'ยกเลิก ' + this.sel.length + ' ออเดอร์?', message: 'สต็อกที่จัดสรรไว้จะถูกคืน ออเดอร์ที่เริ่มหยิบแล้วยกเลิกไม่ได้ ยกเลิกแล้วย้อนกลับไม่ได้', ok: 'ยกเลิกออเดอร์', danger: true, done: 'ยกเลิกแล้ว' }); },
            showFail: function () {
                oms.ask({ title: 'ไม่สำเร็จ ' + this.bulkFail.length + ' ออเดอร์', message: this.bulkFail.map(function (f) { return (f.no ? f.no + ': ' : '') + f.msg; }).join('\n'), ok: 'รับทราบ', cancel: 'ปิด' });
            },

            // ---------- batch allocation (server rounds) ----------
            // Every run is a round on the server (AllocationRounds). Up to cfg.live orders the dialog stays
            // open and polls the round; more than that closes the dialog with a link to the Rounds page.
            strats: null,
            shopsOf: function (ch) { return (this.cfg.shops || []).filter(function (s) { return !ch || s.code === ch; }); },
            openBatch: function () {
                var self = this;
                self.stopPoll();
                self.bt.c = { ownerId: self.owner, channel: self.channel, carrier: self.carrier, shopId: '', province: '', shipByUntil: '', orderType: '', sku: '', minPriority: '', overdueOnly: false, order: 'fifo', fullMode: 'config', strategy: '' };
                if (!self.strats) P.getJson('/Outbound/Strategies/Options?kind=alloc').then(function (a) { self.strats = a; }).catch(function () { });
                self.bt.p = null; self.bt.run = null; self.bt.res = {}; self.bt.open = true; self.preview();
            },
            critBody: function () {
                var c = this.bt.c;
                if (c.shopId && !this.shopsOf(c.channel).some(function (s) { return s.id === c.shopId; })) c.shopId = '';
                return {
                    ownerId: c.ownerId || null, channel: c.channel || null, carrier: c.carrier || null, shopId: c.shopId || null, province: c.province || null,
                    shipByUntil: c.shipByUntil ? new Date(c.shipByUntil).toISOString() : null, overdueOnly: !!c.overdueOnly,
                    orderType: c.orderType || null, sku: c.sku || null, minPriority: c.minPriority ? Number(c.minPriority) : null, order: c.order, fullMode: c.fullMode,
                    strategyId: c.strategy || null
                };
            },
            preview: function () {
                var self = this, t = ++self.bt.t, body = self.critBody();
                body.fullOnly = body.fullMode === 'full';
                var p = P.postJson('/Outbound/Orders/BatchPreview', body);
                P.slow(p, function (v) { if (t === self.bt.t) self.bt.slow = v; });
                p.then(function (j) { if (t === self.bt.t) self.bt.p = j; }).catch(function (e) { oms.toast(e.message); });
            },
            targets: function () { return this.bt.p ? this.bt.p.rows : []; },
            runBatch: function () {
                var self = this;
                if (!self.targets().length || self.bt.busy) return;
                self.startRound(self.critBody(), true);
            },
            // Creates the round; small ones are watched live in the dialog, big ones go to the background.
            startRound: function (body, inDialog) {
                var self = this;
                self.bt.busy = true;
                return P.postJson('/Outbound/Orders/Rounds/Create', body).then(function (j) {
                    if (!j.total) { oms.toast(j.no + ' · ไม่มีออเดอร์ที่ตรงเงื่อนไข'); return; }
                    if (!j.live) {
                        if (inDialog) self.closeBatch();
                        self.sel = [];
                        oms.toast(j.no + ' · ' + j.total.toLocaleString() + ' ออเดอร์ (เกิน ' + j.threshold + ' ใบ) ทำเป็นงานเบื้องหลัง', { href: '/Outbound/Orders/Rounds?id=' + j.id, link: 'ดูรอบนี้' });
                        if (window.wmsRunPill) window.wmsRunPill.kick();
                        return;
                    }
                    if (!inDialog) { self.sel = []; self.bt.p = null; self.bt.c = {}; self.bt.open = true; self.bt.sel = true; }
                    self.bt.res = {};
                    self.bt.run = { id: j.id, no: j.no, total: j.total, done: 0, ok: 0, part: 0, fail: 0, skip: 0, cur: '', status: 'Queued', stopRequested: false, finished: false, sec: 0 };
                    if (window.wmsRunPill) window.wmsRunPill.kick();
                    self.poll();
                }).catch(function (e) { oms.toast(e.message); }).finally(function () { self.bt.busy = false; });
            },
            poll: function () {
                var self = this, run = self.bt.run;
                if (!run) return;
                P.getJson('/Outbound/Orders/Rounds/Get/' + run.id).then(function (j) {
                    if (!self.bt.run || self.bt.run.id !== run.id) return;
                    var h = j.head, r = self.bt.run;
                    ['total', 'done', 'ok', 'part', 'fail', 'skip', 'cur', 'status', 'stopRequested', 'sec'].forEach(function (k) { r[k] = h[k]; });
                    var res = {}, rows = [];
                    (j.lines || []).forEach(function (l) {
                        if (l.result !== 'queued' && l.result !== 'now') res[l.id] = { k: l.result, m: l.message };
                        rows.push({ id: l.id, soNumber: l.soNumber, customerName: l.customerName, channelName: l.channelName, shipByDeadline: l.shipByDeadline, need: l.need, fullOnly: l.fullOnly, outcome: 'queued' });
                    });
                    self.bt.res = res;
                    if (self.bt.sel || !self.bt.p) self.bt.p = { orders: rows.length, lines: 0, qty: rows.reduce(function (a, x) { return a + x.need; }, 0), full: '—', partial: '—', none: '—', rows: rows };
                    if (h.cur) self.$nextTick(function () { var el = document.querySelector('.bt-g tr.cur'); if (el) el.scrollIntoView({ block: 'nearest' }); });
                    r.finished = /^(Done|Stopped|Failed)$/.test(h.status);
                    if (r.finished) {
                        self.load();
                        oms.toast(h.no + ' · ' + (h.status === 'Stopped' ? 'หยุดแล้ว · ' : '') + 'จัดสรรแล้ว ' + (h.ok + h.part) + ' ออเดอร์' + (h.fail ? ' · ไม่สำเร็จ ' + h.fail : '') + (h.skip ? ' · ข้าม ' + h.skip : ''));
                        return;
                    }
                    self.bt.timer = setTimeout(function () { self.poll(); }, 1000);
                }).catch(function () { self.bt.timer = setTimeout(function () { self.poll(); }, 3000); });
            },
            stopPoll: function () { if (this.bt.timer) clearTimeout(this.bt.timer); this.bt.timer = null; },
            stopRun: function () {
                var self = this, r = self.bt.run;
                if (!r) return;
                P.postJson('/Outbound/Orders/Rounds/Stop/' + r.id, {}).then(function (j) { r.stopRequested = true; oms.toast(j.message); }).catch(function (e) { oms.toast(e.message); });
            },
            saveAsRule: function () {
                try { sessionStorage.setItem('wms.alloc.rule.draft', JSON.stringify(this.critBody())); } catch (e) { void e; }
                location.href = '/Outbound/Orders/Rules?new=1';
            },
            runPct: function () { var r = this.bt.run; return r ? Math.round(r.done * 100 / Math.max(1, r.total)) : 0; },
            runRes: function (id) { return this.bt.run ? this.bt.res[id] : null; },
            runLeft: function () {
                var r = this.bt.run; if (!r || !r.done || r.finished || !r.sec) return '';
                var s = Math.round(r.sec / r.done * (r.total - r.done));
                return s < 60 ? 'เหลืออีกราว ' + s + ' วินาที' : 'เหลืออีกราว ' + Math.ceil(s / 60) + ' นาที';
            },
            closeBatch: function () {
                var r = this.bt.run;
                if (r && !r.finished) oms.toast(r.no + ' · ทำต่อเบื้องหลัง', { href: '/Outbound/Orders/Rounds?id=' + r.id, link: 'ดูรอบนี้' });
                this.stopPoll(); this.bt.open = false; this.bt.run = null; this.bt.sel = false;
            },
            batchKey: function (e) {
                if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); this.closeBatch(); }
                else if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) { e.preventDefault(); e.stopPropagation(); if (!this.bt.run) this.runBatch(); }
            },
            listKey: function (e) {
                if (this.bt.open) return;
                if (this.open && e.key === 'Enter' && (e.ctrlKey || e.metaKey) && this.rec) {
                    e.preventDefault();
                    if (this.canPick()) this.one('pick'); else if (this.canAlloc()) this.one('alloc');
                    return;
                }
                if (this.open && this.rec && this.tab === 1 && !typing(e)) {
                    if (e.key === 'ArrowDown' && e.ctrlKey && e.shiftKey) { e.preventDefault(); this.togAllLx(); return; }
                    if (e.key === ' ' && !e.ctrlKey && !e.metaKey && !e.altKey && this.lineIdx >= 0) {
                        var vl = this.viewLines()[this.lineIdx]; if (vl) { e.preventDefault(); this.togLx(vl); return; }
                    }
                }
                if (!this.open && !typing(e) && !e.ctrlKey && !e.metaKey && !e.altKey) {
                    if (e.key === 'b' || e.key === 'B') { e.preventDefault(); this.openBatch(); return; }
                    if (e.key === ' ' && this.selIdx >= 0 && this.rows[this.selIdx]) { e.preventDefault(); var r = this.rows[this.selIdx]; this.toggleSel(r.id, !this.isSel(r.id)); return; }
                    var n = '123456'.indexOf(e.key);
                    if (n >= 0) { e.preventDefault(); this.setTab(['all', 'alloc', 'ready', 'pick', 'pack', 'ship'][n]); return; }
                }
                baseKey.call(this, e);
            }
        });
    };
})();
