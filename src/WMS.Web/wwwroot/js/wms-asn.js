// ASN page (approved mockup 33 + Nut007: one ASN may cover many POs -> PO line per ASN line).
// List -> pane: header, lines grouped by LPN (each line picked from an open PO line with F2), history.
// Draft -> confirm (รอของเข้า) -> receive on /Inbound/Receipts (mode ASN). Uses listPane from wms-master.js.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var EMPTY = '00000000-0000-0000-0000-000000000000';
    var num = function (v) { if (v === '' || v == null) return null; var n = Number(String(v).replace(/,/g, '')); return isNaN(n) ? NaN : n; };
    var str = function (v) { return v == null ? '' : String(v); };
    var nul = function (v) { return v === '' || v == null ? null : v; };
    var fmt = function (n) { return n == null || n === '' ? '' : Number(n).toLocaleString('en-US', { maximumFractionDigits: 4 }); };
    var day = function (d) { return d ? String(d).slice(0, 10) : ''; };
    var dmy = function (d) { if (!d) return ''; var s = day(d); return s.slice(8, 10) + '/' + s.slice(5, 7) + '/' + s.slice(0, 4); };
    var dmyhm = function (d) { if (!d) return ''; var s = String(d); return dmy(s) + (s.length > 15 ? ' ' + s.slice(11, 16) : ''); };
    var when = function (d) { if (!d) return ''; var x = new Date(/Z$|[+-]\d\d:\d\d$/.test(d) ? d : d + 'Z'); return x.toLocaleString('th-TH', { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' }); };
    var r4 = function (n) { return Math.round(n * 10000) / 10000; };
    var typing = function (e) { var t = e.target; return t && (t.isContentEditable || /^(INPUT|SELECT|TEXTAREA)$/.test(t.tagName)); };
    var low = function (s) { return String(s || '').toUpperCase(); };

    var STATUS = {
        Draft: ['ร่าง', 'mute'], Expected: ['รอของเข้า', 'info'], Receiving: ['กำลังรับ', 'warn'], Received: ['รับครบ', 'ok'],
        ShortReceived: ['รับไม่ครบ', 'warn'], Cancelled: ['ยกเลิก', 'mute']
    };
    var KEYS = [
        ['แผง', [['Ctrl+1..3', 'ไปที่กล่อง'], ['F11', 'เต็มจอ ↔ แผงข้าง'], ['Alt+←', 'ฟอร์มเต็ม: ปิดกลับไปหน้ารายการ'], ['Alt+↑ / Alt+↓', 'ASN ก่อนหน้า / ถัดไป'], ['Esc', 'ปิด (ถามก่อนถ้ายังไม่บันทึก)']]],
        ['บันทึก', [['Ctrl+S', 'บันทึก'], ['Ctrl+Enter', 'ยืนยัน ASN / เริ่มรับตาม ASN นี้']]],
        ['รายการ (ตาม LPN)', [['F2', 'เลือกบรรทัดจาก PO (เลือกได้หลาย PO)'], ['Alt+P', 'ขึ้น LPN ใหม่'], ['Delete', 'ลบรายการที่เลือก (ถามก่อน)']]],
        ['หน้าต่างเลือกบรรทัด PO', [['↑ / ↓', 'เลื่อน'], ['Space', 'เลือก / ไม่เลือก'], ['Ctrl+A', 'เลือกทั้งหมด'], ['Enter', 'เพิ่มที่เลือก']]],
        ['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิด ASN'], ['N', 'สร้าง ASN ใหม่']]]
    ];

    window.asnPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.asn.full', dataUrl: '/Inbound/Asns/Data', getUrl: '/Inbound/Asns/Get/', histUrl: '/Inbound/Asns/History/', saveUrl: '/Inbound/Asns/Save', histTab: 2 });
        if (localStorage.getItem('wms.asn.full') === null) base.full = true;
        var baseDirty = base.dirty, baseKey = base.listKey;
        return Object.assign(base, {
            cfg: cfg, owner: '', supplier: '', wh: '', counts: {}, units: {}, lineIdx: -1, acting: false,
            lpn: { no: '', type: 'PLT' },
            pp: { open: false, q: '', rows: [], idx: 0, sel: {}, loading: false, slow: false },
            init: function () {
                var self = this, u = new URLSearchParams(location.search);
                self.q = u.get('q') || ''; self.status = u.get('status') || 'Open';
                P.keys = KEYS;
                P.ctx = function () {
                    if (!self.open || !self.rec) return null;
                    return self.isNew ? { rec: 'ASN ใหม่', isNew: true } : { rec: self.rec.asnNumber + ' (' + self.statusLabel(self.rec.status) + ')' };
                };
                P.histSkip = { AsnId: 1, UomId: 1, ProductId: 1, LineNumber: 1, PurchaseOrderLineId: 1 };
                P.histResolve = function (f, v) {
                    if (/At$/.test(f) && v) return when(v);
                    if (/Date$/.test(f) && v) return dmy(v);
                    if (f === 'WarehouseId') { var w = self.find(self.cfg.warehouses, v); return w && w.code; }
                    if (f === 'OwnerId') { var o = self.find(self.cfg.owners, v); return o && o.code; }
                    if (f === 'SupplierId') { var s = self.find(self.cfg.suppliers, v); return s && s.code; }
                    if (f === 'Status') return STATUS[v] ? STATUS[v][0] : null;
                    if (/^-?\d+\.\d+$/.test(String(v))) return fmt(v);
                    return null;
                };
                self.load().then(function () { if (u.get('id')) self.fetchRec(u.get('id')); else if (u.get('new')) self.add(); });
            },
            params: function () {
                var p = { page: this.page, size: this.size };
                if (this.q) p.q = this.q; if (this.status) p.status = this.status; if (this.owner) p.owner = this.owner;
                if (this.supplier) p.supplier = this.supplier; if (this.wh) p.wh = this.wh;
                return p;
            },
            load: function (keepId) {
                var self = this;
                self.loading = true;
                var p = P.getJson('/Inbound/Asns/Data?' + new URLSearchParams(self.params()).toString());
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
            exportUrl: function () { var p = this.params(); delete p.page; delete p.size; return '/Inbound/Asns/Export?' + new URLSearchParams(p).toString(); },
            tabs: function () { return this.isNew ? ['หัว ASN', 'รายการ (ตาม LPN)'] : ['หัว ASN', 'รายการ (ตาม LPN)', 'ประวัติ']; },
            find: function (list, id) { return list.find(function (x) { return id && low(x.id) === low(id); }); },
            ownerOf: function (id) { return this.find(this.cfg.owners, id); },
            statusLabel: function (s) { return (STATUS[s] || [s])[0]; },
            statusChip: function (s) { return (STATUS[s] || [s, 'mute'])[1]; },
            pct: function (a, b) { return b > 0 ? Math.min(100, Math.round(a / b * 100)) : 0; },
            fmt: fmt, dmy: dmy, dmyhm: dmyhm, when: when,
            editable: function () { return !!this.rec && (this.rec.status === 'Draft' || this.rec.status === 'Expected'); },
            dirty: function () { return this.editable() && baseDirty.call(this); },

            // ---------- record ----------
            mapLine: function (l) {
                return {
                    id: l.id || null, key: l.id || 'n' + Date.now() + Math.random(), lpnNumber: str(l.lpnNumber), lpnType: l.lpnType || 'PLT',
                    purchaseOrderLineId: l.purchaseOrderLineId, purchaseOrderId: l.purchaseOrderId, poNumber: l.poNumber, poLineNumber: l.poLineNumber || l.lineNumber,
                    externalRef: l.externalRef, productId: l.productId, productCode: l.productCode, productName: l.productName, baseUomCode: l.baseUomCode,
                    uomId: l.uomId, entryUomId: str(l.entryUomId || l.uomId), entryQuantity: l.entryQuantity != null ? String(l.entryQuantity) : '',
                    receivedQuantity: l.receivedQuantity || 0, lotNumber: str(l.lotNumber || l.expectedLot), manufactureDate: day(l.manufactureDate),
                    expiryDate: day(l.expiryDate || l.expectedExpiry), trackingMethod: l.trackingMethod || 'None',
                    ordered: l.ordered || 0, poReceived: l.poReceived || 0, onOtherAsns: l.onOtherAsns || 0, overReceivePct: l.overReceivePct || 0,
                    kitProductId: l.kitProductId || null, kitCode: l.kitCode, kitName: l.kitName, kitGroupNo: l.kitGroupNo || null,
                    kitQuantity: l.kitQuantity || null, qtyPerKit: l.qtyPerKit || null
                };
            },
            fromServer: function (j) {
                var d = j.doc, self = this;
                self.units = {};
                self.mergeUnits(j.units || []);
                return {
                    id: d.id, asnNumber: d.asnNumber, status: d.status, ownerId: str(d.ownerId), supplierId: str(d.supplierId), warehouseId: str(d.warehouseId),
                    expectedAt: d.expectedAt ? String(d.expectedAt).slice(0, 16) : '', supplierRef: str(d.supplierRef), vehicleRef: str(d.vehicleRef),
                    source: d.source || 'Manual', sourceRef: d.sourceRef, notes: str(d.notes), closeReason: d.closeReason, createdByName: d.createdByName, createdAt: d.createdAt,
                    lines: (d.lines || []).map(self.mapLine.bind(self))
                };
            },
            afterOpen: function () { this.lineIdx = -1; this.lpn.no = ''; this.lpn.type = 'PLT'; },
            add: function () {
                var self = this;
                self.guard().then(function (y) {
                    if (!y) return;
                    self.units = {};
                    var wh = self.cfg.currentWh && self.find(self.cfg.warehouses, self.cfg.currentWh);
                    self.startNew({
                        id: null, asnNumber: '', status: 'Draft', ownerId: self.owner || (self.cfg.owners.length === 1 ? self.cfg.owners[0].id : ''),
                        supplierId: self.supplier || '', warehouseId: wh ? wh.id : (self.cfg.warehouses[0] || {}).id || '', expectedAt: '',
                        supplierRef: '', vehicleRef: '', source: 'Manual', notes: '', lines: []
                    });
                    self.tab = 0;
                });
            },
            payload: function () {
                var r = this.rec;
                return {
                    id: r.id, status: r.status, ownerId: nul(r.ownerId), supplierId: nul(r.supplierId), warehouseId: r.warehouseId || EMPTY,
                    expectedAt: nul(r.expectedAt), supplierRef: nul(r.supplierRef), vehicleRef: nul(r.vehicleRef), source: r.source || 'Manual', notes: nul(r.notes),
                    lines: r.lines.map(function (l) {
                        return {
                            id: l.id, lpnNumber: nul(l.lpnNumber.trim()), lpnType: l.lpnType, purchaseOrderLineId: l.purchaseOrderLineId, productId: l.productId,
                            entryUomId: nul(l.entryUomId), entryQuantity: num(l.entryQuantity), lotNumber: nul(l.lotNumber), manufactureDate: nul(l.manufactureDate), expiryDate: nul(l.expiryDate),
                            kitGroupNo: l.kitGroupNo, kitQuantity: l.kitQuantity
                        };
                    })
                };
            },
            scopeChanged: function (field) {
                var self = this;
                if (!self.rec.lines.length) return;
                oms.ask({ title: 'ล้างรายการ?', message: 'รายการ ' + self.rec.lines.length + ' รายการผูกกับ PO ของ Storer / ผู้ขาย / คลังเดิม ถ้าเปลี่ยนต้องล้างรายการ', ok: 'ล้างรายการ', cancel: 'คงค่าเดิม', danger: true })
                    .then(function (y) {
                        if (y) { self.rec.lines = []; return; }
                        self.rec[field] = JSON.parse(self.orig)[field] || '';
                    });
            },
            validate: function () {
                var r = this.rec, e = {}, self = this;
                if (!r.ownerId) e.owner = 1;
                if (!r.supplierId) e.supplier = 1;
                if (!r.warehouseId) e.wh = 1;
                if (!r.lines.length) e.lines = 1;
                r.lines.forEach(function (l, i) {
                    if (!(num(l.entryQuantity) > 0)) e['q' + i] = 1;
                    if (l.manufactureDate && l.expiryDate && l.expiryDate < l.manufactureDate) e['x' + i] = 1;
                });
                self.poLines().forEach(function (g) { if (g.over > 0) g.idx.forEach(function (i) { e['q' + i] = 1; }); });
                this.errs = e;
                return !Object.keys(e).length;
            },
            firstBadTab: function () { var e = this.errs; if (e.owner || e.supplier || e.wh) return 0; return Object.keys(e).length ? 1 : -1; },
            errMsg: function () {
                var e = this.errs, m = [];
                if (e.owner) m.push('เลือกเจ้าของสินค้า'); if (e.supplier) m.push('เลือกผู้ขาย'); if (e.wh) m.push('เลือกคลังที่รับ');
                if (e.lines) m.push('เพิ่มรายการ (F2)');
                if (Object.keys(e).some(function (k) { return /^q\d/.test(k); })) m.push('จำนวนในรายการ (ต้องมากกว่า 0 และไม่เกินยอดที่ยังแจ้งส่งได้)');
                if (Object.keys(e).some(function (k) { return /^x\d/.test(k); })) m.push('วันหมดอายุก่อนวันผลิต');
                return m.join(' · ');
            },
            tabIcon: function (i) {
                var e = this.errs;
                var bad = i === 0 ? (e.owner || e.supplier || e.wh) : i === 1 ? Object.keys(e).some(function (k) { return /^[qx]\d|lines/.test(k); }) : false;
                return bad ? 'ti-alert-circle er' : '';
            },

            // ---------- units ----------
            mergeUnits: function (units) { var self = this; units.forEach(function (u) { var a = self.units[u.productId] = self.units[u.productId] || []; if (!a.some(function (x) { return x.uomId === u.uomId; })) a.push(u); }); Object.keys(self.units).forEach(function (k) { self.units[k].sort(function (a, b) { return a.levelNo - b.levelNo; }); }); },
            unitsOf: function (pid) { return this.units[pid] || []; },
            factor: function (pid, uomId) { var u = this.unitsOf(pid).find(function (x) { return low(x.uomId) === low(uomId); }); return u ? u.qtyPerBase : 1; },
            unitCode: function (pid, uomId) { var u = this.unitsOf(pid).find(function (x) { return low(x.uomId) === low(uomId); }); return u ? u.code : ''; },
            baseOf: function (l) { var q = num(l.entryQuantity); return q > 0 ? r4(q * this.factor(l.productId, l.entryUomId)) : 0; },
            baseCodes: function () { var s = {}; (this.rec ? this.rec.lines : []).forEach(function (l) { s[l.baseUomCode] = 1; }); var k = Object.keys(s); return k.length === 1 ? k[0] : 'หน่วยฐาน'; },

            // ---------- lines / LPN groups ----------
            // free to announce on a PO line (base): ordered (+ tolerance) - received - other open ASNs - this ASN (except line i)
            freeOf: function (plId, exceptIdx, tol) {
                var self = this, ls = self.rec.lines, l0 = ls.find(function (x) { return x.purchaseOrderLineId === plId; }) || self.pp.rows.find(function (x) { return x.purchaseOrderLineId === plId; });
                if (!l0) return 0;
                var lim = tol ? r4(l0.ordered * (1 + (l0.overReceivePct || 0) / 100)) : l0.ordered;
                var mine = 0; ls.forEach(function (x, i) { if (i !== exceptIdx && x.purchaseOrderLineId === plId) mine += self.baseOf(x); });
                return Math.max(0, r4(lim - (l0.poReceived || 0) - (l0.onOtherAsns || 0) - mine));
            },
            poLines: function () {
                var self = this, g = {};
                (self.rec ? self.rec.lines : []).forEach(function (l, i) {
                    var x = g[l.purchaseOrderLineId] = g[l.purchaseOrderLineId] || { l: l, idx: [], sum: 0 };
                    x.idx.push(i); x.sum += self.baseOf(l);
                });
                return Object.keys(g).map(function (k) {
                    var x = g[k], l = x.l, lim = r4(l.ordered * (1 + (l.overReceivePct || 0) / 100));
                    return { id: k, idx: x.idx, over: r4(x.sum - (lim - l.poReceived - l.onOtherAsns)) };
                });
            },
            overOf: function (i) { var l = this.rec.lines[i], g = this.poLines().find(function (x) { return x.id === l.purchaseOrderLineId; }); return g && g.over > 0 ? g.over : 0; },
            groups: function () {
                var self = this, map = {}, out = [];
                self.rec.lines.forEach(function (l, i) {
                    var k = l.lpnNumber.trim() || '';
                    if (!map[k]) { map[k] = { lpn: k, type: l.lpnType, rows: [] }; out.push(map[k]); }
                    map[k].rows.push({ l: l, i: i });
                });
                return out;
            },
            // flat render list: an LPN header block, then per line a block; kit parts share one block under a kit band
            blocks: function () {
                var out = [];
                this.groups().forEach(function (g) {
                    out.push({ key: 'g' + g.lpn, lpn: g, rows: [] });
                    var kits = {};
                    g.rows.forEach(function (x) {
                        var k = x.l.kitGroupNo;
                        if (!k) { out.push({ key: x.l.key, rows: [x] }); return; }
                        if (!kits[k]) { kits[k] = { key: 'k' + g.lpn + '.' + k, kit: x.l, rows: [] }; out.push(kits[k]); }
                        kits[k].rows.push(x);
                    });
                });
                return out;
            },
            kitLines: function (g) { return this.rec.lines.filter(function (l) { return l.kitGroupNo === g; }); },
            kitReceived: function (g) { return this.kitLines(g).some(function (l) { return l.receivedQuantity > 0; }); },
            kitDone: function (g) { var ls = this.kitLines(g); return ls.length ? Math.floor(Math.min.apply(null, ls.map(function (l) { return (l.receivedQuantity || 0) / (l.qtyPerKit || 1); })) + 1e-9) : 0; },
            kitSetQty: function (g, v, ev) {
                var q = num(v), ls = this.kitLines(g);
                if (!(q > 0) || q !== Math.floor(q)) { oms.toast('จำนวนชุดต้องเป็นจำนวนเต็มมากกว่า 0'); if (ev) ev.target.value = fmt(ls[0].kitQuantity); return; }
                ls.forEach(function (l) { l.kitQuantity = q; l.entryUomId = l.uomId; l.entryQuantity = String(r4(q * l.qtyPerKit)); });
            },
            delKit: function (g) {
                var self = this, ls = self.kitLines(g);
                if (self.kitReceived(g)) { oms.toast('ชุดนี้รับสินค้าแล้วบางส่วน ลบไม่ได้'); return; }
                oms.ask({ title: 'ลบทั้งชุด?', message: 'ลบ ' + ls[0].kitCode + ' และชิ้นส่วน ' + ls.length + ' รายการออกจาก ASN', ok: 'ลบทั้งชุด', danger: true })
                    .then(function (y) { if (y) { self.rec.lines = self.rec.lines.filter(function (l) { return l.kitGroupNo !== g; }); self.lineIdx = -1; } });
            },
            lpnCount: function () { return this.groups().filter(function (g) { return g.lpn; }).length; },
            totalBase: function () { var self = this; return r4(self.rec.lines.reduce(function (a, l) { return a + self.baseOf(l); }, 0)); },
            receivedBase: function () { return r4(this.rec.lines.reduce(function (a, l) { return a + (l.receivedQuantity || 0); }, 0)); },
            poList: function () { var s = {}; (this.rec ? this.rec.lines : []).forEach(function (l) { if (l.poNumber) s[l.poNumber] = 1; }); return Object.keys(s); },
            lineSub: function (l, i) {
                var s = l.poNumber + ' บรรทัด ' + l.poLineNumber + (l.externalRef ? ' (' + l.externalRef + ')' : '');
                if (this.editable()) s += ' · แจ้งได้อีก ' + fmt(this.freeOf(l.purchaseOrderLineId, i, false)) + ' ' + l.baseUomCode;
                if (l.trackingMethod !== 'None') s += ' · ติดตาม Lot';
                return s;
            },
            delLine: function (i) {
                var self = this, l = self.rec.lines[i];
                if (l.kitGroupNo) { self.delKit(l.kitGroupNo); return; }
                oms.ask({ title: 'ลบรายการ?', message: 'ลบ ' + l.productCode + (l.lpnNumber ? ' ออกจาก LPN ' + l.lpnNumber : '') + ' (' + l.poNumber + ')', ok: 'ลบ', danger: true })
                    .then(function (y) { if (y) { self.rec.lines.splice(i, 1); self.lineIdx = -1; } });
            },
            renameLpn: function (oldNo, ev) {
                var v = ev.target.value.trim(), self = this;
                if (v === oldNo) return;
                if (v && self.rec.lines.some(function (l) { return l.lpnNumber.trim() === v; })) { oms.toast('LPN ' + v + ' มีอยู่แล้ว · รวมรายการเข้าด้วยกัน'); }
                self.rec.lines.forEach(function (l) { if (l.lpnNumber.trim() === oldNo) l.lpnNumber = v; });
            },
            setLpnType: function (no, t) { this.rec.lines.forEach(function (l) { if (l.lpnNumber.trim() === no) l.lpnType = t; }); },
            newLpn: function () {
                var self = this, used = {};
                self.rec.lines.forEach(function (l) { used[l.lpnNumber.trim()] = 1; });
                var pre = self.lpn.type + '-' + (self.rec.asnNumber || 'ASN').replace(/^ASN-/, '') + '-', n = 1;
                while (used[pre + String(n).padStart(3, '0')]) n++;
                self.lpn.no = pre + String(n).padStart(3, '0');
                self.$nextTick(function () { var x = self.$refs.lpnNo; if (x) { x.focus(); x.select(); } });
            },

            // ---------- F2: pick PO lines (many POs) ----------
            canPick: function () {
                var r = this.rec, e = {};
                if (!r.ownerId) e.owner = 1; if (!r.supplierId) e.supplier = 1; if (!r.warehouseId) e.wh = 1;
                if (Object.keys(e).length) { this.errs = Object.assign({}, this.errs, e); oms.toast('เลือก Storer + ผู้ขาย + คลังก่อน'); this.goTab(0); return false; }
                return true;
            },
            openPick: function () {
                if (!this.editable() || !this.canPick()) return;
                var self = this;
                self.pp.open = true; self.pp.idx = 0; self.pp.sel = {}; self.pp.rows = []; self.pp.q = '';
                self.ppLoad();
                self.$nextTick(function () { self.$refs.ppQ && self.$refs.ppQ.focus(); });
            },
            ppLoad: function () {
                var self = this, pp = self.pp, r = self.rec;
                pp.loading = true;
                var p = { owner: r.ownerId, wh: r.warehouseId, supplier: r.supplierId };
                if (r.id) p.asn = r.id; if (pp.q) p.q = pp.q;
                var pr = P.getJson('/Inbound/Asns/PoLines?' + new URLSearchParams(p).toString());
                P.slow(pr, function (v) { pp.slow = v; });
                pr.then(function (j) {
                    self.mergeUnits(j.units || []);
                    pp.rows = (j.rows || []).map(function (x) { return Object.assign(x, { poLineNumber: x.lineNumber }); });
                    pp.idx = 0;
                }).catch(function (e) { oms.toast(e.message); }).finally(function () { pp.loading = false; });
            },
            ppFree: function (x) {
                var self = this, mine = 0;
                self.rec.lines.forEach(function (l) { if (l.purchaseOrderLineId === x.purchaseOrderLineId) mine += self.baseOf(l); });
                return Math.max(0, r4(x.ordered - x.poReceived - x.onOtherAsns - mine));
            },
            ppToggle: function (x) { var s = Object.assign({}, this.pp.sel); if (s[x.purchaseOrderLineId]) delete s[x.purchaseOrderLineId]; else s[x.purchaseOrderLineId] = 1; this.pp.sel = s; },
            ppCount: function () { return Object.keys(this.pp.sel).length; },
            ppAll: function () { var s = {}, self = this; self.pp.rows.forEach(function (x) { if (self.ppFree(x) > 0) s[x.purchaseOrderLineId] = 1; }); this.pp.sel = s; },
            ppAdd: function () {
                var self = this, pp = self.pp, picked = pp.rows.filter(function (x) { return pp.sel[x.purchaseOrderLineId]; });
                if (!picked.length && pp.rows[pp.idx]) picked = [pp.rows[pp.idx]];
                if (!picked.length) return;
                var lpnNo = self.lpn.no.trim(), kitDone = {}, need = [], n = 0;
                // kit parts on the PO ship as whole kits: picking any part adds every part of that PO kit group
                picked.forEach(function (x) {
                    if (!x.kitGroupNo) return;
                    var k = x.purchaseOrderId + '.' + x.kitGroupNo;
                    if (kitDone[k]) return; kitDone[k] = 1;
                    var parts = pp.rows.filter(function (y) { return y.purchaseOrderId === x.purchaseOrderId && y.kitGroupNo === x.kitGroupNo; });
                    if (parts.length < x.kitLineCount) need.push({ x: x, k: k }); else self.ppAddKit(x, parts, lpnNo);
                });
                picked = picked.filter(function (x) { return !x.kitGroupNo; });
                var done = function () {
                    if (self.errs.lines) { var e = Object.assign({}, self.errs); delete e.lines; self.errs = e; }
                    pp.open = false;
                };
                if (need.length) {
                    var r = self.rec, q = { owner: r.ownerId, wh: r.warehouseId, supplier: r.supplierId };
                    if (r.id) q.asn = r.id;
                    Promise.all(need.map(function (w) {
                        return P.getJson('/Inbound/Asns/PoLines?' + new URLSearchParams(Object.assign({ q: w.x.poNumber }, q)).toString()).then(function (j) {
                            self.mergeUnits(j.units || []);
                            var parts = (j.rows || []).filter(function (y) { return y.kitGroupNo === w.x.kitGroupNo && y.purchaseOrderId === w.x.purchaseOrderId; })
                                .map(function (y) { return Object.assign(y, { poLineNumber: y.lineNumber }); });
                            if (parts.length < w.x.kitLineCount) { oms.toast(w.x.kitCode + ' (' + w.x.poNumber + '): ชิ้นส่วนบางตัวรับครบแล้ว ส่งเป็นชุดไม่ได้'); return; }
                            self.ppAddKit(w.x, parts, lpnNo);
                        });
                    })).catch(function (e) { oms.toast(e.message); }).finally(done);
                }
                picked.forEach(function (x) {
                    var free = self.ppFree(x), uom = x.orderUomId || x.uomId, f = self.factor(x.productId, uom);
                    if (!(free > 0)) return;
                    var q = r4(free / f); if (q !== Math.floor(q)) { uom = x.uomId; q = free; }
                    self.rec.lines.push(self.mapLine(Object.assign({}, x, { id: null, lpnNumber: lpnNo, lpnType: self.lpn.type, entryUomId: uom, entryQuantity: q })));
                });
                if (!need.length) done();
                if (picked.length) oms.toast('เพิ่ม ' + picked.length + ' รายการ' + (lpnNo ? ' เข้า LPN ' + lpnNo : ''));
            },
            // whole kits still open on the PO kit group (min over parts of free / per), parts in base unit
            ppAddKit: function (x, parts, lpnNo) {
                var self = this;
                var kits = Math.floor(Math.min.apply(null, parts.map(function (y) { return self.ppFree(y) / (y.qtyPerKit || 1); })) + 1e-9);
                if (!(kits > 0)) { oms.toast(x.kitCode + ' (' + x.poNumber + '): ไม่มีชุดครบที่ยังแจ้งส่งได้'); return; }
                var g = self.rec.lines.reduce(function (m, l) { return Math.max(m, l.kitGroupNo || 0); }, 0) + 1;
                parts.forEach(function (y) {
                    self.rec.lines.push(self.mapLine(Object.assign({}, y, {
                        id: null, lpnNumber: lpnNo, lpnType: self.lpn.type, entryUomId: y.uomId, entryQuantity: r4(kits * y.qtyPerKit), kitGroupNo: g, kitQuantity: kits
                    })));
                });
                oms.toast('เพิ่ม ' + x.kitCode + ' ' + kits + ' ชุด (' + parts.length + ' ชิ้นส่วน) จาก ' + x.poNumber);
            },
            ppKey: function (e) {
                var pp = this.pp, self = this;
                if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); pp.open = false; return; }
                if ((e.ctrlKey || e.metaKey) && (e.key === 'a' || e.key === 'A') && e.target !== self.$refs.ppQ) { e.preventDefault(); self.ppAll(); return; }
                if (e.key === ' ' && e.target !== self.$refs.ppQ) { e.preventDefault(); if (pp.rows[pp.idx]) self.ppToggle(pp.rows[pp.idx]); return; }
                if (e.key === 'Enter') {
                    e.preventDefault(); e.stopPropagation();
                    if (e.target === self.$refs.ppQ && e.target.dataset.last !== pp.q) { e.target.dataset.last = pp.q; self.ppLoad(); return; }
                    self.ppAdd(); return;
                }
                if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
                    e.preventDefault();
                    pp.idx = Math.max(0, Math.min(pp.rows.length - 1, pp.idx + (e.key === 'ArrowDown' ? 1 : -1)));
                    self.$nextTick(function () { var tr = self.$refs.ppGrid && self.$refs.ppGrid.querySelector('tr.sel'); if (tr) tr.scrollIntoView({ block: 'nearest' }); });
                }
            },

            // ---------- display ----------
            sumHead: function () {
                var r = this.rec; if (!r) return '';
                var o = this.ownerOf(r.ownerId), s = this.find(this.cfg.suppliers, r.supplierId), w = this.find(this.cfg.warehouses, r.warehouseId);
                if (!o || !s || !w) return 'ยังไม่ครบ · เลือก Storer + ผู้ขาย + คลัง';
                return o.code + ' · ' + s.code + ' ' + s.name + ' · ' + w.code + (r.expectedAt ? ' · นัดถึง ' + dmyhm(r.expectedAt) : '');
            },
            sumLines: function () {
                var r = this.rec; if (!r) return '';
                var s = this.lpnCount() + ' LPN · ' + r.lines.length + ' รายการ · ' + fmt(this.totalBase()) + ' ' + this.baseCodes();
                var p = this.poList(); if (p.length) s += ' · ' + p.length + ' PO';
                if (['Receiving', 'Received', 'ShortReceived'].includes(r.status)) s += ' · รับแล้ว ' + fmt(this.receivedBase());
                return s;
            },
            subText: function () {
                var r = this.rec; if (!r) return '';
                if (this.isNew) return 'แจ้งส่งของล่วงหน้า · เลือก Storer + ผู้ขาย + คลัง แล้วกด F2 เลือกบรรทัดจาก PO (ได้หลาย PO)';
                var s = this.find(this.cfg.suppliers, r.supplierId);
                return ['แจ้งส่งของล่วงหน้า', s && s.code + ' ' + s.name, r.source + (r.sourceRef ? ' · ' + r.sourceRef : ''), 'สร้างโดย ' + (r.createdByName || '—') + ' · ' + dmy(r.createdAt),
                    r.closeReason && 'เหตุผล: ' + r.closeReason].filter(Boolean).join(' · ');
            },
            footText: function () {
                var r = this.rec;
                var s = (this.editable() && this.dirty() ? 'มีการแก้ไข · ยังไม่บันทึก · ' : this.statusLabel(r.status) + ' · ') + this.lpnCount() + ' LPN · ' + fmt(this.totalBase()) + ' ' + this.baseCodes();
                var p = this.poList(); if (p.length) s += ' · ' + p.slice(0, 3).join(', ') + (p.length > 3 ? ' +' + (p.length - 3) : '');
                return s;
            },
            sourceText: function () { var r = this.rec; return (r.source || 'Manual') + (r.sourceRef ? ' · ' + r.sourceRef : r.source === 'Manual' ? ' · คีย์ในระบบ' : ''); },

            // ---------- workflow ----------
            act: function (path, body, msg) {
                var self = this;
                if (self.acting) return Promise.resolve();
                self.acting = true; self.err = '';
                return P.postJson('/Inbound/Asns/' + path, body || {}).then(function (j) {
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
            save: function () {
                if (!this.editable() || !this.check()) return;
                this.act('Save', this.payload(), this.rec.status === 'Draft' ? 'บันทึกร่างแล้ว' : 'บันทึก ASN แล้ว');
            },
            next: function () {
                var self = this, r = self.rec;
                if (!r) return;
                if (r.status === 'Draft') {
                    if (!self.check()) return;
                    oms.ask({ title: 'ยืนยัน ASN?', message: self.lpnCount() + ' LPN · ' + r.lines.length + ' รายการ · ' + fmt(self.totalBase()) + ' ' + self.baseCodes() + ' จาก ' + self.poList().join(', ') + ' · หลังยืนยันคลังรับตาม ASN นี้ได้', ok: 'ยืนยัน ASN' })
                        .then(function (y) { if (y) self.act('Confirm', self.payload(), 'ยืนยัน ASN แล้ว · รอของเข้า'); });
                } else if (r.status === 'Expected' || r.status === 'Receiving') {
                    self.guard().then(function (y) { if (y) location.href = '/Inbound/Receipts?new=1&asn=' + r.id; });
                }
            },
            nextLabel: function () { var s = this.rec && this.rec.status; return s === 'Draft' ? 'ยืนยัน ASN' : (s === 'Expected' || s === 'Receiving') && !this.isNew ? 'เริ่มรับตาม ASN นี้' : ''; },
            nextIcon: function () { return this.rec && this.rec.status === 'Draft' ? 'ti-send' : 'ti-truck-loading'; },
            cancelAsn: function () {
                var self = this, r = self.rec;
                if (r.status === 'Draft') {
                    oms.ask({ title: 'ทิ้งใบร่าง ' + r.asnNumber + '?', message: 'ASN ร่างจะถูกลบ', ok: 'ทิ้งใบร่าง', danger: true }).then(function (y) {
                        if (!y) return;
                        P.postJson('/Inbound/Asns/Cancel/' + r.id, {}).then(function () { oms.toast('ทิ้งใบร่างแล้ว'); self.orig = JSON.stringify(self.payload()); self.open = false; self.load(); })
                            .catch(function (e) { self.err = e.message; });
                    });
                    return;
                }
                oms.ask({ title: 'ยกเลิก ' + r.asnNumber + '?', message: 'ยอดของ ASN นี้จะกลับไปแจ้งใน ASN อื่นได้ · PO ไม่เปลี่ยน', ok: 'ยกเลิก ASN', danger: true, input: { label: 'เหตุผล', placeholder: 'อย่างน้อย 3 ตัวอักษร', min: 3 } })
                    .then(function (v) { if (v) self.act('Cancel/' + r.id, { reason: v }, 'ยกเลิก ASN แล้ว'); });
            },

            listKey: function (e) {
                var self = this;
                if (self.pp.open) return;
                if (self.open && !document.querySelector('.mdl, .kb')) {
                    if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') { e.preventDefault(); self.next(); return; }
                    if (e.key === 'F2') { e.preventDefault(); self.openPick(); return; }
                    if (e.altKey && (e.key === 'p' || e.key === 'P')) { e.preventDefault(); if (self.editable()) self.newLpn(); return; }
                    if (e.key === 'Delete' && self.editable() && self.lineIdx >= 0 && !typing(e)) { e.preventDefault(); self.delLine(self.lineIdx); return; }
                }
                baseKey.call(self, e);
            }
        });
    };
})();
