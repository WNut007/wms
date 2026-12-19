// Transfer document page (approved mockups 12 / 13 / 23): list -> pane, header box,
// OMS-style line grid with a scan / entry row, F2 stock picker. Uses listPane from wms-master.js
// and the section chrome (collapse / maximize / F1) from wms-pages.js.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var EMPTY = '00000000-0000-0000-0000-000000000000';
    var num = function (v) { if (v === '' || v == null) return null; var n = Number(String(v).replace(/,/g, '')); return isNaN(n) ? NaN : n; };
    var str = function (v) { return v == null ? '' : String(v); };
    var nul = function (v) { return v === '' || v == null ? null : v; };
    var fmt = function (n) { return n == null || n === '' ? '' : Number(n).toLocaleString('en-US', { maximumFractionDigits: 4 }); };
    var day = function (d) { return d ? String(d).slice(0, 10) : ''; };
    var r4 = function (n) { return Math.round(n * 10000) / 10000; };
    var stk = function (n) { return n == null ? '—' : 'STK-' + String(n).padStart(6, '0'); };
    var daysLeft = function (d) { if (!d) return null; return Math.round((new Date(day(d) + 'T00:00:00') - new Date(new Date().toDateString())) / 864e5); };
    var typing = function (e) { var t = e.target; return t && (t.isContentEditable || /^(INPUT|SELECT|TEXTAREA)$/.test(t.tagName)); };

    var STATUS = {
        Draft: ['ร่าง', 'mute'], Submitted: ['รออนุมัติ', 'warn'], Approved: ['อนุมัติแล้ว', 'info'], InTransit: ['ระหว่างทาง', 'info'],
        Received: ['รับเข้าแล้ว', 'ok'], Cancelled: ['ยกเลิก', 'mute'], Lost: ['สูญหาย', 'error']
    };
    var BLOCK = { Hold: 'กัก (Hold)', QC: 'รอ QC', Quarantine: 'โซนกัก', Expired: 'หมดอายุ', BlockedBin: 'ตำแหน่งปิด', Transit: 'ระหว่างทาง', Rejected: 'ไม่ผ่าน QC' };
    var LINE_ST = { Pending: 'รอส่ง', Dispatched: 'ส่งแล้ว', Received: 'รับแล้ว', Variance: 'รับไม่ครบ' };

    var KEYS = [
        ['แผง', [['Ctrl+1..3', 'ไปที่กล่อง'], ['F11', 'เต็มจอ ↔ แผงข้าง'], ['Alt+←', 'ฟอร์มเต็ม: ปิดกลับไปหน้ารายการ'], ['Alt+↑ / Alt+↓', 'ใบก่อนหน้า / ถัดไป'], ['Esc', 'ปิด (ถามก่อนถ้ายังไม่บันทึก)']]],
        ['บันทึก', [['Ctrl+S', 'บันทึกร่าง'], ['Ctrl+Enter', 'ขั้นถัดไป (ส่งขออนุมัติ / อนุมัติ / ส่งออก / รับเข้า)']]],
        ['รายการโอน', [['F2', 'เลือกจากสต็อก'], ['สแกน + Enter', 'Stock ID / LPN / ตำแหน่ง / SKU'], ['Enter ในช่องจำนวน', 'เพิ่มรายการ'], ['Delete', 'ลบรายการที่เลือก (ถามก่อน)']]],
        ['หน้าต่างเลือกสต็อก', [['↑ / ↓', 'เลื่อนแถว'], ['Space', 'เลือกแถว (เติมจำนวน = ว่างทั้งหมด)'], ['0-9', 'พิมพ์จำนวน'], ['Ctrl+A', 'เลือกทั้งหมด'], ['Enter', 'เพิ่มรายการที่เลือก'], ['Esc', 'ปิด']]],
        ['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิดใบโอน'], ['N', 'สร้างใบโอนใหม่']]]
    ];

    window.transferPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.trn.full', dataUrl: '/Inventory/Transfers/Data', getUrl: '/Inventory/Transfers/Get/', histUrl: '/Inventory/Transfers/History/', saveUrl: '/Inventory/Transfers/Save', histTab: 2 });
        if (localStorage.getItem('wms.trn.full') === null) base.full = true;
        var baseDirty = base.dirty, baseKey = base.listKey;
        return Object.assign(base, P.skuAc({
            url: function (q) { return this.stockUrl(q, 30); },
            rows: function (j) { this.mergeUnits(j.units); return j.rows; },
            ready: function () { return !!this.rec.fromWarehouseId; },
            pick: 'acStock', code: function (r) { return r.productCode; },
            name: function (r) { return r.productName + ' · ' + stk(r.stockNo) + ' · ' + r.locationCode + (r.lotNumber ? ' · Lot ' + r.lotNumber : ''); },
            cols: [
                { h: 'Stock ID', f: function (r) { return stk(r.stockNo); }, cls: 'mono' },
                { h: 'รหัสสินค้า', f: function (r) { return r.productCode; }, cls: 'mono' },
                { h: 'ชื่อสินค้า', f: function (r) { return r.productName; } },
                { h: 'ตำแหน่ง', f: function (r) { return r.locationCode; }, cls: 'mono' },
                { h: 'Lot', f: function (r) { return r.lotNumber; }, cls: 'mono' },
                { h: 'LPN', f: function (r) { return r.palletNumber; }, cls: 'mono dim' },
                { h: 'ว่างให้โอน', f: function (r) { return r.blocked ? this.blockLabel(r.blocked) : fmt(this.pkAvail(r)) + ' ' + r.baseUomCode; }, num: true }
            ]
        }), {
            cfg: cfg, owner: '', from: '', to: '', counts: {}, units: {}, toLocs: [], toLocsFor: '', lq: '', order: 'new', lineIdx: -1, acting: false,
            ent: { scan: '', pick: null, qty: '', uomId: '', toLocationId: '', busy: false },
            pk: { open: false, q: '', loc: '', blocked: false, lpn: false, rows: [], idx: 0, sel: {}, loading: false, slow: false },
            init: function () {
                var self = this, u = new URLSearchParams(location.search);
                self.q = u.get('q') || ''; self.status = u.get('status') || '';
                P.keys = KEYS;
                P.ctx = function () {
                    if (!self.open || !self.rec) return null;
                    return self.isNew ? { rec: 'ใบโอนใหม่', isNew: true } : { rec: 'โอนข้ามคลัง ' + self.rec.transferNumber + ' (' + self.statusLabel(self.rec.status) + ')' };
                };
                P.histSkip = { RequestedBy: 1, SubmittedBy: 1, ApprovedBy: 1, DispatchedBy: 1, ReceivedBy: 1, CancelledBy: 1, LostBy: 1, TransferId: 1, TransitLocationId: 1, OwnerId_line: 1, UomId: 1, ProductId: 1 };
                P.histResolve = function (f, v) {
                    if (/At$/.test(f) && v) { var x = new Date(/Z$|[+-]\d\d:\d\d$/.test(v) ? v : v + 'Z'); return isNaN(x) ? v : x.toLocaleString('th-TH', { day: '2-digit', month: '2-digit', year: '2-digit', hour: '2-digit', minute: '2-digit' }); }
                    if (/Date$/.test(f) && v) return day(v);
                    if (f === 'FromWarehouseId' || f === 'ToWarehouseId') { var w = self.whOf(v); return w && w.code; }
                    if (f === 'OwnerId') { var o = self.ownerOf(v); return o && o.code; }
                    if (f === 'Status') return STATUS[v] ? STATUS[v][0] : LINE_ST[v];
                    if (/^-?\d+\.\d+$/.test(String(v))) return fmt(v);
                    if (f === 'ToLocationId' || f === 'FromLocationId') { var l = self.toLocs.find(function (x) { return x.id.toUpperCase() === String(v).toUpperCase(); }); return l && l.code; }
                    return null;
                };
                self.load().then(function () { if (u.get('id')) self.fetchRec(u.get('id')); else if (u.get('new')) self.add(); });
            },
            params: function () {
                var p = { page: this.page, size: this.size };
                if (this.q) p.q = this.q; if (this.status) p.status = this.status; if (this.owner) p.owner = this.owner;
                if (this.from) p.from = this.from; if (this.to) p.to = this.to;
                return p;
            },
            load: function (keepId) {
                var self = this;
                self.loading = true;
                var p = P.getJson('/Inventory/Transfers/Data?' + new URLSearchParams(self.params()).toString());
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
            exportUrl: function () { var p = this.params(); delete p.page; delete p.size; return '/Inventory/Transfers/Export?' + new URLSearchParams(p).toString(); },
            tabs: function () { var t = ['หัวใบโอน', 'รายการโอน']; if (!this.isNew) t.push('ประวัติ'); return t; },
            whOf: function (id) { return this.cfg.warehouses.find(function (w) { return w.id === id || (id && w.id.toUpperCase() === String(id).toUpperCase()); }); },
            ownerOf: function (id) { return this.cfg.owners.find(function (o) { return o.id === id || (id && o.id.toUpperCase() === String(id).toUpperCase()); }); },
            whText: function (id) { var w = this.whOf(id); return w ? w.code + ' · ' + w.name : '—'; },
            statusLabel: function (s) { return (STATUS[s] || [s])[0]; },
            statusChip: function (s) { return (STATUS[s] || [s, 'mute'])[1]; },
            reasonLabel: function (r) { var x = this.cfg.reasons.find(function (a) { return a.code === r; }); return x ? x.label : r; },
            lineSt: function (s) { return LINE_ST[s] || s; },
            blockLabel: function (b) { return BLOCK[b] || b; },
            stk: stk, day: day, fmt: fmt, daysLeft: daysLeft,
            editable: function () { return !!this.rec && this.rec.status === 'Draft'; },
            dirty: function () { return this.editable() && baseDirty.call(this); },

            // ---------- record ----------
            fromServer: function (j) {
                var d = j.doc, self = this;
                self.units = {};
                (j.units || []).forEach(function (u) { (self.units[u.productId] = self.units[u.productId] || []).push(u); });
                return {
                    id: d.id, transferNumber: d.transferNumber, status: d.status, fromWarehouseId: str(d.fromWarehouseId), toWarehouseId: str(d.toWarehouseId),
                    ownerId: str(d.ownerId), reason: d.reason, shipDate: day(d.shipDate), expectedDate: day(d.expectedDate), vehicleRef: str(d.vehicleRef),
                    externalRef: str(d.externalRef), notes: str(d.notes), requestedByName: d.requestedByName, requestedAt: d.requestedAt,
                    cancelReason: d.cancelReason, lossReason: d.lossReason,
                    lines: (d.lines || []).map(function (l) {
                        return {
                            id: l.id, key: l.id, stockId: l.stockId, stockNo: l.stockNo, productId: l.productId, productCode: l.productCode, productName: l.productName,
                            lotNumber: l.lotNumber, expiryDate: l.expiryDate, palletNumber: l.palletNumber, fromLocationCode: l.fromLocationCode,
                            toLocationId: str(l.toLocationId), toLocationCode: l.toLocationCode, baseUomCode: l.baseUomCode, baseUomId: l.uomId,
                            orderUomId: str(l.orderUomId || l.uomId), orderQuantity: l.orderQuantity != null ? String(l.orderQuantity) : String(l.qtyRequested),
                            available: l.available, qtyRequested: l.qtyRequested, qtyDispatched: l.qtyDispatched, qtyReceived: l.qtyReceived, status: l.status,
                            act: String(d.status === 'InTransit' ? (l.qtyDispatched || 0) : l.qtyRequested)
                        };
                    })
                };
            },
            afterOpen: function () {
                this.lineIdx = -1; this.lq = '';
                this.resetEnt();
                this.loadToLocs();
            },
            add: function () {
                var self = this;
                self.guard().then(function (y) {
                    if (!y) return;
                    var other = self.cfg.warehouses.find(function (w) { return w.id !== self.cfg.currentWh; });
                    self.units = {};
                    self.startNew({
                        id: null, transferNumber: '', status: 'Draft', fromWarehouseId: self.cfg.currentWh || '', toWarehouseId: '',
                        ownerId: self.cfg.owners.length === 1 ? self.cfg.owners[0].id : '', reason: 'Replenish',
                        shipDate: new Date(Date.now() + 864e5).toISOString().slice(0, 10), expectedDate: '', vehicleRef: '', externalRef: '', notes: '', lines: []
                    });
                });
            },
            payload: function () {
                var r = this.rec;
                return {
                    id: r.id, fromWarehouseId: r.fromWarehouseId || EMPTY, toWarehouseId: r.toWarehouseId || EMPTY, ownerId: nul(r.ownerId), reason: r.reason,
                    shipDate: nul(r.shipDate), expectedDate: nul(r.expectedDate), vehicleRef: nul(r.vehicleRef), externalRef: nul(r.externalRef), notes: nul(r.notes),
                    lines: r.lines.map(function (l) { return { stockId: l.stockId, orderUomId: nul(l.orderUomId), orderQuantity: num(l.orderQuantity), toLocationId: l.toLocationId || EMPTY }; })
                };
            },
            loadToLocs: function () {
                var self = this, wh = self.rec && self.rec.toWarehouseId;
                if (!wh) { self.toLocs = []; self.toLocsFor = ''; return; }
                P.getJson('/Inventory/Transfers/Locations/' + wh).then(function (j) {
                    self.toLocs = j; self.toLocsFor = wh;
                    var def = j[0] ? j[0].id : '';
                    if (!self.ent.toLocationId || !j.some(function (l) { return l.id === self.ent.toLocationId; })) self.ent.toLocationId = def;
                    if (self.editable()) self.rec.lines.forEach(function (l) { if (!j.some(function (x) { return x.id === l.toLocationId; })) l.toLocationId = def; });
                });
            },
            noToLocs: function () { return !!this.rec && !!this.rec.toWarehouseId && this.toLocsFor === this.rec.toWarehouseId && !this.toLocs.length; },
            toChanged: function () { this.loadToLocs(); },
            headerChanged: function (what) {
                var self = this;
                if (!self.rec.lines.length) { self.resetEnt(); return; }
                // lines were picked from the old source / Storer: ask before clearing them
                oms.ask({ title: 'ล้างรายการโอน?', message: 'เปลี่ยน' + what + 'แล้ว รายการที่เลือกไว้ ' + self.rec.lines.length + ' รายการจะถูกล้าง เพราะเลือกจากสต็อกเดิม', ok: 'ล้างรายการ', cancel: 'คงค่าเดิม', danger: true })
                    .then(function (y) {
                        if (y) { self.rec.lines = []; self.resetEnt(); return; }
                        var o = JSON.parse(self.orig);
                        if (what === 'คลังต้นทาง') self.rec.fromWarehouseId = o.fromWarehouseId === EMPTY ? '' : o.fromWarehouseId;
                        else self.rec.ownerId = o.ownerId || '';
                    });
            },
            validate: function () {
                var r = this.rec, e = {};
                if (!r.fromWarehouseId) e.from = 1;
                if (!r.toWarehouseId || r.toWarehouseId === r.fromWarehouseId) e.to = 1;
                if (!r.ownerId) e.owner = 1;
                if (r.shipDate && r.expectedDate && r.expectedDate < r.shipDate) e.expected = 1;
                if (!r.lines.length) e.lines = 1;
                var self = this;
                r.lines.forEach(function (l, i) {
                    var q = num(l.orderQuantity);
                    if (!(q > 0)) e['q' + i] = 1;
                    if (!l.toLocationId) e['t' + i] = 1;
                    if (self.overBy(l) > 0) e['q' + i] = 1;
                });
                this.errs = e;
                return !Object.keys(e).length;
            },
            firstBadTab: function () { var e = this.errs; if (e.from || e.to || e.owner || e.expected) return 0; return Object.keys(e).length ? 1 : -1; },
            tabIcon: function (i) {
                var e = this.errs;
                var bad = i === 0 ? (e.from || e.to || e.owner || e.expected) : i === 1 ? Object.keys(e).some(function (k) { return /^(q|t)\d|lines/.test(k); }) : false;
                return bad ? 'ti-alert-circle er' : '';
            },
            sumHead: function () {
                var r = this.rec; if (!r) return '';
                var o = this.ownerOf(r.ownerId);
                return (this.whOf(r.fromWarehouseId) || { code: '?' }).code + ' → ' + (this.whOf(r.toWarehouseId) || { code: '?' }).code +
                    (o ? ' · ' + o.code : '') + ' · ' + this.reasonLabel(r.reason) + (r.shipDate ? ' · ส่ง ' + r.shipDate : '');
            },
            sumLines: function () {
                var r = this.rec; if (!r) return '';
                var tot = r.lines.reduce(function (a, l) { return a + (l.qtyRequested || 0); }, 0);
                var b = this.baseCodes();
                return r.lines.length + ' รายการ · ' + fmt(tot) + (b ? ' ' + b : '') + (this.editable() ? ' · ยังไม่ตัดสต็อกจนกว่าจะกด “ส่งออก”' : '');
            },
            baseCodes: function () { var s = {}; this.rec.lines.forEach(function (l) { s[l.baseUomCode] = 1; }); var k = Object.keys(s); return k.length === 1 ? k[0] : 'หน่วยฐาน'; },
            subText: function () {
                var r = this.rec; if (!r) return '';
                if (this.isNew) return 'เลือกคลัง + เจ้าของสินค้า แล้วสแกน / F2 เลือกสต็อก';
                return this.statusLabel(r.status) + ' · สร้างโดย ' + (r.requestedByName || '—') + (r.cancelReason ? ' · ยกเลิก: ' + r.cancelReason : '') + (r.lossReason ? ' · สูญหาย: ' + r.lossReason : '');
            },

            // ---------- units / lines ----------
            unitsOf: function (pid) { return this.units[pid] || []; },
            factor: function (pid, uomId) { var u = this.unitsOf(pid).find(function (x) { return x.uomId === uomId; }); return u ? u.qtyPerBase : 1; },
            unitCode: function (pid, uomId) { var u = this.unitsOf(pid).find(function (x) { return x.uomId === uomId; }); return u ? u.code : ''; },
            baseOf: function (l) { var q = num(l.orderQuantity); return q > 0 ? r4(q * this.factor(l.productId, l.orderUomId)) : 0; },
            topUnit: function (pid) { var u = this.unitsOf(pid); return u.length > 1 ? u[u.length - 1] : null; },
            breakdown: function (pid, qty) {
                var us = this.unitsOf(pid).slice().sort(function (a, b) { return b.qtyPerBase - a.qtyPerBase; });
                if (!us.length || !(qty > 0)) return '';
                var left = qty, parts = [];
                us.forEach(function (u, i) {
                    if (i === us.length - 1) { if (left > 0) parts.push(fmt(r4(left)) + ' ' + u.code); return; }
                    var n = Math.floor(left / u.qtyPerBase + 1e-9);
                    if (n > 0) { parts.push(n + ' ' + u.code); left = r4(left - n * u.qtyPerBase); }
                });
                return parts.slice(0, 2).join(' + ');
            },
            overBy: function (l) {
                if (l.available == null) return 0;
                var self = this, used = this.rec.lines.reduce(function (a, x) { return a + (x.stockId === l.stockId ? self.baseOf(x) : 0); }, 0);
                return r4(used - l.available);
            },
            viewLines: function () {
                var self = this, q = self.lq.trim().toLowerCase();
                var ls = self.rec.lines.map(function (l, i) { return { l: l, i: i }; });
                if (q) ls = ls.filter(function (x) { var l = x.l; return [l.productCode, l.productName, stk(l.stockNo), l.fromLocationCode, l.lotNumber, l.palletNumber].join(' ').toLowerCase().indexOf(q) >= 0; });
                if (self.order === 'new') ls.reverse();
                return ls;
            },
            shelf: function (l) { var d = daysLeft(l.expiryDate); return d != null && d <= 30 ? d : null; },
            delLine: function (i) {
                var self = this, l = self.rec.lines[i];
                oms.ask({ title: 'ลบรายการ?', message: 'ลบ ' + l.productCode + ' (' + stk(l.stockNo) + ') ออกจากใบโอน', ok: 'ลบ', danger: true })
                    .then(function (y) { if (y) { self.rec.lines.splice(i, 1); self.lineIdx = -1; } });
            },
            resetEnt: function (keepLoc) {
                this.ent.scan = ''; this.ent.pick = null; this.ent.qty = ''; this.ent.uomId = '';
                if (!keepLoc && this.toLocs[0] && !this.ent.toLocationId) this.ent.toLocationId = this.toLocs[0].id;
            },
            canPick: function () {
                var r = this.rec;
                if (!r.fromWarehouseId || !r.ownerId) { this.errs = Object.assign({}, this.errs, { from: !r.fromWarehouseId, owner: !r.ownerId }); oms.toast('เลือกคลังต้นทางและเจ้าของสินค้าก่อน'); return false; }
                return true;
            },
            stockUrl: function (q, take) {
                var r = this.rec, p = { warehouse: r.fromWarehouseId, owner: r.ownerId, take: take || 200 };
                if (q) p.q = q; if (r.id) p.exclude = r.id;
                return '/Inventory/Transfers/Stock?' + new URLSearchParams(p).toString();
            },
            mergeUnits: function (units) { var self = this; units.forEach(function (u) { var a = self.units[u.productId] = self.units[u.productId] || []; if (!a.some(function (x) { return x.uomId === u.uomId; })) a.push(u); }); Object.keys(self.units).forEach(function (k) { self.units[k].sort(function (a, b) { return a.levelNo - b.levelNo; }); }); },
            scan: function () {
                var self = this, q = self.ent.scan.trim();
                if (!q) { self.openPicker(); return; }
                if (!self.canPick()) return;
                self.ent.busy = true;
                P.getJson(self.stockUrl(q, 20)).then(function (j) {
                    self.mergeUnits(j.units);
                    if (j.rows.length === 1) self.pickOne(j.rows[0]);
                    else if (!j.rows.length) oms.toast('ไม่พบสต็อกที่โอนได้: ' + q);
                    else self.openPicker(q);
                }).catch(function (e) { oms.toast(e.message); }).finally(function () { self.ent.busy = false; });
            },
            acStock: function (row) {
                if (!this.pkCan(row)) { oms.toast(row.blocked ? 'โอนไม่ได้: ' + this.blockLabel(row.blocked) : 'สต็อกแถวนี้ไม่มีจำนวนว่างให้โอน'); return; }
                this.pickOne(row);
            },
            pickOne: function (row) {
                var self = this, d = P.defUnit(self.unitsOf(row.productId), 'pick');
                // cascade: default pick unit when at least one fits the free qty, else the base unit
                self.ent.pick = row; self.ent.uomId = d && d.qtyPerBase <= self.pkAvail(row) ? d.uomId : row.uomId; self.ent.qty = '';
                self.ent.scan = stk(row.stockNo) + ' · ' + row.productCode;
                self.$nextTick(function () { var q = self.$refs.entQty; if (q) q.focus(); });
            },
            entAvail: function () { var p = this.ent.pick; if (!p) return null; var self = this; return r4(p.available - this.rec.lines.reduce(function (a, l) { return a + (l.stockId === p.stockId ? self.baseOf(l) : 0); }, 0)); },
            entBase: function () { var p = this.ent.pick, q = num(this.ent.qty); return p && q > 0 ? r4(q * this.factor(p.productId, this.ent.uomId)) : null; },
            addEnt: function () {
                var self = this, p = self.ent.pick;
                if (!p) { self.scan(); return; }
                var b = self.entBase();
                if (!(b > 0)) { oms.toast('ใส่จำนวน'); self.$refs.entQty && self.$refs.entQty.focus(); return; }
                if (b > self.entAvail()) { oms.toast('เกินจำนวนว่างให้โอน (' + fmt(self.entAvail()) + ' ' + p.baseUomCode + ')'); return; }
                if (!self.ent.toLocationId) { oms.toast('เลือกตำแหน่งรับเข้าที่ปลายทาง'); return; }
                self.pushLine(p, self.ent.uomId, self.ent.qty, self.ent.toLocationId);
                self.resetEnt(true);
                self.$nextTick(function () { self.$refs.entScan && self.$refs.entScan.focus(); });
            },
            pushLine: function (p, uomId, qty, toLoc) {
                var loc = this.toLocs.find(function (l) { return l.id === toLoc; });
                this.rec.lines.push({
                    id: null, key: 'n' + Date.now() + Math.random(), stockId: p.stockId, stockNo: p.stockNo, productId: p.productId, productCode: p.productCode,
                    productName: p.productName, lotNumber: p.lotNumber, expiryDate: p.expiryDate, palletNumber: p.palletNumber, fromLocationCode: p.locationCode,
                    toLocationId: toLoc, toLocationCode: loc ? loc.code : '', baseUomCode: p.baseUomCode, baseUomId: p.uomId, orderUomId: uomId,
                    orderQuantity: String(qty), available: p.available, qtyRequested: 0, status: 'Pending'
                });
                var l = this.rec.lines[this.rec.lines.length - 1];
                l.qtyRequested = this.baseOf(l);
                if (this.errs.lines) { var e = Object.assign({}, this.errs); delete e.lines; this.errs = e; }
            },
            lineChanged: function (l) { l.qtyRequested = this.baseOf(l); },

            // ---------- F2 stock picker ----------
            openPicker: function (q) {
                if (!this.editable() || !this.canPick()) return;
                var pk = this.pk;
                pk.open = true; pk.q = q || ''; pk.sel = {}; pk.idx = 0; pk.rows = [];
                this.pkLoad();
                var self = this;
                self.$nextTick(function () { self.$refs.pkQ && self.$refs.pkQ.focus(); });
            },
            pkLoad: function () {
                var self = this, pk = self.pk, r = self.rec;
                var p = { warehouse: r.fromWarehouseId, owner: r.ownerId, take: 300 };
                if (pk.q) p.q = pk.q; if (pk.loc) p.loc = pk.loc; if (pk.blocked) p.blocked = true; if (pk.lpn) p.lpn = true; if (r.id) p.exclude = r.id;
                pk.loading = true;
                var pr = P.getJson('/Inventory/Transfers/Stock?' + new URLSearchParams(p).toString());
                P.slow(pr, function (v) { pk.slow = v; });
                pr.then(function (j) { self.mergeUnits(j.units); pk.rows = j.rows; pk.idx = Math.min(pk.idx, Math.max(0, j.rows.length - 1)); })
                    .catch(function (e) { oms.toast(e.message); }).finally(function () { pk.loading = false; });
            },
            pkAvail: function (row) { var self = this; return r4(row.available - this.rec.lines.reduce(function (a, l) { return a + (l.stockId === row.stockId ? self.baseOf(l) : 0); }, 0)); },
            pkCan: function (row) { return !row.blocked && this.pkAvail(row) > 0; },
            pkToggle: function (row, on) {
                if (!this.pkCan(row)) return;
                var s = Object.assign({}, this.pk.sel);
                if (on === undefined) on = !(row.stockId in s);
                if (on) s[row.stockId] = String(this.pkAvail(row)); else delete s[row.stockId];
                this.pk.sel = s;
            },
            pkSet: function (row, v) { var s = Object.assign({}, this.pk.sel); if (v === '' || v == null) delete s[row.stockId]; else s[row.stockId] = v; this.pk.sel = s; },
            pkAll: function () { var self = this, s = {}; var all = self.pk.rows.filter(self.pkCan.bind(self)); var allOn = all.every(function (r) { return r.stockId in self.pk.sel; }); if (!allOn) all.forEach(function (r) { s[r.stockId] = String(self.pkAvail(r)); }); self.pk.sel = s; },
            pkSelCount: function () { return Object.keys(this.pk.sel).length; },
            pkSelTotal: function () { var self = this, t = 0; Object.keys(self.pk.sel).forEach(function (k) { var n = num(self.pk.sel[k]); if (n > 0) t += n; }); return r4(t); },
            pkBad: function (row) { var n = num(this.pk.sel[row.stockId]); return row.stockId in this.pk.sel && !(n > 0 && n <= this.pkAvail(row)); },
            pkAdd: function () {
                var self = this, pk = self.pk;
                var chosen = pk.rows.filter(function (r) { return r.stockId in pk.sel; });
                if (!chosen.length) { oms.toast('เลือกแถวสต็อกก่อน (Space)'); return; }
                if (chosen.some(self.pkBad.bind(self))) { oms.toast('จำนวนต้องมากกว่า 0 และไม่เกินจำนวนว่าง'); return; }
                if (!self.ent.toLocationId && self.toLocs[0]) self.ent.toLocationId = self.toLocs[0].id;
                if (!self.ent.toLocationId) { oms.toast(self.noToLocs() ? 'คลังปลายทางยังไม่มีตำแหน่งรับเข้า' : 'เลือกคลังปลายทางก่อน เพื่อกำหนดตำแหน่งรับเข้า'); return; }
                chosen.forEach(function (r) {
                    var q = num(pk.sel[r.stockId]), top = self.topUnit(r.productId), uom = r.uomId, oq = q;
                    // keep what the user picked in the biggest whole Pack Key unit when it divides exactly
                    if (top && q % top.qtyPerBase === 0) { uom = top.uomId; oq = q / top.qtyPerBase; }
                    self.pushLine(r, uom, oq, self.ent.toLocationId);
                });
                oms.toast('เพิ่ม ' + chosen.length + ' รายการ');
                pk.open = false;
                self.$nextTick(function () { self.$refs.entScan && self.$refs.entScan.focus(); });
            },
            pkKey: function (e) {
                var pk = this.pk, self = this;
                if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); pk.open = false; self.$nextTick(function () { self.$refs.entScan && self.$refs.entScan.focus(); }); return; }
                if (e.key === 'Enter') {
                    e.preventDefault(); e.stopPropagation();
                    if (e.target === self.$refs.pkQ || e.target === self.$refs.pkLoc) { if (e.target.dataset.last !== e.target.value) { e.target.dataset.last = e.target.value; self.pkLoad(); return; } }
                    self.pkAdd(); return;
                }
                var inQty = e.target.classList && e.target.classList.contains('pq');
                var inText = typing(e) && !inQty;
                if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
                    e.preventDefault();
                    pk.idx = Math.max(0, Math.min(pk.rows.length - 1, pk.idx + (e.key === 'ArrowDown' ? 1 : -1)));
                    if (typing(e)) self.$refs.pkGrid.focus();
                    self.$nextTick(function () { var tr = self.$refs.pkGrid.querySelector('tr.sel'); if (tr) tr.scrollIntoView({ block: 'nearest' }); });
                    return;
                }
                if (inText) return;
                var row = pk.rows[pk.idx];
                if ((e.ctrlKey || e.metaKey) && (e.key === 'a' || e.key === 'A')) { e.preventDefault(); self.pkAll(); return; }
                if (!row || inQty) return;
                if (e.key === ' ') { e.preventDefault(); self.pkToggle(row); return; }
                if (e.key === 'l' || e.key === 'L') { e.preventDefault(); pk.lpn = !pk.lpn; self.pkLoad(); return; }
                if (/^[0-9]$/.test(e.key) && self.pkCan(row)) {
                    // move focus now so the browser types this digit into the row's qty box
                    var inp = self.$refs.pkGrid.querySelector('tr.sel .pq');
                    if (inp) { inp.focus(); inp.select(); }
                }
            },

            // ---------- workflow ----------
            act: function (path, body, msg) {
                var self = this;
                if (self.acting) return Promise.resolve();
                self.acting = true; self.err = '';
                return P.postJson('/Inventory/Transfers/' + path, body || {}).then(function (j) {
                    oms.toast(msg);
                    self.orig = JSON.stringify(self.payload());
                    self.load(j.id); return self.fetchRec(j.id);
                }).catch(function (e) { self.err = e.message; }).finally(function () { self.acting = false; });
            },
            saveDraft: function () {
                var self = this;
                if (!self.editable()) return;
                if (!self.validate()) { self.err = 'กรอกช่องที่มีกรอบแดงให้ครบ'; var t = self.firstBadTab(); if (t >= 0) self.goTab(t); if (self.errStart) self.errStart(); return; }
                self.act('Save', self.payload(), 'บันทึกร่างแล้ว');
            },
            save: function () { this.saveDraft(); },
            next: function () {
                var self = this, r = self.rec;
                if (!r) return;
                if (r.status === 'Draft') {
                    if (!self.validate()) { self.err = 'กรอกช่องที่มีกรอบแดงให้ครบ'; var t = self.firstBadTab(); if (t >= 0) self.goTab(t); if (self.errStart) self.errStart(); return; }
                    oms.ask({ title: 'ส่งขออนุมัติ?', message: r.lines.length + ' รายการ · ยังไม่ตัดสต็อกจนกว่าจะกด “ส่งออก” หลังอนุมัติ', ok: 'ส่งขออนุมัติ' })
                        .then(function (y) { if (y) self.act('Submit', self.payload(), 'ส่งขออนุมัติแล้ว'); });
                } else if (r.status === 'Submitted') {
                    oms.ask({ title: 'อนุมัติใบโอน ' + r.transferNumber + '?', message: 'ผู้อนุมัติต้องไม่ใช่คนสร้างใบโอน', ok: 'อนุมัติ' })
                        .then(function (y) { if (y) self.act('Approve/' + r.id, {}, 'อนุมัติแล้ว'); });
                } else if (r.status === 'Approved') {
                    var lines = r.lines.map(function (l) { return { lineId: l.id, qty: num(l.act) || 0 }; });
                    if (r.lines.some(function (l) { var n = num(l.act); return isNaN(n) || n < 0 || n > l.qtyRequested; })) { self.err = 'จำนวนส่งออกต้องไม่เกินจำนวนที่ขอ'; return; }
                    oms.ask({ title: 'ส่งออก (ตัดสต็อกต้นทาง)?', message: 'ย้ายสต็อกจากคลังต้นทางเข้าตำแหน่งระหว่างทาง (IN-TRANSIT) ของคลังปลายทาง', ok: 'ส่งออก' })
                        .then(function (y) { if (y) self.act('Dispatch/' + r.id, { lines: lines }, 'ส่งออกแล้ว'); });
                } else if (r.status === 'InTransit') {
                    var ls = r.lines.filter(function (l) { return l.status === 'Dispatched'; });
                    if (ls.some(function (l) { var n = num(l.act); return isNaN(n) || n < 0 || n > l.qtyDispatched; })) { self.err = 'จำนวนรับเข้าต้องไม่เกินจำนวนที่ส่งออก'; return; }
                    var short = ls.filter(function (l) { return num(l.act) < l.qtyDispatched; }).length;
                    oms.ask({ title: 'รับเข้าคลังปลายทาง?', message: short ? short + ' รายการรับไม่ครบ ส่วนที่ขาดจะตัดเป็นสูญหายระหว่างทาง' : 'รับครบทุกรายการ', ok: 'รับเข้า', danger: !!short })
                        .then(function (y) { if (y) self.act('Receive/' + r.id, { lines: ls.map(function (l) { return { lineId: l.id, qty: num(l.act) || 0 }; }) }, 'รับเข้าแล้ว'); });
                }
            },
            nextLabel: function () { return ({ Draft: 'ส่งขออนุมัติ', Submitted: 'อนุมัติ', Approved: 'ส่งออก (ตัดสต็อก)', InTransit: 'รับเข้า' })[this.rec && this.rec.status] || ''; },
            nextIcon: function () { return ({ Draft: 'ti-send', Submitted: 'ti-checks', Approved: 'ti-truck', InTransit: 'ti-package-import' })[this.rec && this.rec.status] || ''; },
            cancelDoc: function () {
                var self = this, r = self.rec;
                var draft = r.status === 'Draft';
                oms.ask({ title: draft ? 'ทิ้งใบร่าง ' + r.transferNumber + '?' : 'ยกเลิกใบโอน ' + r.transferNumber + '?', message: draft ? 'ใบร่างจะถูกยกเลิก (เก็บไว้ในประวัติ)' : 'ยังไม่มีการตัดสต็อก ยกเลิกได้',
                    ok: draft ? 'ทิ้งใบร่าง' : 'ยกเลิกใบโอน', danger: true, input: draft ? null : { label: 'เหตุผล', placeholder: 'อย่างน้อย 3 ตัวอักษร', min: 3 } })
                    .then(function (v) { if (!v) return; self.orig = JSON.stringify(self.payload()); self.act('Cancel/' + r.id, { reason: draft ? 'ทิ้งใบร่าง' : v }, draft ? 'ทิ้งใบร่างแล้ว' : 'ยกเลิกแล้ว'); });
            },
            markLost: function () {
                var self = this, r = self.rec;
                oms.ask({ title: 'แจ้งสูญหายทั้งใบ?', message: 'สต็อกระหว่างทางของใบนี้จะถูกตัดเป็นสูญหาย', ok: 'แจ้งสูญหาย', danger: true, input: { label: 'เหตุผล', placeholder: 'อย่างน้อย 3 ตัวอักษร', min: 3 } })
                    .then(function (v) { if (v) self.act('Lost/' + r.id, { reason: v }, 'บันทึกสูญหายแล้ว'); });
            },
            actCol: function () { return ({ Approved: 'ส่งออก', InTransit: 'รับเข้า' })[this.rec && this.rec.status] || ''; },

            listKey: function (e) {
                var self = this;
                if (self.pk.open) return;
                if (self.open && !document.querySelector('.mdl, .kb')) {
                    if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') { e.preventDefault(); self.next(); return; }
                    if (e.key === 'F2') { e.preventDefault(); self.openPicker(); return; }
                    if (e.key === 'Delete' && self.editable() && self.lineIdx >= 0 && !typing(e)) { e.preventDefault(); self.delLine(self.lineIdx); return; }
                }
                baseKey.call(self, e);
            }
        });
    };
})();
