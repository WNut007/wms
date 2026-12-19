// Receive page (approved mockups 28 / 29 / 30): list -> pane. Mode "by PO" = F2 / scan a PO,
// pull its remaining lines, type what arrived (Alt+F fills everything remaining); mode "blind" =
// reason + scan / F2 SKUs. Entry in Pack Key units, posted in base units. Lot / date inputs
// follow the product's lot template. Uses listPane from wms-master.js.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var EMPTY = '00000000-0000-0000-0000-000000000000';
    // Lot attribute columns: ExpiryDate / ManufactureDate bind to the line fields, the rest to line.attrs[key]
    var LOT_SUB = { ExpiryDate: 'EXPIRY', ManufactureDate: 'MFG', SupplierLotNumber: 'SUPPLIER LOT' };
    function lotSub(f) { return LOT_SUB[f.key] || (/^Attr(\d\d)$/.test(f.key) ? 'LOT ' + (+f.key.slice(4)) : f.key); }
    // Y/M/D/N = digit, A = letter, # = letter or digit, anything else = itself; same length
    function patOk(v, p) {
        if (!p) return true; if (v.length !== p.length) return false;
        for (var i = 0; i < p.length; i++) {
            var c = p[i], x = v[i];
            if ('YMDN'.indexOf(c) >= 0) { if (!/[0-9]/.test(x)) return false; }
            else if (c === 'A') { if (!/[A-Za-z]/.test(x)) return false; }
            else if (c === '#') { if (!/[A-Za-z0-9]/.test(x)) return false; }
            else if (c !== x) return false;
        }
        return true;
    }
    var lcMemo = { k: null, v: [] };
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
    var low = function (s) { return String(s || '').toUpperCase(); };
    var newKey = function () { return (window.crypto && crypto.randomUUID ? crypto.randomUUID() : 'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, function (c) { var r = Math.random() * 16 | 0; return (c === 'x' ? r : (r & 3 | 8)).toString(16); })); };
    var today = function () { return new Date().toISOString().slice(0, 10); };

    var STATUS = { Draft: ['ร่าง', 'mute'], Posted: ['รับเข้าแล้ว', 'ok'], Cancelled: ['ยกเลิก', 'mute'] };
    var ASN_ST = { Draft: ['ร่าง', 'mute'], Expected: ['รอของเข้า', 'info'], Receiving: ['กำลังรับ', 'warn'], Received: ['รับครบ', 'ok'], ShortReceived: ['รับไม่ครบ', 'warn'], Cancelled: ['ยกเลิก', 'mute'] };
    var hm = function () { var d = new Date(); return String(d.getHours()).padStart(2, '0') + ':' + String(d.getMinutes()).padStart(2, '0'); };
    var PO_ST = { Draft: ['ร่าง', 'mute'], Open: ['เปิด · รอรับ', 'info'], Receiving: ['รับบางส่วน', 'warn'], Closed: ['รับครบ', 'ok'], ShortClosed: ['ปิดแบบขาด', 'mute'], Cancelled: ['ยกเลิก', 'mute'] };

    var KEYS = [
        ['แผง', [['Ctrl+1..3', 'ไปที่กล่อง'], ['F11', 'เต็มจอ ↔ แผงข้าง'], ['Alt+←', 'ฟอร์มเต็ม: ปิดกลับไปหน้ารายการ'], ['Alt+↑ / Alt+↓', 'ใบก่อนหน้า / ถัดไป'], ['Esc', 'ปิด (ถามก่อนถ้ายังไม่บันทึก)']]],
        ['บันทึก', [['Ctrl+S', 'บันทึกร่าง'], ['Ctrl+Enter', 'รับเข้าสต็อก']]],
        ['รับตาม PO', [['F2', 'เลือก PO (หรือค้นหา SKU ในแบบไม่มี PO)'], ['สแกน PO + Enter', 'ดึงรายการค้างรับ'], ['Alt+F', 'เติมจำนวนค้างรับทั้งหมด'], ['สแกน SKU + Enter', 'ไปที่บรรทัดนั้น'], ['Enter ในช่องจำนวน', 'ไปบรรทัดถัดไป']]],
        ['รับตาม ASN', [['F2', 'เลือก ASN'], ['สแกน ASN / ใบส่งของ / LPN', 'ดึงรายการตาม ASN'], ['สแกน LPN + Enter', 'ยืนยันทั้งพาเลทตาม ASN'], ['Alt+F', 'ยืนยันทุก LPN ตาม ASN']]],
        ['ใบรับที่โพสต์แล้ว', [['Alt+L', 'ผูก PO (ใบรับที่ไม่มี PO)'], ['F2 ในหน้าต่างผูก', 'เลือก PO'], ['Ctrl+Enter ในหน้าต่างผูก', 'ผูก']]],
        ['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิดใบรับ'], ['N', 'รับสินค้าใหม่']]]
    ];

    window.receiptPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.gr.full', dataUrl: '/Inbound/Receipts/Data', getUrl: '/Inbound/Receipts/Get/', histUrl: '/Inbound/Receipts/History/', saveUrl: '/Inbound/Receipts/Save', histTab: 2 });
        if (localStorage.getItem('wms.gr.full') === null) base.full = true;
        var baseDirty = base.dirty, baseKey = base.listKey;
        return Object.assign(base, P.skuAc({
            url: function (q) { return '/Inbound/Receipts/Products?' + new URLSearchParams({ owner: this.rec.ownerId, q: q, take: 30 }).toString(); },
            rows: function (j) { this.setUnits(j.units); this.setRules(j.rules); return j.rows; },
            // the list only for receipts without PO; PO / ASN mode: Enter = jump to the scanned line
            ready: function () { return this.rec.mode === 'Blind' && !!this.rec.ownerId; },
            pick: 'addProduct', code: function (r) { return r.code; }, name: function (r) { return r.name; },
            cols: [
                { h: 'รหัสสินค้า', f: function (r) { return r.code; }, cls: 'mono' },
                { h: 'ชื่อสินค้า', f: function (r) { return r.name; } },
                { h: 'บาร์โค้ด', f: function (r) { return r.matchedBarcode || r.barcode; }, cls: 'mono dim' },
                { h: 'Pack Key', f: function (r) { return r.packKeyCode; }, cls: 'mono' },
                { h: 'หน่วย', f: function (r) { var us = this.unitsOf(r.productId); return us.length ? us.map(function (u) { return u.code + (u.qtyPerBase !== 1 ? ' ×' + fmt(u.qtyPerBase) : ''); }).join(' · ') : r.baseUomCode; } },
                { h: 'ติดตาม', f: function (r) { return { Lot: 'Lot', LotAndSerial: 'Lot + Serial' }[r.trackingMethod] || ''; } }
            ]
        }), {
            cfg: cfg, mode: '', owner: '', wh: '', counts: {}, units: {}, rules: {}, rulesV: 0, snCount: {}, locs: [], locsFor: '', po: null, poScan: '', lq: '', lineIdx: -1, acting: false,
            ent: { scan: '', pick: null },
            pp: { open: false, q: '', owner: '', wh: '', rows: [], idx: 0, loading: false, slow: false },
            pk: { open: false, q: '', rows: [], idx: 0, loading: false },
            asn: null, asnScan: '', lpnTime: {},
            ap: { open: false, q: '', wh: '', rows: [], idx: 0, loading: false, slow: false },
            lk: { open: false, q: '', po: null, lines: [], items: [] }, ppFor: '',
            init: function () {
                var self = this, u = new URLSearchParams(location.search);
                self.q = u.get('q') || '';
                P.keys = KEYS;
                P.ctx = function () {
                    if (!self.open || !self.rec) return null;
                    return self.isNew ? { rec: 'รับสินค้า', isNew: true } : { rec: self.rec.receivingNumber + ' (' + self.statusLabel(self.rec.status) + ')' };
                };
                P.histSkip = { ReceivingHeaderId: 1, CancelledBy: 1, UomId: 1, ProductId: 1, OwnerId: 1, LotId: 1, PalletId: 1, PurchaseOrderLineId: 1, LinkedBy: 1, AsnLineId: 1 };
                P.histResolve = function (f, v) {
                    if (/At$/.test(f) && v) return when(v);
                    if (/Date$/.test(f) && v) return dmy(v);
                    if (f === 'WarehouseId') return self.whCode(v);
                    if (f === 'PurchaseOrderId') { var k0 = String(v).toUpperCase(), pl = (self.rec ? self.rec.lines : []).find(function (l) { return l.purchaseOrderId && String(l.purchaseOrderId).toUpperCase() === k0; }); return pl ? pl.poNumber : (self.po && String(self.po.id).toUpperCase() === k0 ? self.po.poNumber : 'PO ที่ผูกไว้เดิม'); }
                    if (f === 'AsnId') return self.asn && String(self.asn.id).toUpperCase() === String(v).toUpperCase() ? self.asn.asnNumber : 'ASN';
                    if (f === 'EntryUomId') { var k = String(v).toUpperCase(), c = null; Object.keys(self.units).some(function (p) { var x = self.units[p].find(function (u) { return String(u.uomId).toUpperCase() === k; }); if (x) c = x.code; return !!x; }); return c; }
                    if (f === 'Status') return STATUS[v] ? STATUS[v][0] : null;
                    if (f === 'Mode') return self.modeLabel(v);
                    if (f === 'LocationId') { var l = self.locs.find(function (x) { return x.id.toUpperCase() === String(v).toUpperCase(); }); return l && l.code; }
                    if (/^-?\d+\.\d+$/.test(String(v))) return fmt(v);
                    return null;
                };
                self.load().then(function () {
                    if (u.get('id')) self.fetchRec(u.get('id')).then(function () { if (u.get('link') && self.rec && self.rec.status === 'Posted') self.openLink(u.get('link')); });
                    else if (u.get('new')) self.add().then(function (y) {
                        if (y && u.get('po')) self.loadPo(u.get('po'));
                        if (y && u.get('asn')) { self.rec.mode = 'ASN'; self.loadAsn(u.get('asn')); }
                    });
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
            asnLabel: function (s) { return (ASN_ST[s] || [s])[0]; },
            asnChip: function (s) { return (ASN_ST[s] || [s, 'mute'])[1]; },
            modeLabel: function (m) { return ({ PO: 'ตาม PO', Blind: 'ไม่มี PO', ASN: 'ตาม ASN' })[m] || m; },
            pct: function (a, b) { return b > 0 ? Math.min(100, Math.round(a / b * 100)) : 0; },
            fmt: fmt, dmy: dmy, when: when, num: num,
            editable: function () { return !!this.rec && this.rec.status === 'Draft'; },
            dirty: function () { return this.editable() && baseDirty.call(this); },

            // ---------- record ----------
            setUnits: function (units) { var self = this; (units || []).forEach(function (u) { var a = self.units[u.productId] = self.units[u.productId] || []; if (!a.some(function (x) { return x.uomId === u.uomId; })) a.push(u); }); Object.keys(self.units).forEach(function (k) { self.units[k].sort(function (a, b) { return a.levelNo - b.levelNo; }); }); },
            setRules: function (rules) { var self = this; (rules || []).forEach(function (r) { var m = {}; (r.fields || []).forEach(function (f) { m[f.key] = f; }); r.fmap = m; self.rules[r.productId] = r; }); self.rulesV = (self.rulesV || 0) + 1; },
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
                        if (had) ['lineKey', 'entryQuantity', 'entryUomId', 'locationId', 'lotNumber', 'manufactureDate', 'expiryDate', 'palletNumber', 'attrs'].forEach(function (k) { fresh[k] = had[k]; });
                        return fresh;
                    });
                }
                self.asn = j.asn || null; self.lpnTime = {};
                if (d.mode === 'ASN' && j.asn) {
                    var byAl = {}; lines.forEach(function (l) { if (l.asnLineId) byAl[l.asnLineId] = l; });
                    if (d.status === 'Draft') {
                        lines = j.asn.lines.filter(function (al) { return al.receivedQuantity < al.quantity || byAl[al.id]; }).map(function (al) {
                            var fresh = self.asnLineToLine(al, str(d.defaultLocationId)), had = byAl[al.id];
                            if (had) ['lineKey', 'entryQuantity', 'entryUomId', 'locationId', 'lotNumber', 'manufactureDate', 'expiryDate', 'palletNumber', 'attrs'].forEach(function (k) { fresh[k] = had[k]; });
                            return fresh;
                        });
                    } else lines.forEach(function (l) { var al = j.asn.lines.find(function (a) { return a.id === l.asnLineId; }); if (al) l.lpnType = al.lpnType; });
                }
                self.snCount = Object.assign({}, j.serialCounts || {});
                self.asnScan = j.asn ? j.asn.asnNumber : '';
                self.poScan = d.poNumber || '';
                return {
                    id: d.id, receivingNumber: d.receivingNumber, status: d.status, mode: d.mode, purchaseOrderId: str(d.purchaseOrderId), ownerId: str(d.ownerId),
                    warehouseId: str(d.warehouseId), receivedAt: localInput(d.receivedAt), blindReason: str(d.blindReason), vehicleRef: str(d.vehicleRef),
                    notes: str(d.notes), defaultLocationId: str(d.defaultLocationId), createdByName: d.createdByName, cancelReason: d.cancelReason, lines: lines,
                    asnId: str(d.asnId), asnCloseReason: d.asnCloseReason || '' 
                };
            },
            mapLine: function (l) {
                return {
                    key: l.id || ('n' + Math.random()), id: l.id, lineKey: l.lineKey || newKey(), poNumber: l.poNumber, purchaseOrderId: l.purchaseOrderId, linkedAt: l.linkedAt, asnLineId: l.asnLineId,
                    asnQty: l.asnQuantity, purchaseOrderLineId: l.purchaseOrderLineId, poLineNumber: l.poLineNumber, productId: l.productId,
                    productCode: l.productCode, productName: l.productName, baseUomCode: l.baseUomCode, entryUomId: str(l.entryUomId || l.uomId),
                    entryUomCode: l.entryUomCode, entryQuantity: l.entryQuantity != null ? String(l.entryQuantity) : String(l.receivedQuantity),
                    receivedQuantity: l.receivedQuantity, locationId: str(l.locationId), locationCode: l.locationCode, lotNumber: str(l.lotNumber),
                    manufactureDate: day(l.manufactureDate), expiryDate: day(l.expiryDate), palletNumber: str(l.palletNumber), attrs: Object.assign({}, l.attrs || {}),
                    ordered: l.ordered, receivedBefore: l.receivedBefore,
                    kitProductId: l.kitProductId || null, kitCode: l.kitCode, kitName: l.kitName, kitGroupNo: l.kitGroupNo || null, qtyPerKit: l.qtyPerKit || null, kitGot: l.kitQuantity
                };
            },
            poLineToLine: function (pl, loc) {
                return {
                    key: 'p' + pl.purchaseOrderLineId, lineKey: newKey(), purchaseOrderLineId: pl.purchaseOrderLineId, poLineNumber: pl.lineNumber, productId: pl.productId,
                    productCode: pl.productCode, productName: pl.productName, baseUomCode: pl.baseUomCode, entryUomId: str(pl.orderUomId || pl.uomId),
                    entryQuantity: '', locationId: loc || '', lotNumber: '', manufactureDate: '', expiryDate: '', palletNumber: '', attrs: {},
                    ordered: pl.ordered, receivedBefore: pl.received, expectedLot: pl.expectedLot, expectedExpiry: pl.expectedExpiry,
                    kitProductId: pl.kitProductId || null, kitCode: pl.kitCode, kitName: pl.kitName, kitGroupNo: pl.kitGroupNo || null, qtyPerKit: pl.qtyPerKit || null, kitOrdered: pl.kitQuantity
                };
            },
            asnLineToLine: function (al, loc) {
                var self = this, left = Math.max(0, r4(al.quantity - (al.receivedQuantity || 0)));
                return {
                    key: 'a' + al.id, lineKey: newKey(), asnLineId: al.id, asnQty: left, purchaseOrderLineId: al.purchaseOrderLineId, poNumber: al.poNumber, poLineNumber: al.poLineNumber,
                    productId: al.productId, productCode: al.productCode, productName: al.productName, baseUomCode: al.baseUomCode,
                    entryUomId: str(al.entryUomId || al.uomId), entryQuantity: '', locationId: loc || '', lotNumber: str(al.lotNumber),
                    manufactureDate: day(al.manufactureDate), expiryDate: day(al.expiryDate), palletNumber: str(al.lpnNumber), lpnType: al.lpnType, attrs: {},
                    kitProductId: al.kitProductId || null, kitCode: al.kitCode, kitName: al.kitName, kitGroupNo: al.kitGroupNo || null, qtyPerKit: al.qtyPerKit || null, kitOrdered: al.kitQuantity
                };
            },
            afterOpen: function () { this.lineIdx = -1; this.lq = ''; this.ent.scan = ''; this.loadLocs(); },
            add: function () {
                var self = this;
                return self.guard().then(function (y) {
                    if (!y) return false;
                    self.units = {}; self.rules = {}; self.po = null; self.poScan = ''; self.asn = null; self.asnScan = ''; self.lpnTime = {};
                    var wh = self.cfg.currentWh && self.find(self.cfg.warehouses, self.cfg.currentWh);
                    self.startNew({
                        id: null, receivingNumber: '', status: 'Draft', mode: 'PO', purchaseOrderId: '', ownerId: '', warehouseId: wh ? wh.id : '',
                        receivedAt: localInput(null), blindReason: '', vehicleRef: '', notes: '', defaultLocationId: '', lines: [], asnId: '', asnCloseReason: ''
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
                    asnId: r.mode === 'ASN' ? nul(r.asnId) : null, asnCloseReason: nul(r.asnCloseReason),
                    lines: r.lines.filter(function (l) { return num(l.entryQuantity) !== null; }).map(function (l) {
                        return {
                            lineKey: l.lineKey || (l.lineKey = newKey()), purchaseOrderLineId: l.purchaseOrderLineId || null, asnLineId: l.asnLineId || null, productId: l.productId, entryUomId: nul(l.entryUomId), entryQuantity: num(l.entryQuantity),
                            locationId: nul(l.locationId), lotNumber: nul(l.lotNumber), manufactureDate: nul(l.manufactureDate), expiryDate: nul(l.expiryDate), palletNumber: nul(l.palletNumber),
                            attrs: (function (a) { var o = {}; Object.keys(a || {}).forEach(function (k) { var v = a[k] == null ? '' : String(a[k]).trim(); if (v) o[k] = v; }); return o; })(l.attrs),
                            kitProductId: l.kitProductId || null, kitGroupNo: l.kitGroupNo || null, qtyPerKit: l.qtyPerKit || null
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
                    r.mode = m; r.lines = []; self.po = null; r.purchaseOrderId = ''; self.poScan = ''; self.asn = null; r.asnId = ''; self.asnScan = ''; self.lpnTime = {};
                    if (m !== 'Blind') { r.ownerId = ''; r.blindReason = ''; }
                    self.$nextTick(function () { var f = m === 'PO' ? self.$refs.poScan : m === 'ASN' ? self.$refs.asnScan : null; if (f) f.focus(); });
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
            ppChoose: function (r) {
                if (!r) return;
                this.pp.open = false;
                if (this.ppFor === 'link') { this.ppFor = ''; this.lkLoadPo(r.id); var self = this; self.$nextTick(function () { self.$refs.lkQ && self.$refs.lkQ.focus(); }); return; }
                this.loadPo(r.id);
            },
            ppKey: function (e) { this.modalKey(e, this.pp, this.$refs.ppQ, this.$refs.ppGrid, this.ppLoad.bind(this), this.ppChoose.bind(this)); },
            modalKey: function (e, m, qEl, grid, reload, choose) {
                var self = this;
                if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); m.open = false; if (m === self.pp) self.ppFor = ''; return; }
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

            // ---------- ASN ----------
            findAsn: function () {
                var self = this, q = self.asnScan.trim();
                if (!q) { self.openAsnPicker(); return; }
                P.getJson('/Inbound/Receipts/OpenAsns?' + new URLSearchParams({ q: q, take: 20 }).toString()).then(function (rows) {
                    var exact = rows.filter(function (r) { return low(r.asnNumber) === low(q) || low(r.supplierRef) === low(q); });
                    if (exact.length === 1) self.loadAsn(exact[0].id);
                    else if (rows.length === 1) self.loadAsn(rows[0].id, q);
                    else if (!rows.length) oms.toast('ไม่พบ ASN ที่รอของเข้า: ' + q);
                    else self.openAsnPicker(q);
                }).catch(function (e) { oms.toast(e.message); });
            },
            loadAsn: function (id, lpn) {
                var self = this;
                var go = function () {
                    P.getJson('/Inbound/Receipts/AsnLines/' + id).then(function (j) {
                        var r = self.rec, a = j.asn;
                        if (!r) return;
                        if (!['Expected', 'Receiving'].includes(a.status)) { oms.toast('ASN ' + a.asnNumber + ' ไม่ได้รอรับ (' + self.asnLabel(a.status) + ')'); return; }
                        self.asn = a; self.setUnits(j.units); self.setRules(j.rules); self.lpnTime = {};
                        r.mode = 'ASN'; r.asnId = a.id; r.ownerId = a.ownerId; r.warehouseId = a.warehouseId; r.purchaseOrderId = '';
                        if (!r.vehicleRef) r.vehicleRef = a.vehicleRef || a.supplierRef || '';
                        self.asnScan = a.asnNumber;
                        var e = Object.assign({}, self.errs); delete e.asn; delete e.owner; delete e.wh; self.errs = e;
                        self.loadLocs().then(function () {
                            r.lines = a.lines.filter(function (al) { return al.receivedQuantity < al.quantity; }).map(function (al) { return self.asnLineToLine(al, r.defaultLocationId); });
                            if (!r.lines.length) oms.toast('ASN นี้ไม่มีรายการค้างรับ');
                            self.goTab(1);
                            if (lpn && r.lines.some(function (l) { return low(l.palletNumber) === low(lpn); })) self.confirmLpn(lpn);
                            self.$nextTick(function () { self.$refs.lpnScan && self.$refs.lpnScan.focus(); });
                        });
                    }).catch(function (e) { oms.toast(e.message); });
                };
                if (self.rec.lines.some(function (l) { return num(l.entryQuantity) > 0; }))
                    oms.ask({ title: 'เปลี่ยน ASN?', message: 'จำนวนที่ใส่ไว้จะถูกล้าง', ok: 'เปลี่ยน ASN', danger: true }).then(function (y) { if (y) go(); });
                else go();
            },
            asnPos: function () { var s = {}; (this.asn ? this.asn.lines : []).forEach(function (l) { s[l.poNumber] = 1; }); return Object.keys(s); },
            openAsnPicker: function (q) {
                if (!this.editable()) return;
                var self = this, ap = self.ap;
                ap.open = true; ap.q = q || ''; ap.idx = 0; ap.rows = []; ap.wh = self.rec.warehouseId || '';
                self.apLoad();
                self.$nextTick(function () { self.$refs.apQ && self.$refs.apQ.focus(); });
            },
            apLoad: function () {
                var self = this, ap = self.ap, p = { take: 200 };
                if (ap.q) p.q = ap.q; if (ap.wh) p.wh = ap.wh;
                ap.loading = true;
                var pr = P.getJson('/Inbound/Receipts/OpenAsns?' + new URLSearchParams(p).toString());
                P.slow(pr, function (v) { ap.slow = v; });
                pr.then(function (rows) { ap.rows = rows; ap.idx = 0; }).catch(function (e) { oms.toast(e.message); }).finally(function () { ap.loading = false; });
            },
            apChoose: function (r) { if (!r) return; this.ap.open = false; this.loadAsn(r.id); },
            apKey: function (e) { this.modalKey(e, this.ap, this.$refs.apQ, this.$refs.apGrid, this.apLoad.bind(this), this.apChoose.bind(this)); },
            // fill a line with what the ASN announced, in the line's unit when it divides, else base
            fillAsn: function (l) {
                if (l.asnQty == null) return;
                var f = this.factor(l.productId, l.entryUomId);
                if (f > 1 && r4(l.asnQty / f) === Math.round(l.asnQty / f)) { l.entryQuantity = String(r4(l.asnQty / f)); return; }
                var baseU = this.unitsOf(l.productId).find(function (u) { return u.qtyPerBase === 1; });
                if (baseU) l.entryUomId = baseU.uomId;
                l.entryQuantity = String(l.asnQty);
            },
            confirmLpn: function (lpn) {
                var self = this, n = 0;
                self.rec.lines.forEach(function (l) { if (low(l.palletNumber) === low(lpn)) { self.fillAsn(l); n++; } });
                if (!n) return false;
                var t = Object.assign({}, self.lpnTime); t[low(lpn)] = hm(); self.lpnTime = t;
                if (self.errs.lines) { var e = Object.assign({}, self.errs); delete e.lines; self.errs = e; }
                oms.toast('ยืนยัน ' + lpn + ' ตาม ASN · ' + n + ' รายการ');
                return true;
            },
            asnProg: function () {
                var self = this, g = {}, got = 0, want = 0, diff = 0;
                (self.rec ? self.rec.lines : []).forEach(function (l) {
                    var k = low(l.palletNumber) || '-', b = self.baseOf(l), q = num(l.entryQuantity);
                    g[k] = g[k] || { all: 0, done: 0 }; g[k].all++; if (q !== null) g[k].done++;
                    got += b; want += l.asnQty || 0;
                    if (q !== null && b !== l.asnQty) diff++;
                });
                var ks = Object.keys(g);
                return { lpn: ks.length, lpnDone: ks.filter(function (k) { return g[k].done === g[k].all; }).length, got: r4(got), want: r4(want), diff: diff };
            },
            asnShort: function () {
                var self = this, n = 0, q = 0, lp = [];
                self.rec.lines.forEach(function (l) {
                    var b = self.baseOf(l);
                    if (b < (l.asnQty || 0)) { n++; q += l.asnQty - b; if (num(l.entryQuantity) === null && l.palletNumber && lp.indexOf(l.palletNumber) < 0) lp.push(l.palletNumber); }
                });
                return { n: n, q: r4(q), lpns: lp };
            },
            viewGroups: function () {
                var self = this, ls = self.viewLines(), groups;
                if (self.rec.mode !== 'ASN') groups = [{ key: 'all', lpn: null, rows: ls }];
                else {
                    var map = {}; groups = [];
                    ls.forEach(function (x) {
                        var k = x.l.palletNumber || '';
                        if (!map[k]) { map[k] = { key: k || '-', lpn: k, type: x.l.lpnType, rows: [] }; groups.push(map[k]); }
                        map[k].rows.push(x);
                    });
                }
                // flat render list (one tbody each): LPN header, then plain lines, kit parts together under a kit band
                var out = [];
                groups.forEach(function (g) {
                    if (g.lpn !== null) out.push({ key: 'h' + g.key, lpn: g.lpn, type: g.type, all: g.rows, rows: [] });
                    var kits = {};
                    g.rows.forEach(function (x) {
                        var k = x.l.kitGroupNo;
                        if (!k) { out.push({ key: 'l' + x.l.key, lpn: null, rows: [x] }); return; }
                        if (!kits[k]) { kits[k] = { key: 'k' + g.key + '.' + k, lpn: null, kit: x.l, rows: [] }; out.push(kits[k]); }
                        kits[k].rows.push(x);
                    });
                });
                return out;
            },
            kitLines: function (g) { return this.rec.lines.filter(function (l) { return l.kitGroupNo === g; }); },
            // whole kits in this receipt = min over parts of (base qty / per kit); posted receipts use the saved count
            kitGot: function (g) {
                var self = this, ls = self.kitLines(g);
                if (!ls.length) return 0;
                if (!self.editable()) return ls[0].kitGot || 0;
                return Math.floor(Math.min.apply(null, ls.map(function (l) { return self.baseOf(l) / (l.qtyPerKit || 1); })) + 1e-9);
            },
            // parts below the fullest part (the ones that keep the kit count down)
            kitShort: function (g) {
                var self = this, ls = self.kitLines(g), hi = Math.max.apply(null, ls.map(function (l) { return self.baseOf(l) / (l.qtyPerKit || 1); }));
                return hi > 0 ? ls.filter(function (l) { return self.baseOf(l) / (l.qtyPerKit || 1) < hi - 1e-9; }).length : 0;
            },
            kitBaseUnit: function (l) { var u = this.unitsOf(l.productId).find(function (x) { return x.qtyPerBase === 1; }); if (u) l.entryUomId = u.uomId; },
            kitFill: function (g, v, ev) {
                var self = this, q = num(v);
                if (q === null) return;
                if (!(q >= 0) || q !== Math.floor(q)) { oms.toast('จำนวนชุดต้องเป็นจำนวนเต็ม'); if (ev) ev.target.value = ''; return; }
                self.kitLines(g).forEach(function (l) { self.kitBaseUnit(l); l.entryQuantity = String(r4(q * l.qtyPerKit)); });
                if (ev) ev.target.value = '';
                oms.toast('ใส่ ' + q + ' ชุด ให้ชิ้นส่วนทุกตัว');
            },
            kitAddOne: function (g) {
                var self = this;
                self.kitLines(g).forEach(function (l) { self.kitBaseUnit(l); l.entryQuantity = String(r4(self.baseOf(l) + l.qtyPerKit)); });
            },
            delKit: function (g) {
                var self = this, ls = self.kitLines(g);
                oms.ask({ title: 'ลบทั้งชุด?', message: 'ลบ ' + ls[0].kitCode + ' และชิ้นส่วน ' + ls.length + ' รายการออกจากใบรับ', ok: 'ลบทั้งชุด', danger: true })
                    .then(function (y) { if (y) { self.rec.lines = self.rec.lines.filter(function (l) { return l.kitGroupNo !== g; }); self.lineIdx = -1; } });
            },
            grpDone: function (g) { g = { rows: g.all || g.rows }; var self = this; return g.rows.length > 0 && g.rows.every(function (x) { return num(x.l.entryQuantity) !== null || (!self.editable() && x.l.receivedQuantity > 0); }); },
            grpText: function (g) {
                g = { lpn: g.lpn, rows: g.all || g.rows };
                if (!this.editable()) return g.rows.length + ' รายการ';
                var t = this.lpnTime[low(g.lpn)];
                return g.rows.length + ' รายการ · ' + (this.grpDone(g) ? 'สแกนแล้ว' + (t ? ' ' + t : '') : 'ยังไม่สแกน');
            },
            lineCls: function (x) {
                var c = { lsel: this.lineIdx === x.i, nz: this.editable() && num(x.l.entryQuantity) > 0 };
                if (this.editable() && this.rec.mode === 'ASN' && num(x.l.entryQuantity) !== null) { if (this.baseOf(x.l) === x.l.asnQty) c.scn = true; else c.diff = true; }
                return c;
            },

            // ---------- link a posted blind receipt to a PO later ----------
            unlinkedCount: function () { return this.rec ? this.rec.lines.filter(function (l) { return !l.purchaseOrderLineId; }).length : 0; },
            linkedCount: function () { return this.rec ? this.rec.lines.filter(function (l) { return l.linkedAt; }).length : 0; },
            openLink: function (poId) {
                var self = this, lk = self.lk;
                if (!self.rec || self.rec.status !== 'Posted' || !self.unlinkedCount()) return;
                lk.open = true; lk.q = ''; lk.po = null; lk.lines = []; lk.items = [];
                if (poId) self.lkLoadPo(poId);
                self.$nextTick(function () { self.$refs.lkQ && self.$refs.lkQ.focus(); });
            },
            lkFind: function () {
                var self = this, q = self.lk.q.trim();
                if (!q) { self.lkPick(); return; }
                P.getJson('/Inbound/Receipts/OpenPos?' + new URLSearchParams({ q: q, owner: self.rec.ownerId, wh: self.rec.warehouseId, take: 20 }).toString()).then(function (rows) {
                    var exact = rows.filter(function (r) { return low(r.poNumber) === low(q) || low(r.externalRef) === low(q); });
                    if (exact.length === 1) self.lkLoadPo(exact[0].id);
                    else if (rows.length === 1) self.lkLoadPo(rows[0].id);
                    else if (!rows.length) oms.toast('ไม่พบ PO ที่รอรับของ ' + self.ownerCode(self.rec.ownerId) + ': ' + q);
                    else self.lkPick(q);
                }).catch(function (e) { oms.toast(e.message); });
            },
            lkPick: function (q) {
                var self = this, pp = self.pp;
                self.ppFor = 'link';
                pp.open = true; pp.q = q || ''; pp.idx = 0; pp.rows = []; pp.owner = self.rec.ownerId; pp.wh = self.rec.warehouseId;
                self.ppLoad();
                self.$nextTick(function () { self.$refs.ppQ && self.$refs.ppQ.focus(); });
            },
            lkLoadPo: function (id) {
                var self = this, lk = self.lk;
                P.getJson('/Inbound/Receipts/PoLines/' + id).then(function (j) {
                    if (low(j.po.ownerId) !== low(self.rec.ownerId) || low(j.po.warehouseId) !== low(self.rec.warehouseId)) { oms.toast('PO ' + j.po.poNumber + ' เป็นของ Storer / คลังอื่น'); return; }
                    if (!['Open', 'Receiving'].includes(j.po.status)) { oms.toast('PO ' + j.po.poNumber + ' ไม่ได้รอรับ'); return; }
                    lk.po = j.po; lk.lines = j.lines; lk.q = j.po.poNumber;
                    lk.items = self.rec.lines.filter(function (l) { return !l.purchaseOrderLineId; }).map(function (l) {
                        return { lineId: l.id, productId: l.productId, productCode: l.productCode, productName: l.productName, qty: l.receivedQuantity, baseUomCode: l.baseUomCode, plId: '', take: '' };
                    });
                    // auto-match: same SKU, most remaining first; earlier items use up what is left
                    lk.items.forEach(function (it) {
                        var c = self.lkCands(it).map(function (pl) { return { pl: pl, left: self.lkMax(Object.assign({}, it, { plId: pl.purchaseOrderLineId })) }; })
                            .filter(function (x) { return x.left > 0; }).sort(function (a, b) { return b.left - a.left; })[0];
                        if (c) { it.plId = c.pl.purchaseOrderLineId; it.take = String(self.lkDefault(it)); }
                    });
                }).catch(function (e) { oms.toast(e.message); });
            },
            lkCands: function (it) { return this.lk.lines.filter(function (pl) { return pl.productId === it.productId && pl.status !== 'Cancelled'; }); },
            lkPl: function (it) { return this.lk.lines.find(function (pl) { return pl.purchaseOrderLineId === it.plId; }); },
            // still expected on the PO line before this item (other items of this link come first)
            lkBefore: function (it) {
                var pl = this.lkPl(it); if (!pl) return 0;
                var used = 0; this.lk.items.some(function (x) { if (x === it) return true; if (x.plId === it.plId) used += num(x.take) || 0; return false; });
                return Math.max(0, r4(pl.ordered - pl.received - used));
            },
            lkMax: function (it) {
                var pl = this.lkPl(it); if (!pl) return 0;
                var lim = r4(pl.ordered * (1 + (this.lk.po.overReceivePct || 0) / 100)), used = 0;
                this.lk.items.some(function (x) { if (x === it) return true; if (x.plId === it.plId) used += num(x.take) || 0; return false; });
                return Math.max(0, Math.min(it.qty, r4(lim - pl.received - used)));
            },
            lkDefault: function (it) { return it.plId ? Math.min(it.qty, Math.max(this.lkBefore(it), 0)) || this.lkMax(it) : 0; },
            lkState: function (it) {
                if (!it.plId) return 'none';
                var q = num(it.take);
                if (!(q > 0) || q > this.lkMax(it) + 1e-9) return 'err';
                return q < it.qty ? 'part' : 'ok';
            },
            lkCount: function () { var self = this; return self.lk.items.filter(function (it) { var s = self.lkState(it); return s === 'ok' || s === 'part'; }).length; },
            lkBad: function () { var self = this; return self.lk.items.some(function (it) { return self.lkState(it) === 'err'; }); },
            lkTotal: function () { var self = this; return r4(self.lk.items.reduce(function (a, it) { var s = self.lkState(it); return a + (s === 'ok' || s === 'part' ? num(it.take) : 0); }, 0)); },
            lkNote: function () {
                var r = this.rec;
                return 'ผูกแล้ว: ยอดรับของ ' + this.lk.po.poNumber + ' เพิ่ม ' + fmt(this.lkTotal()) + ' ' + this.baseCodes() + ' · สต็อกไม่เปลี่ยน (รับเข้าไปแล้ว) · ใบรับยังเก็บเหตุผล "' + (r.blindReason || '—') + '" ไว้ · ยกเลิกการผูกได้ถ้ายังไม่ปิด PO';
            },
            lkSave: function () {
                var self = this, lk = self.lk, r = self.rec;
                if (!lk.po || !self.lkCount() || self.lkBad() || self.acting) return;
                var items = lk.items.filter(function (it) { var s = self.lkState(it); return s === 'ok' || s === 'part'; })
                    .map(function (it) { return { receivingLineId: it.lineId, purchaseOrderLineId: it.plId, quantity: num(it.take) }; });
                self.acting = true;
                P.postJson('/Inbound/Receipts/Link/' + r.id, { purchaseOrderId: lk.po.id, items: items }).then(function () {
                    oms.toast('ผูก ' + items.length + ' รายการเข้า ' + lk.po.poNumber + ' แล้ว');
                    lk.open = false; self.load(r.id); return self.fetchRec(r.id);
                }).catch(function (e) { oms.toast(e.message); }).finally(function () { self.acting = false; });
            },
            lkKey: function (e) {
                if (this.pp.open) return;
                if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); this.lk.open = false; return; }
                if (e.key === 'F2') { e.preventDefault(); e.stopPropagation(); this.lkPick(); return; }
                if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') { e.preventDefault(); e.stopPropagation(); this.lkSave(); }
            },
            unlink: function () {
                var self = this, r = self.rec, pos = {};
                r.lines.forEach(function (l) { if (l.linkedAt && l.poNumber) pos[l.poNumber] = 1; });
                oms.ask({ title: 'ยกเลิกการผูก PO?', message: self.linkedCount() + ' รายการที่ผูกภายหลังกับ ' + Object.keys(pos).join(', ') + ' จะกลับเป็นไม่มี PO · ยอดรับของ PO ลดลง · สต็อกไม่เปลี่ยน', ok: 'ยกเลิกการผูก', danger: true })
                    .then(function (y) {
                        if (!y) return;
                        self.acting = true;
                        P.postJson('/Inbound/Receipts/Unlink/' + r.id, {}).then(function () { oms.toast('ยกเลิกการผูกแล้ว'); self.load(r.id); return self.fetchRec(r.id); })
                            .catch(function (e) { self.err = e.message; }).finally(function () { self.acting = false; });
                    });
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
            lotOn: function (l) { var r = this.rule(l); return r.lot || this.fieldOn(l, 'exp') || this.fieldOn(l, 'mfg') || !!(r.fields && r.fields.length); },
            // union of the lot fields shown for the products on this receipt (Storer template), in template order
            lotCols: function () {
                var self = this, r = self.rec; if (!r) return [];
                var k = (self.rulesV || 0) + '|' + (r.id || 'n') + '|' + r.lines.length;
                if (lcMemo.k === k) return lcMemo.v;
                var seen = {}, out = [];
                r.lines.forEach(function (l) { var ru = self.rules[l.productId]; (ru && ru.fields || []).forEach(function (f) {
                    if (!seen[f.key]) { seen[f.key] = { key: f.key, label: f.label, sub: lotSub(f), sort: f.sort, req: false }; out.push(seen[f.key]); }
                    if (f.mode === 'Required') seen[f.key].req = true;
                }); });
                out.sort(function (a, b) { return a.sort - b.sort; });
                lcMemo.k = k; lcMemo.v = out;
                return out;
            },
            lf: function (l, key) { var ru = this.rules[l.productId]; return ru && ru.fmap ? ru.fmap[key] || null : null; },
            lv: function (l, key) { return key === 'ExpiryDate' ? l.expiryDate : key === 'ManufactureDate' ? l.manufactureDate : (l.attrs ? l.attrs[key] : '') || ''; },
            ensureAttrs: function (l) { if (!l.attrs) l.attrs = {}; return l.attrs; },
            attrMsg: function (l, key) {
                var f = this.lf(l, key); if (!f) return '';
                var v = String(this.lv(l, key) || '').trim();
                if (!v) return f.mode === 'Required' ? 'ต้องกรอก' : '';
                if (f.type === 'Number' && isNaN(Number(v))) return 'ต้องเป็นตัวเลข';
                if (f.type === 'List' && f.list && f.list.indexOf(v) < 0) return 'เลือกจากรายการ';
                if (f.max && v.length > f.max) return 'ยาวเกิน ' + f.max + ' ตัว';
                if (f.pattern && !patOk(v, f.pattern)) return 'ต้องตามรูปแบบ ' + f.pattern;
                if (key === 'ExpiryDate' && l.manufactureDate && v < l.manufactureDate) return 'ก่อนวันผลิต';
                return '';
            },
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
                if (this.rec.mode === 'ASN' && l.asnQty != null && this.editable()) {
                    return 'ASN <b>' + esc(this.inUnits(l.productId, l.asnQty)) + '</b> (' + fmt(l.asnQty) + ' ' + esc(l.baseUomCode) + ') · ' + esc(l.poNumber || '') + ' บรรทัด ' + esc(l.poLineNumber || '') +
                        (l.lotNumber ? ' · Lot ' + esc(l.lotNumber) : '') + (this.lotOn(l) ? '' : ' · ไม่ใช้ Lot');
                }
                if (!this.editable() && l.poNumber && this.rec.mode !== 'PO') return esc(l.poNumber) + ' บรรทัด ' + esc(l.poLineNumber || '') + (l.linkedAt ? ' · <span style="color:var(--info)">ผูกภายหลัง ' + esc(when(l.linkedAt)) + '</span>' : '');
                if (!this.editable() && !l.purchaseOrderLineId && this.rec.status === 'Posted') return '<span style="color:var(--warn)">ยังไม่ผูก PO</span>';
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
                if (!self.editable()) return;
                if (self.rec.mode === 'ASN') {
                    var lp = {}; self.rec.lines.forEach(function (l) { if (num(l.entryQuantity) === null) { if (l.palletNumber) lp[l.palletNumber] = 1; else self.fillAsn(l); } });
                    var ks = Object.keys(lp); ks.forEach(function (k) { var t = Object.assign({}, self.lpnTime); t[low(k)] = hm(); self.lpnTime = t; self.rec.lines.forEach(function (l) { if (l.palletNumber === k && num(l.entryQuantity) === null) self.fillAsn(l); }); });
                    oms.toast(ks.length ? 'ยืนยันตาม ASN ' + ks.length + ' LPN' : 'ทุกบรรทัดมีจำนวนแล้ว');
                    return;
                }
                if (self.rec.mode !== 'PO') return;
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
                if (l.kitGroupNo) { self.delKit(l.kitGroupNo); return; }
                oms.ask({ title: 'ลบรายการ?', message: 'ลบ ' + l.productCode + ' ออกจากใบรับ', ok: 'ลบ', danger: true })
                    .then(function (y) { if (y) { self.rec.lines.splice(i, 1); self.lineIdx = -1; } });
            },
            scan: function () {
                var self = this, q = self.ent.scan.trim(), r = self.rec;
                if (!q) { if (r.mode === 'Blind') self.openPicker(); return; }
                if (r.mode === 'ASN' && r.lines.some(function (l) { return low(l.palletNumber) === low(q); })) { self.confirmLpn(q); self.ent.scan = ''; return; }
                if (r.mode === 'Blind' && !r.ownerId) { self.errs = Object.assign({}, self.errs, { owner: 1 }); oms.toast('เลือกเจ้าของสินค้า (Storer) ก่อน'); return; }
                P.getJson('/Inbound/Receipts/Products?' + new URLSearchParams({ owner: r.ownerId, q: q, take: 20 }).toString()).then(function (j) {
                    self.setUnits(j.units); self.setRules(j.rules);
                    var exact = j.rows.filter(function (x) { return x.matchedBarcode || x.code.toLowerCase() === q.toLowerCase(); });
                    var hit = exact.length === 1 ? exact[0] : j.rows.length === 1 ? j.rows[0] : null;
                    if (hit && hit.kitType === 'Virtual') {
                        // virtual kit barcode = one whole kit: +1 kit on every part (PO / ASN: the kit group of the
                        // document with the most still to come; blind: same kit group, else explode a new one)
                        var gs = {}; r.lines.forEach(function (l) { if (l.kitProductId && low(l.kitProductId) === low(hit.productId)) gs[l.kitGroupNo] = 1; });
                        var gk = Object.keys(gs).map(Number);
                        self.ent.scan = '';
                        if (gk.length) {
                            var best = gk.sort(function (a, b) { return (self.kitLeft(b)) - (self.kitLeft(a)); })[0];
                            self.kitAddOne(best); oms.toast(hit.code + ' +1 ชุด · ครั้งนี้ ' + self.kitGot(best) + ' ชุด'); return;
                        }
                        if (r.mode !== 'Blind') { oms.toast('ชุด ' + hit.code + ' ไม่อยู่ใน' + (r.mode === 'ASN' ? ' ASN ' : ' PO ') + 'นี้'); return; }
                        self.addKit(hit); return;
                    }
                    if (r.mode === 'PO' || r.mode === 'ASN') {
                        var ids = (hit ? [hit] : j.rows).map(function (x) { return x.productId; });
                        var i = r.lines.findIndex(function (l) { return ids.indexOf(l.productId) >= 0 && self.remainingOf(l) > 0; });
                        if (i < 0) i = r.lines.findIndex(function (l) { return ids.indexOf(l.productId) >= 0; });
                        if (i < 0) { oms.toast((r.mode === 'ASN' ? 'ไม่อยู่ใน ASN นี้: ' : 'ไม่อยู่ใน PO นี้: ') + q); return; }
                        self.ent.scan = ''; self.lineIdx = i; self.lq = '';
                        self.$nextTick(function () { var tr = self.$refs.body.querySelector('.gr-g tr[data-line="' + i + '"]'); var inp = tr && tr.querySelector('.qty'); if (inp) { tr.scrollIntoView({ block: 'nearest' }); inp.focus(); inp.select(); } });
                        return;
                    }
                    if (hit) self.addProduct(hit);
                    else if (!j.rows.length) oms.toast('ไม่พบสินค้า: ' + q);
                    else self.openPicker(q);
                }).catch(function (e) { oms.toast(e.message); });
            },
            kitLeft: function (g) { var ls = this.kitLines(g), l = ls[0]; return l && l.kitOrdered ? l.kitOrdered - this.kitGot(g) : 0; },
            addKit: function (p) {
                var self = this;
                return P.getJson('/Inbound/PurchaseOrders/KitParts?' + new URLSearchParams({ owner: self.rec.ownerId, kit: p.productId }).toString()).then(function (j) {
                    self.setUnits(j.units);
                    var g = self.rec.lines.reduce(function (m, l) { return Math.max(m, l.kitGroupNo || 0); }, 0) + 1;
                    j.parts.forEach(function (c) {
                        self.rec.lines.push({
                            key: 'n' + Date.now() + Math.random(), lineKey: newKey(), purchaseOrderLineId: null, productId: c.productId, productCode: c.code, productName: c.name,
                            baseUomCode: c.baseUomCode, entryUomId: c.baseUomId, entryQuantity: String(c.qtyPerKit), locationId: self.rec.defaultLocationId,
                            lotNumber: '', manufactureDate: '', expiryDate: '', palletNumber: '', attrs: {},
                            kitProductId: p.productId, kitCode: p.code, kitName: p.name, kitGroupNo: g, qtyPerKit: c.qtyPerKit
                        });
                    });
                    self.ent.scan = '';
                    if (self.errs.lines) { var e = Object.assign({}, self.errs); delete e.lines; self.errs = e; }
                    oms.toast('แตก ' + p.code + ' เป็น ' + j.parts.length + ' ชิ้นส่วน · 1 ชุด (สแกนชุดซ้ำ = +1 ชุด)');
                }).catch(function (e) { oms.toast(e.message); });
            },
            addProduct: function (p) {
                if (p.kitType === 'Virtual') {
                    var same = this.rec.lines.find(function (l) { return l.kitProductId && low(l.kitProductId) === low(p.productId); });
                    if (same) { this.kitAddOne(same.kitGroupNo); this.ent.scan = ''; oms.toast(p.code + ' +1 ชุด · ครั้งนี้ ' + this.kitGot(same.kitGroupNo) + ' ชุด'); }
                    else this.addKit(p);
                    return;
                }
                var self = this, top = P.defUnit(self.unitsOf(p.productId), 'receive');
                self.rec.lines.push({
                    key: 'n' + Date.now() + Math.random(), lineKey: newKey(), purchaseOrderLineId: null, productId: p.productId, productCode: p.code, productName: p.name,
                    baseUomCode: p.baseUomCode, entryUomId: top ? top.uomId : p.baseUomId, entryQuantity: '', locationId: self.rec.defaultLocationId,
                    lotNumber: '', manufactureDate: '', expiryDate: '', palletNumber: '', attrs: {}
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
                if (r.mode === 'ASN' && !r.asnId) e.asn = 1;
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
                    var anyAttr = !!(l.expiryDate || l.manufactureDate) || Object.keys(l.attrs || {}).some(function (k) { return l.attrs[k] && String(l.attrs[k]).trim(); });
                    if (ru.lot && !l.lotNumber) e['lot' + i] = 1;
                    if (!l.lotNumber && anyAttr) e['lot' + i] = 1;
                    (ru.fields || []).forEach(function (f) { if (self.attrMsg(l, f.key)) e['a' + f.key + i] = 1; });
                    if (!ru.fields && ru.exp === 'Required' && !l.expiryDate) e['aExpiryDate' + i] = 1;
                    if (!ru.fields && ru.mfg === 'Required' && !l.manufactureDate) e['aManufactureDate' + i] = 1;
                });
                if (!any) e.lines = 1;
                this.errs = e;
                return !Object.keys(e).length;
            },
            errMsg: function () {
                var e = this.errs, m = [], k = Object.keys(e);
                if (e.po) m.push('เลือก PO'); if (e.asn) m.push('เลือก ASN'); if (e.reason) m.push('เหตุผลที่ไม่มี PO'); if (e.owner) m.push('เจ้าของสินค้า'); if (e.wh) m.push('คลัง');
                if (e.lines) m.push('ใส่จำนวนรับอย่างน้อย 1 รายการ');
                if (k.some(function (x) { return /^q\d/.test(x); })) m.push('จำนวน');
                if (k.some(function (x) { return /^l\d/.test(x); })) m.push('ตำแหน่ง');
                if (k.some(function (x) { return /^lot\d/.test(x); })) m.push('เลข Lot');
                if (k.some(function (x) { return /^a[A-Z]\w*\d+$/.test(x); })) m.push('ข้อมูล Lot');
                return m.join(' · ');
            },
            firstBadTab: function () { var e = this.errs; if (e.po || e.asn || e.reason || e.owner || e.wh) return 0; return Object.keys(e).length ? 1 : -1; },
            tabIcon: function (i) {
                var e = this.errs;
                var bad = i === 0 ? (e.po || e.asn || e.reason || e.owner || e.wh) : i === 1 ? Object.keys(e).some(function (k) { return /^(q|l|lot)\d|^a[A-Z]|lines/.test(k); }) : false;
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
                var s = r.mode === 'PO' ? (this.po ? 'ตาม ' + this.po.poNumber : 'เลือก PO') : r.mode === 'ASN' ? (this.asn ? 'ตาม ' + this.asn.asnNumber + ' · ' + this.asnPos().join(', ') : 'เลือก ASN') : 'ไม่มี PO' + (r.blindReason ? ' (' + r.blindReason + ')' : '');
                return [s, this.ownerCode(r.ownerId), this.whCode(r.warehouseId)].filter(Boolean).join(' · ');
            },
            sumLines: function () {
                var r = this.rec; if (!r) return '';
                var t = this.totals(), b = this.baseCodes(), bad = this.badCount();
                if (!this.editable()) return r.lines.length + ' รายการ · ' + fmt(t.t) + ' ' + b;
                if (r.mode === 'ASN') { var g = this.asnProg(); return 'สแกนแล้ว ' + g.lpnDone + ' / ' + g.lpn + ' LPN · รับ ' + fmt(t.t) + ' / ' + fmt(g.want) + ' ' + b + (bad ? ' · มี ' + bad + ' ช่องต้องแก้' : ''); }
                var s = r.mode === 'PO' ? r.lines.length + ' บรรทัดค้างรับ · รับครั้งนี้ ' + t.n + ' บรรทัด ' + fmt(t.t) + ' ' + b : r.lines.length + ' รายการ · ' + fmt(t.t) + ' ' + b;
                return s + (bad ? ' · มี ' + bad + ' ช่องต้องแก้' : '');
            },
            subText: function () {
                var r = this.rec; if (!r) return '';
                if (this.isNew) return r.mode === 'PO' ? 'สแกนเลข PO หรือกด F2 เลือก PO แล้วใส่จำนวนที่มาจริง' : r.mode === 'ASN' ? 'ตาม ASN · สแกน LPN เพื่อยืนยันทีละพาเลท' : 'เลือกเจ้าของสินค้า + เหตุผล แล้วสแกนสินค้า';
                var lp = {}; if (r.mode === 'Blind') r.lines.forEach(function (l) { if (l.linkedAt && l.poNumber) lp[l.poNumber] = 1; });
                var link = [Object.keys(lp).length ? 'ผูกภายหลังกับ ' + Object.keys(lp).join(', ') : '', this.unlinkedCount() && r.status === 'Posted' ? 'ยังไม่ผูก PO ' + this.unlinkedCount() + ' รายการ' : ''].filter(Boolean).join(' · ');
                return [this.modeLabel(r.mode) + (this.asn ? ' ' + this.asn.asnNumber : ''), link, r.asnCloseReason && 'ต่างจาก ASN: ' + r.asnCloseReason, r.createdByName && 'โดย ' + r.createdByName, r.cancelReason && 'ยกเลิก: ' + r.cancelReason].filter(Boolean).join(' · ');
            },
            footText: function () {
                var r = this.rec, t = this.totals();
                if (this.editable() && r.mode === 'ASN' && this.asn) {
                    var sh = this.asnShort();
                    return (this.dirty() ? 'มีการแก้ไข · ยังไม่บันทึก · ' : '') + (sh.lpns.length ? 'ยังไม่สแกน ' + sh.lpns.length + ' LPN (' + sh.lpns.slice(0, 2).join(', ') + ') · ' : '') + (this.asnProg().diff ? 'ต่างจาก ASN ' + this.asnProg().diff + ' บรรทัด · ' : '') + 'รับครั้งนี้ ' + fmt(t.t) + ' ' + this.baseCodes();
                }
                if (this.editable()) return (this.dirty() ? 'มีการแก้ไข · ยังไม่บันทึก · ' : '') + 'รับครั้งนี้ ' + t.n + ' รายการ · ' + fmt(t.t) + ' ' + this.baseCodes() + ' · ยังไม่เข้าสต็อกจนกว่าจะกด “รับเข้าสต็อก”';
                return this.statusLabel(r.status) + ' · ' + r.lines.length + ' รายการ · ' + fmt(t.t) + ' ' + this.baseCodes();
            },
            emptyText: function () {
                var r = this.rec;
                if (r.mode === 'PO') return this.po ? 'PO นี้ไม่มีรายการค้างรับ' : 'สแกนเลข PO หรือกด F2 เลือก PO ก่อน';
                if (r.mode === 'ASN') return this.asn ? 'ASN นี้ไม่มีรายการค้างรับ' : 'สแกนเลข ASN / ใบส่งของ / LPN หรือกด F2 เลือก ASN ก่อน';
                return 'สแกนบาร์โค้ด / พิมพ์ SKU หรือกด F2';
            },

            // ---------- workflow ----------
            check: function (forPost) {
                if (this.validate(forPost)) { this.err = ''; this.errList = []; return true; }
                this.err = 'ต้องแก้: ' + this.errMsg();
                var t = this.firstBadTab(); if (t >= 0) this.goTab(t); if (this.errStart) this.errStart();
                return false;
            },
            // ---- serial (per line, saved on the server per scan) ----
            snRule: function (l) { var r = this.rule(l); return r && r.serial ? r.serial : null; },
            snCol: function () { var self = this; return !!(self.rec && self.rec.lines.some(function (l) { return self.snRule(l); })); },
            snNeed: function (l) {
                var r = this.snRule(l); if (!r) return null;
                var q = r.perLevel === 'Case' && l.entryUomId && this.unitsOf(l.productId).some(function (u) { return u.uomId === l.entryUomId && u.qtyPerBase !== 1; })
                    ? num(l.entryQuantity) : this.baseOf(l);
                return q == null || isNaN(q) ? null : q;
            },
            snHave: function (l) { return (this.snCount || {})[String(l.lineKey).toLowerCase()] || (this.snCount || {})[l.lineKey] || 0; },
            snCls: function (l) {
                var r = this.snRule(l), n = this.snNeed(l), h = this.snHave(l);
                if (!r) return '';
                if (n != null && h > n) return 'red';
                if (n != null && n > 0 && h === n) return 'grn';
                return r.inbound === 'Required' ? 'amb' : '';
            },
            snText: function (l) { var n = this.snNeed(l), h = this.snHave(l); return 'SN ' + h.toLocaleString() + (n != null ? ' / ' + fmt(n) : ''); },
            // Serials hang off the saved draft line, so save first when the line is new or changed.
            openSn: function (l) {
                var self = this, r = self.snRule(l);
                if (!r || !self.rec) return;
                var go = function (line) {
                    var id = self.rec.id, lk = line.lineKey;
                    window.dispatchEvent(new CustomEvent('sn-open', { detail: {
                        key: 'gr:' + id + ':' + lk, title: 'Serial · ' + line.productCode, sub: (self.rec.receivingNumber || '') + ' · รายการ ' + (line.poLineNumber || '') + ' · ' + (line.productName || ''),
                        need: self.snNeed(line), count: self.snHave(line), canEdit: self.editable(), allowPaste: r.allowPaste,
                        hint: r.pattern ? 'รูปแบบ ' + r.pattern : (r.minLen || r.maxLen ? 'ยาว ' + (r.minLen || 1) + '-' + (r.maxLen || 100) + ' ตัว' : ''),
                        url: '/Inbound/Receipts/Serials/' + id + '/' + lk, listUrl: '/Inbound/Receipts/Serials/' + id + '?line=' + lk,
                        removeUrl: '/Inbound/Receipts/Serials/' + id + '/' + lk + '/Remove',
                        onCount: function (c) { var m = Object.assign({}, self.snCount || {}); m[String(lk).toLowerCase()] = c; self.snCount = m; },
                        onClose: function () { var q = self.$refs.body && self.$refs.body.querySelector('tr[data-id="' + line.key + '"] .snb'); if (q) q.focus(); }
                    } }));
                };
                if (!self.editable()) { go(l); return; }
                if (num(l.entryQuantity) === null || num(l.entryQuantity) <= 0) { oms.toast('ใส่จำนวนรับของบรรทัดนี้ก่อนยิง Serial'); return; }
                if (self.rec.id && !self.dirty()) { go(l); return; }
                if (self.acting) return;
                self.acting = true; self.err = '';
                var lk = l.lineKey;
                P.postJson('/Inbound/Receipts/Save', self.payload()).then(function (j) {
                    self.orig = JSON.stringify(self.payload());
                    self.load(j.id);
                    return self.fetchRec(j.id);
                }).then(function () {
                    var line = self.rec.lines.find(function (x) { return x.lineKey === lk; });
                    if (line) go(line);
                }).catch(function (e) { self.err = e.message; }).finally(function () { self.acting = false; });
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
                if (r.mode === 'ASN' && self.asn) {
                    var sh = self.asnShort();
                    if (sh.n > 0) {
                        var msg = (sh.lpns.length ? 'ยังไม่สแกน ' + sh.lpns.length + ' LPN (' + sh.lpns.join(', ') + ') · ' : '') + 'ขาดจาก ASN ' + sh.n + ' บรรทัด รวม ' + fmt(sh.q) + ' ' + self.baseCodes() +
                            ' · ส่วนที่ไม่ได้รับจะคงเป็นยอดค้างรับใน PO และ ASN จะปิดเป็น "รับไม่ครบ"';
                        oms.ask({ title: 'รับเข้าสต็อกทั้งที่ยังไม่ครบ ASN?', message: msg, ok: 'รับเข้า ' + fmt(t.t) + ' ' + self.baseCodes(), cancel: 'กลับไปสแกน', input: { label: 'เหตุผลที่ต่างจาก ASN', placeholder: 'อย่างน้อย 3 ตัวอักษร', min: 3 } })
                            .then(function (v) { if (v) { r.asnCloseReason = v; self.doPost(); } });
                        return;
                    }
                }
                oms.ask({ title: 'รับเข้าสต็อก?', message: t.n + ' รายการ · ' + fmt(t.t) + ' ' + self.baseCodes() + (r.mode === 'PO' && self.po ? ' · ตาม ' + self.po.poNumber : r.mode === 'ASN' && self.asn ? ' · ครบตาม ' + self.asn.asnNumber : ' · ไม่มี PO') + ' · สต็อกจะเพิ่มทันที', ok: 'รับเข้าสต็อก' })
                    .then(function (y) { if (y) self.doPost(); });
            },
            doPost: function () {
                var self = this;
                        self.acting = true; self.err = '';
                        P.postJson('/Inbound/Receipts/Post', self.payload()).then(function (j) {
                            oms.toast('รับเข้าแล้ว ' + j.number);
                            self.orig = JSON.stringify(self.payload());
                            self.load(j.id); return self.fetchRec(j.id);
                        }).catch(function (e) { self.err = e.message; }).finally(function () { self.acting = false; });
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
                if (self.pk.open || self.pp.open || self.ap.open || self.lk.open) return;
                if (self.open && !document.querySelector('.mdl, .kb, .snp')) {
                    if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') { e.preventDefault(); self.post(); return; }
                    if (e.key === 'F2') { e.preventDefault(); if (self.rec.mode === 'PO') self.openPoPicker(); else if (self.rec.mode === 'ASN') self.openAsnPicker(); else self.openPicker(); return; }
                    if (e.altKey && (e.key === 'l' || e.key === 'L')) { e.preventDefault(); self.openLink(); return; }
                    if (e.altKey && (e.key === 'f' || e.key === 'F')) { e.preventDefault(); self.fillAll(); return; }
                    if (e.altKey && (e.key === 's' || e.key === 'S')) { e.preventDefault(); var sl = self.rec.lines[self.lineIdx] || self.rec.lines.find(function (l) { return self.snRule(l); }); if (sl) self.openSn(sl); return; }
                    if (e.key === 'Delete' && self.editable() && self.rec.mode === 'Blind' && self.lineIdx >= 0 && !typing(e)) { e.preventDefault(); self.delLine(self.lineIdx); return; }
                }
                baseKey.call(self, e);
            }
        });
    };
})();
