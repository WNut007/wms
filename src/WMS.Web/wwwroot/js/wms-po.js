// PO document page (approved mockups 26 / 27 / 27b): list -> pane, header, OMS-style line grid
// with a scan / entry row + F2 product search, ordered / received / remaining in base and Pack
// Key units, linked receipts, QMS-style KPI tiles. Uses listPane from wms-master.js.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var EMPTY = '00000000-0000-0000-0000-000000000000';
    var num = function (v) { if (v === '' || v == null) return null; var n = Number(String(v).replace(/,/g, '')); return isNaN(n) ? NaN : n; };
    var str = function (v) { return v == null ? '' : String(v); };
    var nul = function (v) { return v === '' || v == null ? null : v; };
    var fmt = function (n) { return n == null || n === '' ? '' : Number(n).toLocaleString('en-US', { maximumFractionDigits: 4 }); };
    var day = function (d) { return d ? String(d).slice(0, 10) : ''; };
    var dmy = function (d) { if (!d) return ''; var s = day(d); return s.slice(8, 10) + '/' + s.slice(5, 7) + '/' + s.slice(0, 4); };
    var when = function (d) { if (!d) return ''; var x = new Date(/Z$|[+-]\d\d:\d\d$/.test(d) ? d : d + 'Z'); return x.toLocaleString('th-TH', { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' }); };
    var r4 = function (n) { return Math.round(n * 10000) / 10000; };
    var typing = function (e) { var t = e.target; return t && (t.isContentEditable || /^(INPUT|SELECT|TEXTAREA)$/.test(t.tagName)); };
    var today = function () { return new Date().toISOString().slice(0, 10); };

    var STATUS = {
        Draft: ['ร่าง', 'mute'], Open: ['เปิด · รอรับ', 'info'], Receiving: ['รับบางส่วน', 'warn'], Closed: ['รับครบ', 'ok'],
        ShortClosed: ['ปิดแบบขาด', 'mute'], Cancelled: ['ยกเลิก', 'mute']
    };
    var GR = { Draft: ['ร่าง', 'mute'], Posted: ['รับเข้าแล้ว', 'ok'], Cancelled: ['ยกเลิก', 'mute'] };

    var KEYS = [
        ['แผง', [['Ctrl+1..4', 'ไปที่กล่อง'], ['F11', 'เต็มจอ ↔ แผงข้าง'], ['Alt+←', 'ฟอร์มเต็ม: ปิดกลับไปหน้ารายการ'], ['Alt+↑ / Alt+↓', 'PO ก่อนหน้า / ถัดไป'], ['Esc', 'ปิด (ถามก่อนถ้ายังไม่บันทึก)']]],
        ['บันทึก', [['Ctrl+S', 'บันทึก'], ['Ctrl+Enter', 'ยืนยัน PO / รับสินค้าตาม PO นี้']]],
        ['รายการสั่งซื้อ', [['สแกน + Enter', 'บาร์โค้ด / SKU'], ['F2', 'ค้นหา SKU'], ['Enter ในช่องจำนวน', 'เพิ่มรายการ'], ['Delete', 'ลบรายการที่เลือก (ถามก่อน)']]],
        ['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิด PO'], ['N', 'สร้าง PO ใหม่'], ['I', 'นำเข้า PO จาก Excel']]],
        ['นำเข้า Excel', [['Ctrl+Enter', 'นำเข้า PO ที่ผ่านการตรวจ'], ['Esc', 'ปิด']]]
    ];

    window.poPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.po.full', dataUrl: '/Inbound/PurchaseOrders/Data', getUrl: '/Inbound/PurchaseOrders/Get/', histUrl: '/Inbound/PurchaseOrders/History/', saveUrl: '/Inbound/PurchaseOrders/Save', histTab: 3 });
        if (localStorage.getItem('wms.po.full') === null) base.full = true;
        var baseDirty = base.dirty, baseKey = base.listKey;
        return Object.assign(base, P.skuAc({
            url: function (q) { return this.productsUrl(q, 30); },
            rows: function (j) { this.mergeUnits(j.units); return j.rows; },
            ready: function () { return this.canPick(); },
            pick: 'pickOne', code: function (r) { return r.code; }, name: function (r) { return r.name; },
            cols: [
                { h: 'รหัสสินค้า', f: function (r) { return r.code; }, cls: 'mono' },
                { h: 'ชื่อสินค้า', f: function (r) { return r.name; } },
                { h: 'บาร์โค้ด', f: function (r) { return r.matchedBarcode || r.barcode; }, cls: 'mono dim' },
                { h: 'Pack Key', f: function (r) { return r.packKeyCode; }, cls: 'mono' },
                { h: 'หน่วย', f: function (r) { return this.unitsText(r.productId, r.baseUomCode); } }
            ]
        }), {
            cfg: cfg, owner: '', supplier: '', wh: '', source: '', counts: {}, units: {}, receipts: [], lq: '', onlyOpen: false, lineIdx: -1, acting: false,
            ent: { scan: '', pick: null, qty: '', uomId: '' },
            pk: { open: false, q: '', rows: [], idx: 0, loading: false, slow: false },
            unlinked: [],
            imp: { open: false, step: 1, confirm: false, replace: false, busy: false, slow: false, res: null, done: null, drag: false, err: '' },
            init: function () {
                var self = this, u = new URLSearchParams(location.search);
                self.q = u.get('q') || ''; self.status = u.get('status') || 'Pending';
                P.keys = KEYS;
                P.ctx = function () {
                    if (!self.open || !self.rec) return null;
                    return self.isNew ? { rec: 'PO ใหม่', isNew: true } : { rec: self.rec.poNumber + ' (' + self.statusLabel(self.rec.status) + ')' };
                };
                P.histSkip = { PurchaseOrderId: 1, UomId: 1, ProductId: 1, LineNumber: 1 };
                P.histResolve = function (f, v) {
                    if (/At$/.test(f) && v) return when(v);
                    if (/Date$|Expiry$/.test(f) && v) return dmy(v);
                    if (f === 'WarehouseId') { var w = self.find(self.cfg.warehouses, v); return w && w.code; }
                    if (f === 'OwnerId') { var o = self.find(self.cfg.owners, v); return o && o.code; }
                    if (f === 'SupplierId') { var s = self.find(self.cfg.suppliers, v); return s && s.code; }
                    if (f === 'Status') return STATUS[v] ? STATUS[v][0] : ({ Open: 'รอรับ', PartiallyReceived: 'บางส่วน', Closed: 'ครบ', Cancelled: 'ยกเลิก' })[v];
                    if (f === 'OrderUomId') { var c = null; Object.keys(self.units).some(function (k) { var x = self.units[k].find(function (q) { return q.uomId.toUpperCase() === String(v).toUpperCase(); }); if (x) c = x.code; return !!x; }); return c; }
                    if (/^-?\d+\.\d+$/.test(String(v))) return fmt(v);
                    return null;
                };
                self.load().then(function () { if (u.get('id')) self.fetchRec(u.get('id')); else if (u.get('new')) self.add(); });
            },
            params: function () {
                var p = { page: this.page, size: this.size };
                if (this.q) p.q = this.q; if (this.status) p.status = this.status; if (this.owner) p.owner = this.owner;
                if (this.supplier) p.supplier = this.supplier; if (this.wh) p.wh = this.wh; if (this.source) p.source = this.source;
                return p;
            },
            load: function (keepId) {
                var self = this;
                self.loading = true;
                var p = P.getJson('/Inbound/PurchaseOrders/Data?' + new URLSearchParams(self.params()).toString());
                P.slow(p, function (v) { self.slowList = v; });
                return p.then(function (j) {
                    self.rows = j.items || []; self.total = j.total || 0; self.pages = Math.max(1, j.totalPages || 1);
                    var c = {}; (j.counts || []).forEach(function (x) { c[x.status] = x.count; }); self.counts = c;
                    var id = keepId || (self.rec && self.rec.id);
                    var i = id ? self.rows.findIndex(function (r) { return r.id === id; }) : -1;
                    self.selIdx = i >= 0 ? i : (self.selIdx >= self.rows.length ? self.rows.length - 1 : self.selIdx);
                }).catch(function (e) { oms.toast(e.message); }).finally(function () { self.loading = false; });
            },
            countAll: function () { var c = this.counts; return Object.keys(c).reduce(function (a, k) { return a + c[k]; }, 0); },
            exportUrl: function () { var p = this.params(); delete p.page; delete p.size; return '/Inbound/PurchaseOrders/Export?' + new URLSearchParams(p).toString(); },
            tabs: function () { return this.isNew ? ['หัว PO', 'รายการ'] : ['หัว PO', 'รายการ', 'ใบรับ', 'ประวัติ']; },
            find: function (list, id) { return list.find(function (x) { return id && x.id.toUpperCase() === String(id).toUpperCase(); }); },
            ownerOf: function (id) { return this.find(this.cfg.owners, id); },
            statusLabel: function (s) { return (STATUS[s] || [s])[0]; },
            statusChip: function (s) { return (STATUS[s] || [s, 'mute'])[1]; },
            grLabel: function (s) { return (GR[s] || [s])[0]; },
            grChip: function (s) { return (GR[s] || [s, 'mute'])[1]; },
            pct: function (a, b) { return b > 0 ? Math.min(100, Math.round(a / b * 100)) : 0; },
            stack: function (kind, pct, tone, extra) { return window.QmsStacks ? QmsStacks.svg(kind, Math.max(0, Math.min(100, pct)), tone, extra || 0) : ''; },
            fmt: fmt, dmy: dmy, when: when,
            editable: function () { return !!this.rec && (this.rec.status === 'Draft' || this.rec.status === 'Open'); },
            hasReceived: function () { return !!this.rec && this.rec.lines.some(function (l) { return l.receivedQuantity > 0; }); },
            dirty: function () { return this.editable() && baseDirty.call(this); },

            // ---------- record ----------
            fromServer: function (j) {
                var d = j.doc, self = this;
                self.units = {};
                (j.units || []).forEach(function (u) { (self.units[u.productId] = self.units[u.productId] || []).push(u); });
                self.receipts = j.receipts || [];
                return {
                    id: d.id, poNumber: d.poNumber, status: d.status, ownerId: str(d.ownerId), supplierId: str(d.supplierId), warehouseId: str(d.warehouseId),
                    orderDate: day(d.orderDate), expectedDate: day(d.expectedDate), externalRef: str(d.externalRef), source: d.source, sourceRef: d.sourceRef,
                    overReceivePct: String(d.overReceivePct || 0), notes: str(d.notes), closeReason: d.closeReason, createdByName: d.createdByName, createdAt: d.createdAt,
                    lines: (d.lines || []).map(function (l) {
                        return {
                            id: l.id, key: l.id, productId: l.productId, productCode: l.productCode, productName: l.productName, packKeyCode: l.packKeyCode,
                            baseUomCode: l.baseUomCode, orderUomId: str(l.orderUomId || l.uomId), orderQuantity: String(l.orderQuantity != null ? l.orderQuantity : l.expectedQuantity),
                            expectedQuantity: l.expectedQuantity, receivedQuantity: l.receivedQuantity, status: l.status, expectedLot: l.expectedLot, expectedExpiry: l.expectedExpiry,
                            kitProductId: l.kitProductId || null, kitCode: l.kitCode, kitName: l.kitName, kitGroupNo: l.kitGroupNo || null, kitQuantity: l.kitQuantity, qtyPerKit: l.qtyPerKit
                        };
                    })
                };
            },
            afterOpen: function () {
                var self = this;
                self.lineIdx = -1; self.lq = ''; self.onlyOpen = false; self.resetEnt(); self.unlinked = [];
                if (self.rec && self.rec.id && ['Open', 'Receiving'].includes(self.rec.status)) {
                    var id = self.rec.id;
                    P.getJson('/Inbound/PurchaseOrders/Unlinked/' + id).then(function (rows) { if (self.rec && self.rec.id === id) self.unlinked = rows; }).catch(function () { });
                }
            },
            hintText: function () {
                var u = this.unlinked, r = this.rec, o = this.ownerOf(r.ownerId), w = this.find(this.cfg.warehouses, r.warehouseId);
                var first = u[0];
                return 'มีใบรับไม่มี PO ของ <b>' + P.esc((o ? o.code : '') + ' · ' + (w ? w.code : '')) + '</b> ที่ยังไม่ผูก <b>' + u.length + ' ใบ</b> (' +
                    P.esc(first.receivingNumber + (first.summary ? ' · ' + first.summary : '')) + (u.length > 1 ? ' · อีก ' + (u.length - 1) + ' ใบ' : '') + ') ซึ่งมี SKU ตรงกับ PO นี้';
            },
            linkHere: function () {
                var self = this, g = self.unlinked[0];
                if (!g) return;
                self.guard().then(function (y) { if (y) location.href = '/Inbound/Receipts?id=' + g.id + '&link=' + self.rec.id; });
            },

            // ---------- Excel import (mockups 31 / 32) ----------
            openImport: function () {
                var m = this.imp;
                m.open = true; m.step = 1; m.res = null; m.done = null; m.err = ''; m.busy = false; m.drag = false;
            },
            impPick: function (ev) { var f = ev.target.files && ev.target.files[0]; ev.target.value = ''; if (f) this.impCheck(f); },
            impDrop: function (ev) { this.imp.drag = false; var f = ev.dataTransfer && ev.dataTransfer.files[0]; if (f) this.impCheck(f); },
            impCheck: function (file) {
                var self = this, m = self.imp;
                if (m.busy) return;
                if (!/\.(xlsx|csv)$/i.test(file.name)) { m.err = 'รองรับเฉพาะ .xlsx หรือ .csv'; return; }
                var fd = new FormData();
                fd.append('file', file);
                m.busy = true; m.err = '';
                var pr = fetch('/Inbound/PurchaseOrders/ImportCheck?' + new URLSearchParams({ confirm: m.confirm, replace: m.replace }).toString(),
                    { method: 'POST', headers: { RequestVerificationToken: P.csrf() }, body: fd })
                    .then(function (r) { return r.json().catch(function () { return {}; }).then(function (j) { if (!r.ok) throw new Error(j.error || 'ตรวจไฟล์ไม่สำเร็จ (' + r.status + ')'); return j; }); });
                P.slow(pr, function (v) { m.slow = v; });
                pr.then(function (j) { m.res = j; m.step = 2; })
                    .catch(function (e) { m.err = e.message; }).finally(function () { m.busy = false; });
            },
            impCount: function (k) { return this.imp.res ? this.imp.res.pos.filter(function (p) { return p.result === k; }).length : 0; },
            impLinesOf: function (k) { return this.imp.res ? this.imp.res.pos.filter(function (p) { return p.result === k; }).reduce(function (a, p) { return a + p.lines; }, 0) : 0; },
            impChip: function (k) { return ({ ok: ['ok', 'ผ่าน'], warn: ['warn', 'มีข้อสังเกต'], error: ['error', 'ผิด'], skip: ['mute', 'ข้าม'] })[k] || ['mute', k]; },
            impApply: function () {
                var self = this, m = self.imp;
                if (m.busy || !m.res || !m.res.importPos) return;
                m.busy = true; m.err = '';
                P.postJson('/Inbound/PurchaseOrders/ImportApply', { token: m.res.token, confirm: m.confirm }).then(function (j) {
                    m.done = j; m.step = 3;
                    oms.toast('นำเข้า ' + j.imported + ' PO แล้ว');
                    self.status = m.confirm ? 'Pending' : 'Draft'; self.source = 'Excel'; self.search();
                }).catch(function (e) { m.err = e.message; }).finally(function () { m.busy = false; });
            },
            impKey: function (e) {
                var m = this.imp;
                if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); if (!m.busy) m.open = false; return; }
                if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') { e.preventDefault(); e.stopPropagation(); if (m.step === 2) this.impApply(); }
            },
            add: function () {
                var self = this;
                self.guard().then(function (y) {
                    if (!y) return;
                    self.units = {}; self.receipts = [];
                    var wh = self.cfg.currentWh && self.find(self.cfg.warehouses, self.cfg.currentWh);
                    self.startNew({
                        id: null, poNumber: '', status: 'Draft', ownerId: self.owner || (self.cfg.owners.length === 1 ? self.cfg.owners[0].id : ''),
                        supplierId: self.supplier || '', warehouseId: wh ? wh.id : (self.cfg.warehouses[0] || {}).id || '', orderDate: today(), expectedDate: '',
                        externalRef: '', source: 'Manual', overReceivePct: '0', notes: '', lines: []
                    });
                    self.tab = 0;
                });
            },
            payload: function () {
                var r = this.rec;
                return {
                    id: r.id, ownerId: nul(r.ownerId), supplierId: nul(r.supplierId), warehouseId: r.warehouseId || EMPTY, orderDate: nul(r.orderDate),
                    expectedDate: nul(r.expectedDate), externalRef: nul(r.externalRef), source: r.source || 'Manual', overReceivePct: num(r.overReceivePct) || 0,
                    notes: nul(r.notes),
                    lines: r.lines.map(function (l) {
                        var o = { id: l.id, productId: l.productId, orderUomId: nul(l.orderUomId), orderQuantity: num(l.orderQuantity) };
                        if (l.kitGroupNo) { o.kitProductId = l.kitProductId; o.kitGroupNo = l.kitGroupNo; o.kitQuantity = num(l.kitQuantity); o.qtyPerKit = num(l.qtyPerKit); }
                        return o;
                    })
                };
            },
            ownerChanged: function () {
                var self = this;
                self.resetEnt();
                if (!self.rec.lines.length) return;
                oms.ask({ title: 'ล้างรายการสั่งซื้อ?', message: 'เปลี่ยนเจ้าของสินค้าแล้ว รายการ ' + self.rec.lines.length + ' รายการจะถูกล้าง เพราะเป็น SKU ของเจ้าของเดิม', ok: 'ล้างรายการ', cancel: 'คงค่าเดิม', danger: true })
                    .then(function (y) {
                        if (y) { self.rec.lines = []; return; }
                        self.rec.ownerId = JSON.parse(self.orig).ownerId || '';
                    });
            },
            validate: function () {
                var r = this.rec, e = {}, self = this;
                if (!r.ownerId) e.owner = 1;
                if (!r.supplierId) e.supplier = 1;
                if (!r.warehouseId) e.wh = 1;
                if (r.orderDate && r.expectedDate && r.expectedDate < r.orderDate) e.expected = 1;
                var o = num(r.overReceivePct); if (isNaN(o) || o < 0 || o > 100) e.over = 1;
                if (!r.lines.length) e.lines = 1;
                r.lines.forEach(function (l, i) {
                    var q = num(l.orderQuantity);
                    if (!(q > 0) || self.baseOf(l) < (l.receivedQuantity || 0)) e['q' + i] = 1;
                });
                this.errs = e;
                return !Object.keys(e).length;
            },
            firstBadTab: function () { var e = this.errs; if (e.owner || e.supplier || e.wh || e.expected || e.over) return 0; return Object.keys(e).length ? 1 : -1; },
            errMsg: function () {
                var e = this.errs, m = [];
                if (e.owner) m.push('เลือกเจ้าของสินค้า'); if (e.supplier) m.push('เลือกผู้ขาย'); if (e.wh) m.push('เลือกคลังที่รับ');
                if (e.expected) m.push('นัดส่งก่อนวันที่สั่ง'); if (e.over) m.push('ยอมรับเกิน 0-100%'); if (e.lines) m.push('เพิ่มรายการ');
                if (Object.keys(e).some(function (k) { return /^q\d/.test(k); })) m.push('จำนวนในรายการ');
                return m.join(' · ');
            },
            tabIcon: function (i) {
                var e = this.errs;
                var bad = i === 0 ? (e.owner || e.supplier || e.wh || e.expected || e.over) : i === 1 ? Object.keys(e).some(function (k) { return /^q\d|lines/.test(k); }) : false;
                return bad ? 'ti-alert-circle er' : '';
            },

            // ---------- display ----------
            baseCodes: function () { var s = {}; (this.rec ? this.rec.lines : []).forEach(function (l) { s[l.baseUomCode] = 1; }); var k = Object.keys(s); return k.length === 1 ? k[0] : 'หน่วยฐาน'; },
            orderUnits: function () { var self = this, s = {}; self.rec.lines.forEach(function (l) { s[self.unitCode(l.productId, l.orderUomId) || l.baseUomCode] = 1; }); return Object.keys(s).join(' / '); },
            remaining: function (l) { return Math.max(0, r4(this.baseOf(l) - (l.receivedQuantity || 0))); },
            kpi: function () {
                var self = this, o = 0, rcv = 0, rem = 0;
                (self.rec ? self.rec.lines : []).forEach(function (l) { o += self.baseOf(l); rcv += l.receivedQuantity || 0; rem += self.remaining(l); });
                if (self.rec && (self.rec.status === 'ShortClosed' || self.rec.status === 'Cancelled')) rem = 0;
                return { ordered: r4(o), received: r4(rcv), remaining: r4(rem), pct: self.pct(rcv, o) };
            },
            remainText: function () {
                var self = this, ls = self.rec.lines.filter(function (l) { return self.remaining(l) > 0; });
                if (self.rec.status === 'ShortClosed') return 'ปิดแบบขาด' + (self.rec.closeReason ? ' · ' + self.rec.closeReason : '');
                if (!ls.length) return 'ไม่มีค้างรับ';
                return ls.length + ' รายการ · ' + ls.slice(0, 2).map(function (l) { return l.productCode + ' ' + self.inUnits(l.productId, self.remaining(l)); }).join(' · ') + (ls.length > 2 ? ' · อีก ' + (ls.length - 2) : '');
            },
            late: function () {
                var r = this.rec;
                if (!r || !r.expectedDate || !['Open', 'Receiving'].includes(r.status)) return 0;
                var d = Math.round((new Date(today()) - new Date(r.expectedDate)) / 864e5);
                return d > 0 ? d : 0;
            },
            etaText: function () {
                var r = this.rec;
                if (!r.expectedDate) return 'ยังไม่นัดวันส่ง';
                var s = 'นัดไว้ ' + dmy(r.expectedDate);
                if (this.receipts.length) s += ' · มาแล้ว ' + this.receipts.filter(function (g) { return g.status === 'Posted'; }).length + ' รอบ';
                if (this.kpi().remaining > 0 && ['Open', 'Receiving'].includes(r.status)) s += ' · รอส่วนที่เหลือ';
                return s;
            },
            sourceText: function () { var r = this.rec; return (r.source || 'Manual') + (r.sourceRef ? ' · ' + r.sourceRef : r.source === 'Manual' ? ' · คีย์ในระบบ' : ''); },
            sumHead: function () {
                var r = this.rec; if (!r) return '';
                var o = this.ownerOf(r.ownerId), s = this.find(this.cfg.suppliers, r.supplierId), w = this.find(this.cfg.warehouses, r.warehouseId);
                if (!o || !s || !w) return 'ยังไม่ครบ · เลือก Storer + ผู้ขาย + คลัง';
                return o.code + ' · ' + s.code + ' ' + s.name + ' · ' + w.code + (r.expectedDate ? ' · นัดส่ง ' + dmy(r.expectedDate) : '');
            },
            sumLines: function () {
                var r = this.rec; if (!r) return '';
                var k = this.kpi(), b = this.baseCodes();
                if (this.isNew || r.status === 'Draft') return r.lines.length + ' รายการ · ' + fmt(k.ordered) + ' ' + b;
                return r.lines.length + ' รายการ · สั่ง ' + fmt(k.ordered) + ' · รับแล้ว ' + fmt(k.received) + ' · ค้างรับ ' + fmt(k.remaining) + ' ' + b + ' (' + (100 - k.pct) + '%)';
            },
            subText: function () {
                var r = this.rec; if (!r) return '';
                if (this.isNew) return 'คีย์แบบหน้าออเดอร์ OMS · สแกน / พิมพ์ SKU แล้ว Enter';
                var o = this.ownerOf(r.ownerId), s = this.find(this.cfg.suppliers, r.supplierId);
                return [o && o.code, s && s.code + ' ' + s.name, 'สร้างโดย ' + (r.createdByName || '—') + ' · ' + dmy(r.createdAt), r.closeReason && 'เหตุผล: ' + r.closeReason].filter(Boolean).join(' · ');
            },
            footText: function () {
                var r = this.rec, k = this.kpi();
                if (this.editable()) return (this.dirty() ? 'มีการแก้ไข · ยังไม่บันทึก · ' : '') + r.lines.length + ' รายการ · ' + fmt(k.ordered) + ' ' + this.baseCodes();
                if (r.status === 'Receiving') return 'รับบางส่วน · ค้างรับ ' + fmt(k.remaining) + ' ' + this.baseCodes() + ' ใน ' + r.lines.filter(this.remaining.bind(this)).length + ' รายการ';
                return this.statusLabel(r.status) + ' · ' + r.lines.length + ' รายการ';
            },
            lineSub: function (l) {
                var top = this.topUnit(l.productId), s = l.packKeyCode || '';
                if (top) s += (s ? ' · ' : '') + '1 ' + top.code + ' = ' + fmt(top.qtyPerBase) + ' ' + l.baseUomCode;
                if (l.expectedLot) s += ' · Lot ที่คาด ' + l.expectedLot;
                if (l.expectedExpiry) s += ' · หมด ' + dmy(l.expectedExpiry);
                return s || '—';
            },
            lineLabel: function (l) {
                if (l.status === 'Cancelled') return 'ยกเลิก';
                if (this.remaining(l) <= 0) return 'ครบ';
                if (this.rec.status === 'ShortClosed') return 'ปิดแบบขาด';
                return l.receivedQuantity > 0 ? 'บางส่วน' : 'รอรับ';
            },
            lineChip: function (l) { var t = this.lineLabel(l); return t === 'ครบ' ? 'ok' : t === 'บางส่วน' ? 'warn' : t === 'รอรับ' ? 'info' : 'mute'; },

            // ---------- units / lines ----------
            unitsOf: function (pid) { return this.units[pid] || []; },
            factor: function (pid, uomId) { var u = this.unitsOf(pid).find(function (x) { return x.uomId === uomId; }); return u ? u.qtyPerBase : 1; },
            unitCode: function (pid, uomId) { var u = this.unitsOf(pid).find(function (x) { return x.uomId === uomId; }); return u ? u.code : ''; },
            baseOf: function (l) { var q = num(l.orderQuantity); return q > 0 ? r4(q * this.factor(l.productId, l.orderUomId)) : 0; },
            topUnit: function (pid) { var u = this.unitsOf(pid); return u.length > 1 ? u[u.length - 1] : null; },
            inUnits: function (pid, qty) {
                var us = this.unitsOf(pid).slice().sort(function (a, b) { return b.qtyPerBase - a.qtyPerBase; });
                if (!us.length) return fmt(qty);
                var left = qty, parts = [];
                us.forEach(function (u, i) {
                    if (i === us.length - 1) { if (left > 0) parts.push(fmt(r4(left)) + ' ' + u.code); return; }
                    var n = Math.floor(left / u.qtyPerBase + 1e-9);
                    if (n > 0) { parts.push(n + ' ' + u.code); left = r4(left - n * u.qtyPerBase); }
                });
                return parts.slice(0, 2).join(' + ') || '0';
            },
            mergeUnits: function (units) { var self = this; units.forEach(function (u) { var a = self.units[u.productId] = self.units[u.productId] || []; if (!a.some(function (x) { return x.uomId === u.uomId; })) a.push(u); }); Object.keys(self.units).forEach(function (k) { self.units[k].sort(function (a, b) { return a.levelNo - b.levelNo; }); }); },
            viewLines: function () {
                var self = this, q = self.lq.trim().toLowerCase();
                var ls = self.rec.lines.map(function (l, i) { return { l: l, i: i }; });
                if (q) ls = ls.filter(function (x) { return [x.l.productCode, x.l.productName].join(' ').toLowerCase().indexOf(q) >= 0; });
                if (self.onlyOpen) ls = ls.filter(function (x) { return self.remaining(x.l) > 0; });
                return ls;
            },
            // ---------- virtual kit (BOM explode): component lines grouped by kitGroupNo ----------
            kitHead: function (vi) { var v = this.viewLines(), l = v[vi] && v[vi].l; return !!(l && l.kitGroupNo) && (vi === 0 || v[vi - 1].l.kitGroupNo !== l.kitGroupNo); },
            kitLines: function (g) { return this.rec.lines.filter(function (l) { return l.kitGroupNo === g; }); },
            kitReceived: function (g) { return this.kitLines(g).some(function (l) { return l.receivedQuantity > 0; }); },
            kitDone: function (g) { var ls = this.kitLines(g); return ls.length ? Math.floor(Math.min.apply(null, ls.map(function (l) { return (l.receivedQuantity || 0) / (l.qtyPerKit || 1); })) + 1e-9) : 0; },
            kitSetQty: function (g, v, ev) {
                var q = num(v);
                if (!(q > 0)) { oms.toast('จำนวนชุดต้องมากกว่า 0'); if (ev) ev.target.value = fmt(this.kitLines(g)[0].kitQuantity); return; }
                this.kitLines(g).forEach(function (l) { l.kitQuantity = q; l.orderUomId = l.baseUomId || l.orderUomId; l.orderQuantity = String(r4(q * l.qtyPerKit)); });
            },
            delKit: function (g) {
                var self = this, ls = self.kitLines(g);
                if (self.kitReceived(g)) { oms.toast('ชุดนี้รับสินค้าแล้วบางส่วน ลบไม่ได้'); return; }
                oms.ask({ title: 'ลบทั้งชุด?', message: 'ลบ ' + ls[0].kitCode + ' และชิ้นส่วน ' + ls.length + ' รายการออกจาก PO', ok: 'ลบทั้งชุด', danger: true })
                    .then(function (y) { if (y) { self.rec.lines = self.rec.lines.filter(function (l) { return l.kitGroupNo !== g; }); self.lineIdx = -1; } });
            },
            addKit: function (p, kits) {
                var self = this;
                return P.getJson('/Inbound/PurchaseOrders/KitParts?' + new URLSearchParams({ owner: self.rec.ownerId, kit: p.productId }).toString()).then(function (j) {
                    self.mergeUnits(j.units);
                    var g = self.rec.lines.reduce(function (m, l) { return Math.max(m, l.kitGroupNo || 0); }, 0) + 1;
                    j.parts.forEach(function (c) {
                        self.rec.lines.push({
                            id: null, key: 'n' + Date.now() + Math.random(), productId: c.productId, productCode: c.code, productName: c.name, packKeyCode: c.packKeyCode,
                            baseUomCode: c.baseUomCode, baseUomId: c.baseUomId, orderUomId: c.baseUomId, orderQuantity: String(r4(kits * c.qtyPerKit)), expectedQuantity: 0,
                            receivedQuantity: 0, status: 'Open', kitProductId: p.productId, kitCode: p.code, kitName: p.name, kitGroupNo: g, kitQuantity: kits, qtyPerKit: c.qtyPerKit
                        });
                    });
                    oms.toast('แตก ' + p.code + ' เป็น ' + j.parts.length + ' ชิ้นส่วน');
                });
            },
            delLine: function (i) {
                var self = this, l = self.rec.lines[i];
                if (l.kitGroupNo) { self.delKit(l.kitGroupNo); return; }
                if (l.receivedQuantity > 0) { oms.toast('ลบบรรทัดที่รับสินค้าแล้วไม่ได้'); return; }
                oms.ask({ title: 'ลบรายการ?', message: 'ลบ ' + l.productCode + ' ออกจาก PO', ok: 'ลบ', danger: true })
                    .then(function (y) { if (y) { self.rec.lines.splice(i, 1); self.lineIdx = -1; } });
            },
            resetEnt: function () { this.ent.scan = ''; this.ent.pick = null; this.ent.qty = ''; this.ent.uomId = ''; },
            canPick: function () {
                if (!this.rec.ownerId) { this.errs = Object.assign({}, this.errs, { owner: 1 }); oms.toast('เลือกเจ้าของสินค้า (Storer) ก่อน'); return false; }
                return true;
            },
            productsUrl: function (q, take) { var p = { owner: this.rec.ownerId, take: take || 50 }; if (q) p.q = q; return '/Inbound/PurchaseOrders/Products?' + new URLSearchParams(p).toString(); },
            scan: function () {
                var self = this, q = self.ent.scan.trim();
                if (!q) { self.openPicker(); return; }
                if (!self.canPick()) return;
                P.getJson(self.productsUrl(q, 20)).then(function (j) {
                    self.mergeUnits(j.units);
                    var exact = j.rows.filter(function (r) { return r.matchedBarcode || r.code.toLowerCase() === q.toLowerCase(); });
                    if (exact.length === 1) self.pickOne(exact[0]);
                    else if (j.rows.length === 1) self.pickOne(j.rows[0]);
                    else if (!j.rows.length) oms.toast('ไม่พบสินค้า: ' + q);
                    else self.openPicker(q);
                }).catch(function (e) { oms.toast(e.message); });
            },
            unitsText: function (pid, base) {
                var us = this.unitsOf(pid); if (!us.length) return base;
                return us.map(function (u) { return u.code + (u.qtyPerBase !== 1 ? ' ×' + fmt(u.qtyPerBase) : ''); }).join(' · ');
            },
            pickOne: function (row) {
                var self = this, d = P.defUnit(self.unitsOf(row.productId), 'receive');
                self.ent.pick = row; self.ent.qty = '';
                // cascade: the SKU's own Pack Key units, default receive unit preselected
                self.ent.uomId = d ? d.uomId : row.baseUomId;
                self.ent.scan = row.code + ' · ' + row.name;
                self.$nextTick(function () { var q = self.$refs.entQty; if (q) q.focus(); });
            },
            entBase: function () { var p = this.ent.pick, q = num(this.ent.qty); return p && q > 0 ? r4(q * this.factor(p.productId, this.ent.uomId)) : null; },
            addEnt: function () {
                var self = this, p = self.ent.pick;
                if (!p) { self.scan(); return; }
                if (!(self.entBase() > 0)) { oms.toast('ใส่จำนวน'); self.$refs.entQty && self.$refs.entQty.focus(); return; }
                if (p.kitType === 'Virtual') {
                    // a virtual kit has no stock of its own: explode into its BOM components (kits in the kit's base unit)
                    self.addKit(p, self.entBase()).then(function () {
                        if (self.errs.lines) { var e = Object.assign({}, self.errs); delete e.lines; self.errs = e; }
                        self.resetEnt(); self.$nextTick(function () { self.$refs.entScan && self.$refs.entScan.focus(); });
                    }).catch(function (e) { oms.toast(e.message); });
                    return;
                }
                var same = self.rec.lines.find(function (l) { return l.productId === p.productId && l.orderUomId === self.ent.uomId && !l.receivedQuantity && !l.kitGroupNo; });
                if (same) { same.orderQuantity = String(r4(num(same.orderQuantity) + num(self.ent.qty))); oms.toast('รวมกับรายการเดิม ' + p.code); }
                else self.rec.lines.push({
                    id: null, key: 'n' + Date.now() + Math.random(), productId: p.productId, productCode: p.code, productName: p.name, packKeyCode: p.packKeyCode,
                    baseUomCode: p.baseUomCode, orderUomId: self.ent.uomId || p.baseUomId, orderQuantity: String(num(self.ent.qty)), expectedQuantity: 0,
                    receivedQuantity: 0, status: 'Open'
                });
                if (self.errs.lines) { var e = Object.assign({}, self.errs); delete e.lines; self.errs = e; }
                self.resetEnt();
                self.$nextTick(function () { self.$refs.entScan && self.$refs.entScan.focus(); });
            },

            // ---------- F2 product search ----------
            openPicker: function (q) {
                if (!this.editable() || !this.canPick()) return;
                var self = this;
                self.pk.open = true; self.pk.q = q || ''; self.pk.idx = 0; self.pk.rows = [];
                self.pkLoad();
                self.$nextTick(function () { self.$refs.pkQ && self.$refs.pkQ.focus(); });
            },
            pkLoad: function () {
                var self = this, pk = self.pk;
                pk.loading = true;
                var pr = P.getJson(self.productsUrl(pk.q, 200));
                P.slow(pr, function (v) { pk.slow = v; });
                pr.then(function (j) { self.mergeUnits(j.units); pk.rows = j.rows; pk.idx = 0; })
                    .catch(function (e) { oms.toast(e.message); }).finally(function () { pk.loading = false; });
            },
            pkChoose: function (r) {
                if (!r) return;
                this.pk.open = false;
                this.pickOne(r);
            },
            pkKey: function (e) {
                var pk = this.pk, self = this;
                if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); pk.open = false; self.$nextTick(function () { self.$refs.entScan && self.$refs.entScan.focus(); }); return; }
                if (e.key === 'Enter') {
                    e.preventDefault(); e.stopPropagation();
                    if (e.target === self.$refs.pkQ && e.target.dataset.last !== pk.q) { e.target.dataset.last = pk.q; self.pkLoad(); return; }
                    self.pkChoose(pk.rows[pk.idx]); return;
                }
                if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
                    e.preventDefault();
                    pk.idx = Math.max(0, Math.min(pk.rows.length - 1, pk.idx + (e.key === 'ArrowDown' ? 1 : -1)));
                    self.$nextTick(function () { var tr = self.$refs.pkGrid.querySelector('tr.sel'); if (tr) tr.scrollIntoView({ block: 'nearest' }); });
                }
            },

            // ---------- workflow ----------
            act: function (path, body, msg) {
                var self = this;
                if (self.acting) return Promise.resolve();
                self.acting = true; self.err = '';
                return P.postJson('/Inbound/PurchaseOrders/' + path, body || {}).then(function (j) {
                    oms.toast(msg);
                    self.orig = JSON.stringify(self.payload());
                    self.load(j.id); return self.fetchRec(j.id);
                }).catch(function (e) { self.err = e.message; }).finally(function () { self.acting = false; });
            },
            check: function () {
                if (this.validate()) return true;
                this.err = 'กรอกให้ครบ: ' + this.errMsg();
                var t = this.firstBadTab(); if (t >= 0) this.goTab(t); if (this.errStart) this.errStart();
                return false;
            },
            saveDraft: function () {
                if (!this.editable() || !this.check()) return;
                this.act('Save', this.payload(), this.rec.status === 'Draft' ? 'บันทึกร่างแล้ว' : 'บันทึก PO แล้ว');
            },
            save: function () { this.saveDraft(); },
            next: function () {
                var self = this, r = self.rec;
                if (!r) return;
                if (r.status === 'Draft') {
                    if (!self.check()) return;
                    oms.ask({ title: 'ยืนยัน PO?', message: r.lines.length + ' รายการ · ' + fmt(self.kpi().ordered) + ' ' + self.baseCodes() + ' · หลังยืนยันคลังรับสินค้าตาม PO นี้ได้', ok: 'ยืนยัน PO' })
                        .then(function (y) { if (y) self.act('Confirm', self.payload(), 'ยืนยัน PO แล้ว'); });
                } else if (r.status === 'Open' || r.status === 'Receiving') {
                    self.guard().then(function (y) { if (y) location.href = '/Inbound/Receipts?new=1&po=' + r.id; });
                }
            },
            nextLabel: function () { var s = this.rec && this.rec.status; return s === 'Draft' ? 'ยืนยัน PO' : (s === 'Open' || s === 'Receiving') && !this.isNew ? 'รับสินค้าตาม PO นี้' : ''; },
            nextIcon: function () { return this.rec && this.rec.status === 'Draft' ? 'ti-send' : 'ti-truck-delivery'; },
            discard: function () {
                var self = this, r = self.rec;
                oms.ask({ title: 'ทิ้งใบร่าง ' + r.poNumber + '?', message: 'PO ร่างจะถูกลบ (ยังไม่มีใครใช้)', ok: 'ทิ้งใบร่าง', danger: true })
                    .then(function (y) {
                        if (!y) return;
                        P.postJson('/Inbound/PurchaseOrders/Cancel/' + r.id, {}).then(function () { oms.toast('ทิ้งใบร่างแล้ว'); self.orig = JSON.stringify(self.payload()); self.open = false; self.load(); })
                            .catch(function (e) { self.err = e.message; });
                    });
            },
            cancelPo: function () {
                var self = this, r = self.rec;
                oms.ask({ title: 'ยกเลิก ' + r.poNumber + '?', message: 'PO ยังไม่มีการรับสินค้า ยกเลิกได้', ok: 'ยกเลิก PO', danger: true, input: { label: 'เหตุผล', placeholder: 'อย่างน้อย 3 ตัวอักษร', min: 3 } })
                    .then(function (v) { if (v) self.act('Cancel/' + r.id, { reason: v }, 'ยกเลิก PO แล้ว'); });
            },
            shortClose: function () {
                var self = this, r = self.rec, k = self.kpi();
                oms.ask({ title: 'ปิดแบบขาด ' + r.poNumber + '?', message: 'ค้างรับ ' + fmt(k.remaining) + ' ' + self.baseCodes() + ' จะไม่รอรับอีก', ok: 'ปิดแบบขาด', danger: true, input: { label: 'เหตุผล', placeholder: 'เช่น ผู้ขายของหมด', min: 3 } })
                    .then(function (v) { if (v) self.act('ShortClose/' + r.id, { reason: v }, 'ปิด PO แล้ว'); });
            },

            listKey: function (e) {
                var self = this;
                if (self.imp.open) { self.impKey(e); return; }
                if (self.pk.open) return;
                if (self.open && !document.querySelector('.mdl, .kb')) {
                    if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') { e.preventDefault(); self.next(); return; }
                    if (e.key === 'F2') { e.preventDefault(); self.openPicker(); return; }
                    if (e.key === 'Delete' && self.editable() && self.lineIdx >= 0 && !typing(e)) { e.preventDefault(); self.delLine(self.lineIdx); return; }
                }
                if (!self.open && !typing(e) && (e.key === 'i' || e.key === 'I') && !e.ctrlKey && !e.metaKey && !e.altKey && !document.querySelector('.mdl, .kb')) { e.preventDefault(); self.openImport(); return; }
                baseKey.call(self, e);
            }
        });
    };
})();
