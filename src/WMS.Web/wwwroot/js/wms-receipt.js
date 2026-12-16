// Receive page (approved mockups 28 / 29 / 30): list -> pane. Mode "by PO" = F2 / scan a PO,
// pull its remaining lines, type what arrived (Alt+F fills everything remaining); mode "blind" =
// reason + scan / F2 SKUs. Entry in Pack Key units, posted in base units. Lot / date inputs
// follow the product's lot template. Uses listPane from wms-master.js.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var EMPTY = '00000000-0000-0000-0000-000000000000';
    var num = function (v) { if (v === '' || v == null) return null; var n = Number(String(v).replace(/,/g, '')); return isNaN(n) ? NaN : n; };
    var str = function (v) { return v == null ? '' : String(v); };
    var nul = function (v) { return v === '' || v == null ? null : v; };
    var fmt = function (n) { return n == null || n === '' ? '' : Number(n).toLocaleString('en-US', { maximumFractionDigits: 4 }); };
    var day = function (d) { return d ? String(d).slice(0, 10) : ''; };
    var dmy = function (d) { if (!d) return ''; var s = day(d); return s.slice(8, 10) + '/' + s.slice(5, 7) + '/' + s.slice(0, 4); };
    var utc = function (d) { return new Date(/Z$|[+-]\d\d:\d\d$/.test(d) ? d : d + 'Z'); };
    var when = function (d) { if (!d) return ''; return utc(d).toLocaleString('th-TH', { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' }); };
    var localInput = function (d) { var x = d ? utc(d) : new Date(); x = new Date(x.getTime() - x.getTimezoneOffset() * 6e4); return x.toISOString().slice(0, 16); };
    var r4 = function (n) { return Math.round(n * 10000) / 10000; };
    var esc = function (s) { return String(s == null ? '' : s).replace(/[&<>"]/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]; }); };
    var typing = function (e) { var t = e.target; return t && (t.isContentEditable || /^(INPUT|SELECT|TEXTAREA)$/.test(t.tagName)); };
    var today = function () { return new Date().toISOString().slice(0, 10); };

    var STATUS = { Draft: ['ร่าง', 'mute'], Posted: ['รับเข้าแล้ว', 'ok'], Cancelled: ['ยกเลิก', 'mute'] };
    var PO_ST = { Draft: ['ร่าง', 'mute'], Open: ['เปิด · รอรับ', 'info'], Receiving: ['รับบางส่วน', 'warn'], Closed: ['รับครบ', 'ok'], ShortClosed: ['ปิดแบบขาด', 'mute'], Cancelled: ['ยกเลิก', 'mute'] };

    var KEYS = [
        ['แผง', [['Ctrl+1..3', 'ไปที่กล่อง'], ['F11', 'เต็มจอ ↔ แผงข้าง'], ['Alt+↑ / Alt+↓', 'ใบก่อนหน้า / ถัดไป'], ['Esc', 'ปิด (ถามก่อนถ้ายังไม่บันทึก)']]],
        ['บันทึก', [['Ctrl+S', 'บันทึกร่าง'], ['Ctrl+Enter', 'รับเข้าสต็อก']]],
        ['รับตาม PO', [['F2', 'เลือก PO (หรือค้นหา SKU ในแบบไม่มี PO)'], ['สแกน PO + Enter', 'ดึงรายการค้างรับ'], ['Alt+F', 'เติมจำนวนค้างรับทั้งหมด'], ['สแกน SKU + Enter', 'ไปที่บรรทัดนั้น'], ['Enter ในช่องจำนวน', 'ไปบรรทัดถัดไป']]],
        ['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิดใบรับ'], ['N', 'รับสินค้าใหม่']]]
    ];

    window.receiptPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.gr.full', dataUrl: '/Inbound/Receipts/Data', getUrl: '/Inbound/Receipts/Get/', histUrl: '/Inbound/Receipts/History/', saveUrl: '/Inbound/Receipts/Save', histTab: 2 });
        if (localStorage.getItem('wms.gr.full') === null) base.full = true;
        var baseDirty = base.dirty, baseKey = base.listKey;
        return Object.assign(base, {
            cfg: cfg, mode: '', owner: '', wh: '', counts: {}, units: {}, rules: {}, locs: [], locsFor: '', po: null, poScan: '', lq: '', lineIdx: -1, acting: false,
            ent: { scan: '' },
            pp: { open: false, q: '', owner: '', wh: '', rows: [], idx: 0, loading: false, slow: false },
            pk: { open: false, q: '', rows: [], idx: 0, loading: false },
            init: function () {
                var self = this, u = new URLSearchParams(location.search);
                self.q = u.get('q') || '';
                P.keys = KEYS;
                P.ctx = function () {
                    if (!self.open || !self.rec) return null;
                    return self.isNew ? { rec: 'รับสินค้า', isNew: true } : { rec: self.rec.receivingNumber + ' (' + self.statusLabel(self.rec.status) + ')' };
                };
                P.histSkip = { ReceivingHeaderId: 1, CancelledBy: 1, UomId: 1, ProductId: 1, OwnerId: 1, LotId: 1, PalletId: 1, PurchaseOrderLineId: 1 };
                P.histResolve = function (f, v) {
                    if (/At$/.test(f) && v) return when(v);
                    if (/Date$/.test(f) && v) return dmy(v);
                    if (f === 'WarehouseId') return self.whCode(v);
                    if (f === 'EntryUomId') { var k = String(v).toUpperCase(), c = null; Object.keys(self.units).some(function (p) { var x = self.units[p].find(function (u) { return String(u.uomId).toUpperCase() === k; }); if (x) c = x.code; return !!x; }); return c; }
                    if (f === 'Status') return STATUS[v] ? STATUS[v][0] : null;
                    if (f === 'Mode') return self.modeLabel(v);
                    if (f === 'LocationId') { var l = self.locs.find(function (x) { return x.id.toUpperCase() === String(v).toUpperCase(); }); return l && l.code; }
                    if (/^-?\d+\.\d+$/.test(String(v))) return fmt(v);
                    return null;
                };
                self.load().then(function () {
                    if (u.get('id')) self.fetchRec(u.get('id'));
                    else if (u.get('new')) self.add().then(function (y) { if (y && u.get('po')) self.loadPo(u.get('po')); });
                });
            },
            params: function () {
                var p = { page: this.page, size: this.size };
                if (this.q) p.q = this.q; if (this.status) p.status = this.status; if (this.mode) p.mode = this.mode;
                if (this.owner) p.owner = this.owner; if (this.wh) p.wh = this.wh;
                return p;
            },
            load: function (keepId) {
                var self = this;
                self.loading = true;
                var p = P.getJson('/Inbound/Receipts/Data?' + new URLSearchParams(self.params()).toString());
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
            exportUrl: function () { var p = this.params(); delete p.page; delete p.size; return '/Inbound/Receipts/Export?' + new URLSearchParams(p).toString(); },
            tabs: function () { return this.isNew ? ['หัวใบรับ', 'รายการรับ'] : ['หัวใบรับ', 'รายการรับ', 'ประวัติ']; },
            find: function (list, id) { return list.find(function (x) { return id && x.id.toUpperCase() === String(id).toUpperCase(); }); },
            whCode: function (id) { var w = this.find(this.cfg.warehouses, id); return w ? w.code : ''; },
            ownerCode: function (id) { var o = this.find(this.cfg.owners, id); return o ? o.code : ''; },
            statusLabel: function (s) { return (STATUS[s] || [s])[0]; },
            statusChip: function (s) { return (STATUS[s] || [s, 'mute'])[1]; },
            poLabel: function (s) { return (PO_ST[s] || [s])[0]; },
            poChip: function (s) { return (PO_ST[s] || [s, 'mute'])[1]; },
            modeLabel: function (m) { return ({ PO: 'ตาม PO', Blind: 'ไม่มี PO', ASN: 'ตาม ASN' })[m] || m; },
            pct: function (a, b) { return b > 0 ? Math.min(100, Math.round(a / b * 100)) : 0; },
            fmt: fmt, dmy: dmy, when: when, num: num,
            editable: function () { return !!this.rec && this.rec.status === 'Draft'; },
            dirty: function () { return this.editable() && baseDirty.call(this); },

            // ---------- record ----------
            setUnits: function (units) { var self = this; (units || []).forEach(function (u) { var a = self.units[u.productId] = self.units[u.productId] || []; if (!a.some(function (x) { return x.uomId === u.uomId; })) a.push(u); }); Object.keys(self.units).forEach(function (k) { self.units[k].sort(function (a, b) { return a.levelNo - b.levelNo; }); }); },
            setRules: function (rules) { var self = this; (rules || []).forEach(function (r) { self.rules[r.productId] = r; }); },
            fromServer: function (j) {
                var d = j.doc, self = this;
                self.units = {}; self.rules = {};
                self.setUnits(j.units); self.setRules(j.rules);
                self.po = j.po || null;
                var lines = (d.lines || []).map(function (l) { return self.mapLine(l); });
                if (d.status === 'Draft' && d.mode === 'PO' && j.poLines) {
                    // draft by PO: every line still expected + what the draft already typed
                    var byPl = {}; lines.forEach(function (l) { byPl[l.purchaseOrderLineId] = l; });
                    lines = j.poLines.filter(function (pl) { return pl.received < pl.ordered || byPl[pl.purchaseOrderLineId]; }).map(function (pl) {
                        var fresh = self.poLineToLine(pl, str(d.defaultLocationId)), had = byPl[pl.purchaseOrderLineId];
                        if (had) ['entryQuantity', 'entryUomId', 'locationId', 'lotNumber', 'manufactureDate', 'expiryDate', 'palletNumber'].forEach(function (k) { fresh[k] = had[k]; });
                        return fresh;
                    });
                }
                self.poScan = d.poNumber || '';
                return {
                    id: d.id, receivingNumber: d.receivingNumber, status: d.status, mode: d.mode, purchaseOrderId: str(d.purchaseOrderId), ownerId: str(d.ownerId),
                    warehouseId: str(d.warehouseId), receivedAt: localInput(d.receivedAt), blindReason: str(d.blindReason), vehicleRef: str(d.vehicleRef),
                    notes: str(d.notes), defaultLocationId: str(d.defaultLocationId), createdByName: d.createdByName, cancelReason: d.cancelReason, lines: lines
                };
            },
            mapLine: function (l) {
                return {
                    key: l.id || ('n' + Math.random()), purchaseOrderLineId: l.purchaseOrderLineId, poLineNumber: l.poLineNumber, productId: l.productId,
                    productCode: l.productCode, productName: l.productName, baseUomCode: l.baseUomCode, entryUomId: str(l.entryUomId || l.uomId),
                    entryUomCode: l.entryUomCode, entryQuantity: l.entryQuantity != null ? String(l.entryQuantity) : String(l.receivedQuantity),
                    receivedQuantity: l.receivedQuantity, locationId: str(l.locationId), locationCode: l.locationCode, lotNumber: str(l.lotNumber),
                    manufactureDate: day(l.manufactureDate), expiryDate: day(l.expiryDate), palletNumber: str(l.palletNumber),
                    ordered: l.ordered, receivedBefore: l.receivedBefore
                };
            },
            poLineToLine: function (pl, loc) {
                return {
                    key: 'p' + pl.purchaseOrderLineId, purchaseOrderLineId: pl.purchaseOrderLineId, poLineNumber: pl.lineNumber, productId: pl.productId,
                    productCode: pl.productCode, productName: pl.productName, baseUomCode: pl.baseUomCode, entryUomId: str(pl.orderUomId || pl.uomId),
                    entryQuantity: '', locationId: loc || '', lotNumber: '', manufactureDate: '', expiryDate: '', palletNumber: '',
                    ordered: pl.ordered, receivedBefore: pl.received, expectedLot: pl.expectedLot, expectedExpiry: pl.expectedExpiry
                };
            },
            afterOpen: function () { this.lineIdx = -1; this.lq = ''; this.ent.scan = ''; this.loadLocs(); },
            add: function () {
                var self = this;
                return self.guard().then(function (y) {
                    if (!y) return false;
                    self.units = {}; self.rules = {}; self.po = null; self.poScan = '';
                    var wh = self.cfg.currentWh && self.find(self.cfg.warehouses, self.cfg.currentWh);
                    self.startNew({
                        id: null, receivingNumber: '', status: 'Draft', mode: 'PO', purchaseOrderId: '', ownerId: '', warehouseId: wh ? wh.id : '',
                        receivedAt: localInput(null), blindReason: '', vehicleRef: '', notes: '', defaultLocationId: '', lines: []
                    });
                    self.tab = 0;
                    self.$nextTick(function () { self.$refs.poScan && self.$refs.poScan.focus(); });
                    return true;
                });
            },
            payload: function () {
                var r = this.rec;
                return {
                    id: r.id, mode: r.mode, purchaseOrderId: nul(r.purchaseOrderId), ownerId: nul(r.ownerId), warehouseId: r.warehouseId || EMPTY,
                    receivedAt: r.receivedAt ? new Date(r.receivedAt).toISOString() : null, blindReason: nul(r.blindReason), vehicleRef: nul(r.vehicleRef), notes: nul(r.notes),
                    lines: r.lines.filter(function (l) { return num(l.entryQuantity) !== null; }).map(function (l) {
                        return {
                            purchaseOrderLineId: l.purchaseOrderLineId || null, productId: l.productId, entryUomId: nul(l.entryUomId), entryQuantity: num(l.entryQuantity),
                            locationId: nul(l.locationId), lotNumber: nul(l.lotNumber), manufactureDate: nul(l.manufactureDate), expiryDate: nul(l.expiryDate), palletNumber: nul(l.palletNumber)
                        };
                    })
                };
            },
            loadLocs: function () {
                var self = this, wh = self.rec && self.rec.warehouseId;
                if (!wh) { self.locs = []; self.locsFor = ''; return Promise.resolve(); }
                if (self.locsFor === wh) return Promise.resolve();
                return P.getJson('/Inbound/Receipts/Locations/' + wh).then(function (j) {
                    self.locs = j; self.locsFor = wh;
                    if (!self.editable()) return;
                    var def = self.rec.defaultLocationId && j.some(function (l) { return l.id === self.rec.defaultLocationId; }) ? self.rec.defaultLocationId : (j[0] ? j[0].id : '');
                    self.rec.defaultLocationId = def;
                    self.rec.lines.forEach(function (l) { if (!j.some(function (x) { return x.id === l.locationId; })) l.locationId = def; });
                    if (self.isNew) self.orig = JSON.stringify(self.payload());
                });
            },
            whChanged: function () { this.loadLocs(); },
            defLocChanged: function () {
                var self = this, old = self._lastDef, def = self.rec.defaultLocationId;
                self.rec.lines.forEach(function (l) { if (!l.locationId || l.locationId === old) l.locationId = def; });
                self._lastDef = def;
            },
            setMode: function (m) {
                var self = this, r = self.rec;
                if (!self.editable() || r.mode === m) return;
                var go = function () {
                    r.mode = m; r.lines = []; self.po = null; r.purchaseOrderId = ''; self.poScan = '';
                    if (m === 'PO') { r.ownerId = ''; r.blindReason = ''; }
                    self.$nextTick(function () { var f = m === 'PO' ? self.$refs.poScan : null; if (f) f.focus(); });
                };
                if (!r.lines.length) { go(); return; }
                oms.ask({ title: 'เปลี่ยนแบบการรับ?', message: 'รายการ ' + r.lines.length + ' รายการจะถูกล้าง', ok: 'เปลี่ยน', danger: true }).then(function (y) { if (y) go(); });
            },
            ownerChanged: function () {
                var self = this;
                if (!self.rec.lines.length) return;
                oms.ask({ title: 'ล้างรายการรับ?', message: 'เปลี่ยนเจ้าของสินค้าแล้ว รายการ ' + self.rec.lines.length + ' รายการจะถูกล้าง', ok: 'ล้างรายการ', cancel: 'คงค่าเดิม', danger: true })
                    .then(function (y) { if (y) self.rec.lines = []; else self.rec.ownerId = JSON.parse(self.orig).ownerId || ''; });
            },

            // ---------- PO ----------
            findPo: function () {
                var self = this, q = self.poScan.trim();
                if (!q) { self.openPoPicker(); return; }
                P.getJson('/Inbound/Receipts/OpenPos?' + new URLSearchParams({ q: q, take: 20 }).toString()).then(function (rows) {
                    var exact = rows.filter(function (r) { return r.poNumber.toLowerCase() === q.toLowerCase() || (r.externalRef || '').toLowerCase() === q.toLowerCase(); });
                    if (exact.length === 1) self.loadPo(exact[0].id);
                    else if (rows.length === 1) self.loadPo(rows[0].id);
                    else if (!rows.length) oms.toast('ไม่พบ PO ที่รอรับ: ' + q);
                    else self.openPoPicker(q);
                }).catch(function (e) { oms.toast(e.message); });
            },
            loadPo: function (id) {
                var self = this;
                var go = function () {
                    P.getJson('/Inbound/Receipts/PoLines/' + id).then(function (j) {
                        var r = self.rec;
                        if (!r) return;
                        if (!['Open', 'Receiving'].includes(j.po.status)) { oms.toast('PO ' + j.po.poNumber + ' ไม่ได้รอรับ (' + self.poLabel(j.po.status) + ')'); return; }
                        self.po = j.po; self.setUnits(j.units); self.setRules(j.rules);
                        r.mode = 'PO'; r.purchaseOrderId = j.po.id; r.ownerId = j.po.ownerId; r.warehouseId = j.po.warehouseId;
                        self.poScan = j.po.poNumber;
                        var e = Object.assign({}, self.errs); delete e.po; delete e.owner; delete e.wh; self.errs = e;
                        self.loadLocs().then(function () {
                            r.lines = j.lines.filter(function (pl) { return pl.received < pl.ordered && pl.status !== 'Closed'; })
                                .map(function (pl) { return self.poLineToLine(pl, r.defaultLocationId); });
                            if (!r.lines.length) oms.toast('PO นี้ไม่มีรายการค้างรับ');
                            self.goTab(1);
                            self.$nextTick(function () { var q = self.$refs.body && self.$refs.body.querySelector('.gr-g .qty'); if (q) q.focus(); });
                        });
                    }).catch(function (e) { oms.toast(e.message); });
                };
                if (self.rec.lines.some(function (l) { return num(l.entryQuantity) > 0; }))
                    oms.ask({ title: 'เปลี่ยน PO?', message: 'จำนวนที่ใส่ไว้จะถูกล้าง', ok: 'เปลี่ยน PO', danger: true }).then(function (y) { if (y) go(); });
                else go();
            },
            poRemaining: function () { return this.po ? Math.max(0, r4(this.po.orderedBase - this.po.receivedBase)) : 0; },
            poPct: function () { return this.po ? this.pct(this.po.receivedBase, this.po.orderedBase) : 0; },
            poLate: function () { if (!this.po || !this.po.expectedDate) return 0; var d = Math.round((new Date(today()) - new Date(day(this.po.expectedDate))) / 864e5); return d > 0 ? d : 0; },
            openPoPicker: function (q) {
                if (!this.editable()) return;
                var self = this, pp = self.pp;
                pp.open = true; pp.q = q || ''; pp.idx = 0; pp.rows = []; pp.owner = ''; pp.wh = self.rec.warehouseId || '';
                self.ppLoad();
                self.$nextTick(function () { self.$refs.ppQ && self.$refs.ppQ.focus(); });
            },
            ppLoad: function () {
                var self = this, pp = self.pp, p = { take: 200 };
                if (pp.q) p.q = pp.q; if (pp.owner) p.owner = pp.owner; if (pp.wh) p.wh = pp.wh;
                pp.loading = true;
                var pr = P.getJson('/Inbound/Receipts/OpenPos?' + new URLSearchParams(p).toString());
                P.slow(pr, function (v) { pp.slow = v; });
                pr.then(function (rows) { pp.rows = rows; pp.idx = 0; }).catch(function (e) { oms.toast(e.message); }).finally(function () { pp.loading = false; });
            },
            ppChoose: function (r) { if (!r) return; this.pp.open = false; this.loadPo(r.id); },
            ppKey: function (e) { this.modalKey(e, this.pp, this.$refs.ppQ, this.$refs.ppGrid, this.ppLoad.bind(this), this.ppChoose.bind(this)); },
            modalKey: function (e, m, qEl, grid, reload, choose) {
                var self = this;
                if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); m.open = false; return; }
                if (e.key === 'Enter') {
                    e.preventDefault(); e.stopPropagation();
                    if (e.target === qEl && e.target.dataset.last !== m.q) { e.target.dataset.last = m.q; reload(); return; }
                    choose(m.rows[m.idx]); return;
                }
                if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
                    e.preventDefault();
                    m.idx = Math.max(0, Math.min(m.rows.length - 1, m.idx + (e.key === 'ArrowDown' ? 1 : -1)));
                    self.$nextTick(function () { var tr = grid.querySelector('tr.sel'); if (tr) tr.scrollIntoView({ block: 'nearest' }); });
                }
            },

            // ---------- units / rules ----------
            unitsOf: function (pid) { return this.units[pid] || []; },
            factor: function (pid, uomId) { var u = this.unitsOf(pid).find(function (x) { return x.uomId === uomId; }); return u ? u.qtyPerBase : 1; },
            unitCode: function (pid, uomId) { var u = this.unitsOf(pid).find(function (x) { return x.uomId === uomId; }); return u ? u.code : ''; },
            topUnit: function (pid) { var u = this.unitsOf(pid); return u.length > 1 ? u[u.length - 1] : null; },
            baseOf: function (l) { var q = num(l.entryQuantity); return q > 0 ? r4(q * this.factor(l.productId, l.entryUomId)) : 0; },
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
            rule: function (l) { return this.rules[l.productId] || { lot: false, exp: null, mfg: null }; },
            fieldOn: function (l, k) { var m = this.rule(l)[k]; return !!m && m !== 'Hidden'; },
            lotOn: function (l) { var r = this.rule(l); return r.lot || this.fieldOn(l, 'exp') || this.fieldOn(l, 'mfg'); },
            remainingOf: function (l) { return l.ordered != null ? Math.max(0, r4(l.ordered - (l.receivedBefore || 0))) : 0; },
            // over-receive within the PO tolerance, summed over this receipt's lines of the same PO line
            overMsg: function (l) {
                if (this.rec.mode !== 'PO' || !this.po || l.ordered == null) return '';
                var self = this, mine = self.rec.lines.reduce(function (a, x) { return a + (x.purchaseOrderLineId === l.purchaseOrderLineId ? self.baseOf(x) : 0); }, 0);
                var limit = r4(l.ordered * (1 + (self.po.overReceivePct || 0) / 100)), after = r4((l.receivedBefore || 0) + mine);
                if (after <= limit) return '';
                var extra = r4(limit - l.ordered);
                return 'เกินค้าง ' + fmt(r4(after - l.ordered)) + ' · ' + (extra > 0 ? 'เกินได้ ' + fmt(extra) + ' (' + fmt(self.po.overReceivePct) + '%)' : 'PO นี้รับเกินไม่ได้');
            },
            expMsg: function (l) {
                if (this.rule(l).exp === 'Required' && !l.expiryDate) return 'ต้องกรอกวันหมดอายุ';
                if (l.manufactureDate && l.expiryDate && l.expiryDate < l.manufactureDate) return 'ก่อนวันผลิต';
                return '';
            },
            lineSub: function (l) {
                if (this.rec.mode === 'PO' && l.ordered != null) {
                    var rem = this.remainingOf(l);
                    return 'สั่ง <b>' + fmt(l.ordered) + '</b> · รับแล้ว <b>' + fmt(l.receivedBefore || 0) + '</b> · ค้าง <b style="color:var(--info)">' + esc(this.inUnits(l.productId, rem)) + '</b> (' + fmt(rem) + ' ' + esc(l.baseUomCode) + ')' +
                        (l.expectedLot ? ' · Lot ที่คาด ' + esc(l.expectedLot) : '') + (this.lotOn(l) ? '' : ' · ไม่ใช้ Lot');
                }
                var top = this.topUnit(l.productId);
                return top ? '1 ' + esc(top.code) + ' = ' + fmt(top.qtyPerBase) + ' ' + esc(l.baseUomCode) : esc(l.baseUomCode);
            },

            // ---------- lines ----------
            viewLines: function () {
                var q = this.lq.trim().toLowerCase();
                var ls = this.rec.lines.map(function (l, i) { return { l: l, i: i }; });
                if (q) ls = ls.filter(function (x) { return [x.l.productCode, x.l.productName, x.l.lotNumber, x.l.palletNumber].join(' ').toLowerCase().indexOf(q) >= 0; });
                return ls;
            },
            fillOne: function (l) {
                var rem = this.remainingOf(l), top = this.topUnit(l.productId);
                if (!(rem > 0)) return;
                // keep the PO's unit when it divides exactly, else the base unit
                var f = this.factor(l.productId, l.entryUomId);
                if (f > 1 && rem % f === 0) { l.entryQuantity = String(rem / f); return; }
                if (top && rem % top.qtyPerBase === 0) { l.entryUomId = top.uomId; l.entryQuantity = String(rem / top.qtyPerBase); return; }
                var baseU = this.unitsOf(l.productId).find(function (u) { return u.qtyPerBase === 1; });
                if (baseU) l.entryUomId = baseU.uomId;
                l.entryQuantity = String(rem);
            },
            fillAll: function () {
                var self = this;
                if (!self.editable() || self.rec.mode !== 'PO') return;
                var n = 0;
                self.rec.lines.forEach(function (l) { if (!(num(l.entryQuantity) > 0) && self.remainingOf(l) > 0) { self.fillOne(l); n++; } });
                oms.toast(n ? 'เติมจำนวนค้างรับ ' + n + ' บรรทัด' : 'ทุกบรรทัดมีจำนวนแล้ว');
            },
            nextQty: function (i) {
                var self = this;
                self.$nextTick(function () {
                    var qs = Array.prototype.slice.call(self.$refs.body.querySelectorAll('.gr-g .qty'));
                    var cur = qs.findIndex(function (q) { return q.closest('tr').dataset.line === String(i); });
                    var nx = qs[cur + 1]; if (nx) { nx.focus(); nx.select(); } else if (self.$refs.entScan) self.$refs.entScan.focus();
                });
            },
            delLine: function (i) {
                var self = this, l = self.rec.lines[i];
                oms.ask({ title: 'ลบรายการ?', message: 'ลบ ' + l.productCode + ' ออกจากใบรับ', ok: 'ลบ', danger: true })
                    .then(function (y) { if (y) { self.rec.lines.splice(i, 1); self.lineIdx = -1; } });
            },
            scan: function () {
                var self = this, q = self.ent.scan.trim(), r = self.rec;
                if (!q) { if (r.mode === 'Blind') self.openPicker(); return; }
                if (r.mode === 'Blind' && !r.ownerId) { self.errs = Object.assign({}, self.errs, { owner: 1 }); oms.toast('เลือกเจ้าของสินค้า (Storer) ก่อน'); return; }
                P.getJson('/Inbound/Receipts/Products?' + new URLSearchParams({ owner: r.ownerId, q: q, take: 20 }).toString()).then(function (j) {
                    self.setUnits(j.units); self.setRules(j.rules);
                    var exact = j.rows.filter(function (x) { return x.matchedBarcode || x.code.toLowerCase() === q.toLowerCase(); });
                    var hit = exact.length === 1 ? exact[0] : j.rows.length === 1 ? j.rows[0] : null;
                    if (r.mode === 'PO') {
                        var ids = (hit ? [hit] : j.rows).map(function (x) { return x.productId; });
                        var i = r.lines.findIndex(function (l) { return ids.indexOf(l.productId) >= 0 && self.remainingOf(l) > 0; });
                        if (i < 0) i = r.lines.findIndex(function (l) { return ids.indexOf(l.productId) >= 0; });
                        if (i < 0) { oms.toast('ไม่อยู่ใน PO นี้: ' + q); return; }
                        self.ent.scan = ''; self.lineIdx = i; self.lq = '';
                        self.$nextTick(function () { var tr = self.$refs.body.querySelector('.gr-g tr[data-line="' + i + '"]'); var inp = tr && tr.querySelector('.qty'); if (inp) { tr.scrollIntoView({ block: 'nearest' }); inp.focus(); inp.select(); } });
                        return;
                    }
                    if (hit) self.addProduct(hit);
                    else if (!j.rows.length) oms.toast('ไม่พบสินค้า: ' + q);
                    else self.openPicker(q);
                }).catch(function (e) { oms.toast(e.message); });
            },
            addProduct: function (p) {
                var self = this, top = self.topUnit(p.productId);
                self.rec.lines.push({
                    key: 'n' + Date.now() + Math.random(), purchaseOrderLineId: null, productId: p.productId, productCode: p.code, productName: p.name,
                    baseUomCode: p.baseUomCode, entryUomId: top ? top.uomId : p.baseUomId, entryQuantity: '', locationId: self.rec.defaultLocationId,
                    lotNumber: '', manufactureDate: '', expiryDate: '', palletNumber: ''
                });
                self.ent.scan = '';
                if (self.errs.lines) { var e = Object.assign({}, self.errs); delete e.lines; self.errs = e; }
                var i = self.rec.lines.length - 1;
                self.$nextTick(function () { var tr = self.$refs.body.querySelector('.gr-g tr[data-line="' + i + '"]'); var inp = tr && tr.querySelector('.qty'); if (inp) inp.focus(); });
            },
            openPicker: function (q) {
                var self = this, r = self.rec;
                if (!self.editable() || r.mode !== 'Blind') return;
                if (!r.ownerId) { self.errs = Object.assign({}, self.errs, { owner: 1 }); oms.toast('เลือกเจ้าของสินค้า (Storer) ก่อน'); return; }
                self.pk.open = true; self.pk.q = q || ''; self.pk.idx = 0; self.pk.rows = [];
                self.pkLoad();
                self.$nextTick(function () { self.$refs.pkQ && self.$refs.pkQ.focus(); });
            },
            pkLoad: function () {
                var self = this, pk = self.pk, p = { owner: self.rec.ownerId, take: 200 };
                if (pk.q) p.q = pk.q;
                pk.loading = true;
                P.getJson('/Inbound/Receipts/Products?' + new URLSearchParams(p).toString()).then(function (j) { self.setUnits(j.units); self.setRules(j.rules); pk.rows = j.rows; pk.idx = 0; })
                    .catch(function (e) { oms.toast(e.message); }).finally(function () { pk.loading = false; });
            },
            pkChoose: function (r) { if (!r) return; this.pk.open = false; this.addProduct(r); },
            pkKey: function (e) { this.modalKey(e, this.pk, this.$refs.pkQ, this.$refs.pkGrid, this.pkLoad.bind(this), this.pkChoose.bind(this)); },

            // ---------- validation / text ----------
            validate: function (forPost) {
                var r = this.rec, e = {}, self = this;
                if (r.mode === 'PO' && !r.purchaseOrderId) e.po = 1;
                if (r.mode === 'Blind' && !r.blindReason) e.reason = 1;
                if (!r.ownerId) e.owner = 1;
                if (!r.warehouseId) e.wh = 1;
                var any = false;
                r.lines.forEach(function (l, i) {
                    var q = num(l.entryQuantity);
                    if (q === null) { if (r.mode === 'Blind') e['q' + i] = 1; return; }
                    any = true;
                    if (!(q > 0) || self.overMsg(l)) e['q' + i] = 1;
                    if (!l.locationId) e['l' + i] = 1;
                    if (!forPost) return;
                    var ru = self.rule(l);
                    if (ru.lot && !l.lotNumber) e['lot' + i] = 1;
                    if (!l.lotNumber && (l.expiryDate || l.manufactureDate)) e['lot' + i] = 1;
                    if (ru.exp === 'Required' && !l.expiryDate) e['exp' + i] = 1;
                    if (ru.mfg === 'Required' && !l.manufactureDate) e['mfg' + i] = 1;
                    if (l.manufactureDate && l.expiryDate && l.expiryDate < l.manufactureDate) e['exp' + i] = 1;
                });
                if (!any) e.lines = 1;
                this.errs = e;
                return !Object.keys(e).length;
            },
            errMsg: function () {
                var e = this.errs, m = [], k = Object.keys(e);
                if (e.po) m.push('เลือก PO'); if (e.reason) m.push('เหตุผลที่ไม่มี PO'); if (e.owner) m.push('เจ้าของสินค้า'); if (e.wh) m.push('คลัง');
                if (e.lines) m.push('ใส่จำนวนรับอย่างน้อย 1 รายการ');
                if (k.some(function (x) { return /^q\d/.test(x); })) m.push('จำนวน');
                if (k.some(function (x) { return /^l\d/.test(x); })) m.push('ตำแหน่ง');
                if (k.some(function (x) { return /^lot\d/.test(x); })) m.push('เลข Lot');
                if (k.some(function (x) { return /^(exp|mfg)\d/.test(x); })) m.push('วันผลิต / วันหมดอายุ');
                return m.join(' · ');
            },
            firstBadTab: function () { var e = this.errs; if (e.po || e.reason || e.owner || e.wh) return 0; return Object.keys(e).length ? 1 : -1; },
            tabIcon: function (i) {
                var e = this.errs;
                var bad = i === 0 ? (e.po || e.reason || e.owner || e.wh) : i === 1 ? Object.keys(e).some(function (k) { return /^(q|l|lot|exp|mfg)\d|lines/.test(k); }) : false;
                return bad ? 'ti-alert-circle er' : '';
            },
            baseCodes: function () { var s = {}; (this.rec ? this.rec.lines : []).forEach(function (l) { s[l.baseUomCode] = 1; }); var k = Object.keys(s); return k.length === 1 ? k[0] : 'หน่วยฐาน'; },
            totals: function () {
                var self = this, n = 0, t = 0;
                self.rec.lines.forEach(function (l) { var b = self.editable() ? self.baseOf(l) : l.receivedQuantity; if (b > 0) { n++; t += b; } });
                return { n: n, t: r4(t) };
            },
            badCount: function () { return Object.keys(this.errs).filter(function (k) { return /\d$/.test(k); }).length; },
            sumHead: function () {
                var r = this.rec; if (!r) return '';
                var s = r.mode === 'PO' ? (this.po ? 'ตาม ' + this.po.poNumber : 'เลือก PO') : 'ไม่มี PO' + (r.blindReason ? ' (' + r.blindReason + ')' : '');
                return [s, this.ownerCode(r.ownerId), this.whCode(r.warehouseId)].filter(Boolean).join(' · ');
            },
            sumLines: function () {
                var r = this.rec; if (!r) return '';
                var t = this.totals(), b = this.baseCodes(), bad = this.badCount();
                if (!this.editable()) return r.lines.length + ' รายการ · ' + fmt(t.t) + ' ' + b;
                var s = r.mode === 'PO' ? r.lines.length + ' บรรทัดค้างรับ · รับครั้งนี้ ' + t.n + ' บรรทัด ' + fmt(t.t) + ' ' + b : r.lines.length + ' รายการ · ' + fmt(t.t) + ' ' + b;
                return s + (bad ? ' · มี ' + bad + ' ช่องต้องแก้' : '');
            },
            subText: function () {
                var r = this.rec; if (!r) return '';
                if (this.isNew) return r.mode === 'PO' ? 'สแกนเลข PO หรือกด F2 เลือก PO แล้วใส่จำนวนที่มาจริง' : 'เลือกเจ้าของสินค้า + เหตุผล แล้วสแกนสินค้า';
                return [this.modeLabel(r.mode), r.createdByName && 'โดย ' + r.createdByName, r.cancelReason && 'ยกเลิก: ' + r.cancelReason].filter(Boolean).join(' · ');
            },
            footText: function () {
                var r = this.rec, t = this.totals();
                if (this.editable()) return (this.dirty() ? 'มีการแก้ไข · ยังไม่บันทึก · ' : '') + 'รับครั้งนี้ ' + t.n + ' รายการ · ' + fmt(t.t) + ' ' + this.baseCodes() + ' · ยังไม่เข้าสต็อกจนกว่าจะกด “รับเข้าสต็อก”';
                return this.statusLabel(r.status) + ' · ' + r.lines.length + ' รายการ · ' + fmt(t.t) + ' ' + this.baseCodes();
            },
            emptyText: function () {
                var r = this.rec;
                if (r.mode === 'PO') return this.po ? 'PO นี้ไม่มีรายการค้างรับ' : 'สแกนเลข PO หรือกด F2 เลือก PO ก่อน';
                return 'สแกนบาร์โค้ด / พิมพ์ SKU หรือกด F2';
            },

            // ---------- workflow ----------
            check: function (forPost) {
                if (this.validate(forPost)) return true;
                this.err = 'ต้องแก้: ' + this.errMsg();
                var t = this.firstBadTab(); if (t >= 0) this.goTab(t);
                return false;
            },
            saveDraft: function () {
                var self = this;
                if (!self.editable() || self.acting || !self.check(false)) return;
                self.acting = true; self.err = '';
                P.postJson('/Inbound/Receipts/Save', self.payload()).then(function (j) {
                    oms.toast('บันทึกร่างแล้ว');
                    self.orig = JSON.stringify(self.payload());
                    self.load(j.id); return self.fetchRec(j.id);
                }).catch(function (e) { self.err = e.message; }).finally(function () { self.acting = false; });
            },
            save: function () { this.saveDraft(); },
            post: function () {
                var self = this, r = self.rec;
                if (!self.editable() || self.acting || !self.check(true)) return;
                var t = self.totals();
                oms.ask({ title: 'รับเข้าสต็อก?', message: t.n + ' รายการ · ' + fmt(t.t) + ' ' + self.baseCodes() + (r.mode === 'PO' && self.po ? ' · ตาม ' + self.po.poNumber : ' · ไม่มี PO') + ' · สต็อกจะเพิ่มทันที', ok: 'รับเข้าสต็อก' })
                    .then(function (y) {
                        if (!y) return;
                        self.acting = true; self.err = '';
                        P.postJson('/Inbound/Receipts/Post', self.payload()).then(function (j) {
                            oms.toast('รับเข้าแล้ว ' + j.number);
                            self.orig = JSON.stringify(self.payload());
                            self.load(j.id); return self.fetchRec(j.id);
                        }).catch(function (e) { self.err = e.message; }).finally(function () { self.acting = false; });
                    });
            },
            discard: function () {
                var self = this, r = self.rec;
                oms.ask({ title: 'ทิ้งใบร่าง ' + r.receivingNumber + '?', message: 'ใบร่างจะถูกลบ (ยังไม่เข้าสต็อก)', ok: 'ทิ้งใบร่าง', danger: true }).then(function (y) {
                    if (!y) return;
                    P.postJson('/Inbound/Receipts/Discard/' + r.id, {}).then(function () { oms.toast('ทิ้งใบร่างแล้ว'); self.orig = JSON.stringify(self.payload()); self.open = false; self.load(); })
                        .catch(function (e) { self.err = e.message; });
                });
            },
            cancelGr: function () {
                var self = this, r = self.rec;
                oms.ask({ title: 'ยกเลิกใบรับ ' + r.receivingNumber + '?', message: 'ตัดสต็อกที่รับเข้าออก และคืนยอดค้างรับให้ PO', ok: 'ยกเลิกใบรับ', danger: true, input: { label: 'เหตุผล', placeholder: 'อย่างน้อย 3 ตัวอักษร', min: 3 } })
                    .then(function (v) {
                        if (!v) return;
                        self.acting = true; self.err = '';
                        P.postJson('/Inbound/Receipts/Cancel/' + r.id, { reason: v }).then(function () { oms.toast('ยกเลิกใบรับแล้ว'); self.load(r.id); return self.fetchRec(r.id); })
                            .catch(function (e) { self.err = e.message; }).finally(function () { self.acting = false; });
                    });
            },

            listKey: function (e) {
                var self = this;
                if (self.pk.open || self.pp.open) return;
                if (self.open && !document.querySelector('.mdl, .kb')) {
                    if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') { e.preventDefault(); self.post(); return; }
                    if (e.key === 'F2') { e.preventDefault(); if (self.rec.mode === 'PO') self.openPoPicker(); else self.openPicker(); return; }
                    if (e.altKey && (e.key === 'f' || e.key === 'F')) { e.preventDefault(); self.fillAll(); return; }
                    if (e.key === 'Delete' && self.editable() && self.rec.mode === 'Blind' && self.lineIdx >= 0 && !typing(e)) { e.preventDefault(); self.delLine(self.lineIdx); return; }
                }
                baseKey.call(self, e);
            }
        });
    };
})();
