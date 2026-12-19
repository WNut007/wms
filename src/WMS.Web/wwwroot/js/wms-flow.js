// Stock flow screens (set 3, migration 082): lots / LPN, move docs, movement history. Data: InventoryFlowController.
// Needs wms-master.js + wms-site.js (P.realPage) loaded first.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var dtm = function (d) { if (!d) return '—'; var x = new Date(d); return ('0' + x.getDate()).slice(-2) + '/' + ('0' + (x.getMonth() + 1)).slice(-2) + ' ' + ('0' + x.getHours()).slice(-2) + ':' + ('0' + x.getMinutes()).slice(-2); };
    var ymd = function (d) { return d ? String(d).slice(0, 10) : ''; };
    var num = function (v) { if (v === '' || v == null) return null; var x = Number(String(v).replace(/,/g, '')); return isNaN(x) ? null : x; };
    var LOT = { Available: ['ใช้ได้', 'ok'], Active: ['ใช้ได้', 'ok'], Hold: ['กัก', 'warn'], Quarantine: ['กักตรวจ', 'warn'], Expired: ['หมดอายุ', 'error'], Recalled: ['เรียกคืน', 'error'],
        Stored: ['เก็บอยู่', 'ok'], Staged: ['พักรอส่ง', 'info'], InTransit: ['ระหว่างโอน', 'info'], Empty: ['ว่าง', 'mute'], Blocked: ['ช่องถูกบล็อก', 'error'],
        Open: ['รอย้าย', 'warn'], Doing: ['กำลังย้าย', 'info'], Done: ['ย้ายแล้ว', 'ok'], Cancelled: ['ยกเลิก', 'mute'] };
    var flow = {
        dtm: dtm,
        fstText: function (s) { return (LOT[s] || [s])[0]; }, fstChip: function (s) { return (LOT[s] || ['', 'mute'])[1]; },
        leftCls: function (d) { return d == null ? 'dim' : d < 0 ? 'bad' : d <= 30 ? 'warn' : ''; },
        leftText: function (d) { return d == null ? 'ไม่มีวันหมดอายุ' : d < 0 ? 'เลย ' + (-d) + ' วัน' : 'เหลือ ' + d + ' วัน'; },
        notReady: function (what) { oms.toast(what + ' · ยังไม่เปิดใช้ในรุ่นนี้'); },
        post: function (url, body, okMsg) {
            var self = this;
            return P.postJson(url, body).then(function (j) { if (okMsg) oms.toast(typeof okMsg === 'function' ? okMsg(j) : okMsg); return j; })
                .catch(function (e) { oms.toast(e.message); throw e; });
        },
        refresh: function (id) { var self = this; self.orig = JSON.stringify(self.payload()); self.load(id); if (self.open && id) self.fetchRec(id); },
    };
    Object.assign(P.histEnt || {}, { 'inventory.Lots': 'ล็อต', 'inventory.Pallets': 'LPN', 'inventory.MoveDocs': 'ใบย้าย', 'inventory.MoveDocLines': 'รายการย้าย' });
    Object.assign(P.histField || {}, {
        LotNumber: 'เลขล็อต', SupplierLotNumber: 'ล็อตผู้ผลิต', ManufactureDate: 'วันผลิต', ExpiryDate: 'วันหมดอายุ', StatusReason: 'เหตุผล', Attr01: 'คุณสมบัติ 1', Attr02: 'คุณสมบัติ 2',
        Attr03: 'คุณสมบัติ 3', Attr04: 'คุณสมบัติ 4', PalletNumber: 'LPN', LpnType: 'ชนิด', LocationId: 'ตำแหน่ง', ParentPalletId: 'LPN แม่', WeightKg: 'น้ำหนัก',
        MoveNumber: 'เลขใบย้าย', MoveType: 'ชนิด', Reason: 'เหตุผล', Priority: 'ความด่วน', AssignedTo: 'มอบให้', ScanRequired: 'บังคับสแกน', CancelReason: 'เหตุผลยกเลิก',
        Quantity: 'จำนวน', DoneQty: 'ย้ายแล้ว', ToLocationId: 'ไปตำแหน่ง', FromLocationId: 'จากตำแหน่ง', LineNo: 'บรรทัด',
        DoneAt: 'ย้ายเสร็จเมื่อ', DoneBy: 'ผู้ย้าย', FromStockId: 'สต็อกต้นทาง', PalletId: 'LPN', ProductId: 'สินค้า', OwnerId: 'Storer', LotId: 'ล็อต'
    });

    // ---------------- Lots + LPN ----------------
    window.lotPage = function () {
        return P.realPage({ fullKey: 'wms.lot.full', base: '/Inventory/Lots', getUrl: '/Inventory/Lots/Get?id=', histUrl: '/Inventory/Lots/History?id=', histTab: 3 }, Object.assign({}, flow, {
            view: 'lot', owner: '', FILTERS: ['q', 'owner'], split: null, lsplit: null, busy: false,
            TYPES: { Pallet: 'พาเลท', Carton: 'กล่อง', Tote: 'ตะกร้า', Inner: 'กล่องใน' },
            init: function () {
                var self = this;
                if (new URLSearchParams(location.search).get('view') === 'lpn') self.view = 'lpn';
                P.realKeys([['V', 'สลับ ล็อต / LPN']]);
                P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.code } : null; };
                self.load();
            },
            params: function () { var p = { view: this.view, tab: this.stage, page: this.page, size: this.size }; if (this.q) p.q = this.q; if (this.owner) p.owner = this.owner; return p; },
            setView: function (v) { if (this.view === v) return; this.rows = []; this.view = v; this.stage = 'all'; this.sel = []; if (this.open) this.close(); this.search(); },
            isLpn: function () { return this.rec && this.rec.kind === 'lpn'; },
            tabs: function () { return this.isLpn() ? ['ข้อมูล LPN', 'ของใน LPN', 'ความเคลื่อนไหว', 'ประวัติ'] : ['ข้อมูลล็อต', 'สต็อกตามตำแหน่ง', 'ออเดอร์ที่จองล็อตนี้', 'ประวัติ']; },
            typeText: function (t) { return this.TYPES[t] || t; },
            fromServer: function (j) {
                j.code = j.head.code;
                if (j.kind === 'lot') { var h = j.head; h.mfg = ymd(h.mfg); h.exp = ymd(h.exp); ['supplierLot', 'attr1', 'attr2', 'attr3', 'attr4'].forEach(function (k) { h[k] = h[k] || ''; }); }
                return j;
            },
            payload: function () {
                var r = this.rec; if (!r || r.kind !== 'lot') return { id: r ? r.id : null };
                var h = r.head;
                return { id: r.id, head: { supplierLot: h.supplierLot, mfg: h.mfg || null, exp: h.exp || null, attr1: h.attr1, attr2: h.attr2, attr3: h.attr3, attr4: h.attr4 } };
            },
            validate: function () { var h = this.rec.head, e = {}; if (this.rec.kind === 'lot' && h.mfg && h.exp && h.exp < h.mfg) e.exp = 1; this.errs = e; return !Object.keys(e).length; },
            firstBadTab: function () { return 0; },
            add: function () { oms.toast('ล็อตสร้างจากใบรับสินค้า · LPN ใหม่สร้างตอนแยก LPN'); },
            setStatus: function (to) {
                var self = this, h = self.rec.head, lpn = self.isLpn(), rel = to === 'Available';
                var what = (lpn ? 'LPN ' : 'ล็อต ') + h.code;
                var msg = rel ? (lpn ? 'ของใน LPN นี้จะกลับมาจัดสรรได้' : 'ล็อตจะกลับมาจัดสรรให้ออเดอร์ได้ทันที')
                    : 'ของ ' + self.n(h.qty) + (lpn ? ' ชิ้นใน LPN นี้' : ' ' + h.uom + ' ใน ' + h.locs + ' ตำแหน่ง') + 'จะไม่ถูกจัดสรรให้ออเดอร์ใหม่ · ที่จองไว้แล้วยังจองอยู่ ถ้าไม่ต้องการให้ยกเลิกการจัดสรรที่ออเดอร์';
                oms.ask({ title: (rel ? 'ปล่อย ' : 'กัก ') + what + '?', message: msg, ok: rel ? 'ปล่อย' : 'กัก', cancel: 'ยกเลิก', danger: !rel, input: rel ? null : { label: 'เหตุผล', min: 3 } })
                    .then(function (y) {
                        if (!y) return;
                        self.post('/Inventory/Lots/Status', { id: self.rec.id, to: rel ? 'Available' : 'Hold', reason: rel ? null : y }, (rel ? 'ปล่อย ' : 'กัก ') + what + ' แล้ว')
                            .then(function () { self.refresh(self.rec.id); });
                    });
            },
            bulk: function (what) {
                var self = this, k = self.sel.length, noun = self.view === 'lot' ? 'ล็อต' : 'LPN';
                if (what === 'move') { location.href = '/Inventory/Moves?lpns=' + encodeURIComponent(self.selRows().map(function (r) { return r.no; }).join(',')); return; }
                if (what === 'label') return self.notReady('พิมพ์ป้าย');
                if (what === 'count') return self.notReady('สร้างรอบนับจากรายการที่เลือก');
                var hold = what === 'hold';
                oms.ask({ title: (hold ? 'กัก ' : 'ปล่อย ') + k + ' ' + noun + '?', message: hold ? 'จะไม่ถูกจัดสรรให้ออเดอร์ใหม่จนกว่าจะปล่อย' : 'กลับมาจัดสรรได้ทันที', ok: hold ? 'กัก' : 'ปล่อย', cancel: 'ยกเลิก', danger: hold, input: hold ? { label: 'เหตุผล', min: 3 } : null })
                    .then(function (y) {
                        if (!y) return;
                        self.post('/Inventory/Lots/Bulk', { ids: self.sel, action: what, reason: hold ? y : null }, function (j) { return (hold ? 'กัก ' : 'ปล่อย ') + j.done + ' ' + noun + ' แล้ว'; })
                            .then(function () { self.sel = []; self.refresh(self.open && self.rec ? self.rec.id : null); });
                    });
            },
            moveLpn: function () {
                var self = this, h = self.rec.head;
                oms.ask({ title: 'ย้ายทั้ง LPN ' + h.code + '?', message: 'ของทุกชิ้นใน LPN (รวม LPN ที่ซ้อนอยู่) ย้ายไปตำแหน่งใหม่ในครั้งเดียว · ตอนนี้อยู่ที่ ' + (h.loc || '—'), ok: 'ย้าย', cancel: 'ยกเลิก', input: { label: 'ไปตำแหน่ง (สแกนหรือพิมพ์รหัส)', min: 2 } })
                    .then(function (to) { if (to) self.post('/Inventory/Lots/MoveLpn', { id: self.rec.id, to: to }, 'ย้าย ' + h.code + ' ไป ' + to.toUpperCase() + ' แล้ว').then(function () { self.refresh(self.rec.id); }); });
            },
            // ---- split LPN ----
            splitOpen: function () { var h = this.rec.head; this.split = { from: h.code, loc: h.loc || '', type: 'Carton', lines: this.rec.lines.map(function (l) { return { stockId: l.stockId, sku: l.sku, name: l.name, lot: l.lot, uom: l.uom, have: l.qty - l.alloc, move: '' }; }) }; },
            splitQty: function () { return this.split ? this.split.lines.reduce(function (a, l) { return a + (num(l.move) || 0); }, 0) : 0; },
            splitBad: function (l) { var v = num(l.move); return v != null && (v < 0 || v > l.have); },
            splitRun: function () {
                var self = this, s = self.split; if (!self.splitQty() || s.lines.some(self.splitBad) || self.busy) return;
                self.busy = true;
                self.post('/Inventory/Lots/SplitLpn', { id: self.rec.id, split: { lpnType: s.type, toLocation: s.loc, lines: s.lines.filter(function (l) { return num(l.move) > 0; }).map(function (l) { return { stockId: l.stockId, qty: num(l.move) }; }) } },
                    function (j) { return 'แยก ' + self.n(self.splitQty()) + ' ชิ้นไป ' + j.no + ' แล้ว'; })
                    .then(function () { self.split = null; self.refresh(self.rec.id); }).catch(function () { }).finally(function () { self.busy = false; });
            },
            // ---- split lot (part of one balance record -> new child lot, e.g. damaged ones on hold) ----
            lsplitOpen: function (s) { this.lsplit = { stockId: s.stockId, loc: s.loc, lpn: s.lpn, have: s.qty - s.alloc, qty: '', lot: '', status: 'Hold', reason: '' }; },
            lsplitBad: function () { var l = this.lsplit, v = num(l.qty); return !v || v <= 0 || v > l.have || String(l.reason).trim().length < 3; },
            lsplitRun: function () {
                var self = this, l = self.lsplit; if (self.lsplitBad() || self.busy) return;
                self.busy = true;
                self.post('/Inventory/Lots/SplitLot', { stockId: l.stockId, qty: num(l.qty), newLot: l.lot || null, status: l.status, reason: l.reason }, function (j) { return 'แยกเป็นล็อต ' + j.no + ' แล้ว'; })
                    .then(function () { self.lsplit = null; self.refresh(self.rec.id); }).catch(function () { }).finally(function () { self.busy = false; });
            },
        }));
    };

    // ---------------- Move docs ----------------
    window.movePage = function () {
        return P.realPage({ fullKey: 'wms.mv.full', base: '/Inventory/Moves', getUrl: '/Inventory/Moves/Get/', histUrl: '/Inventory/Moves/History/', histTab: 2 }, Object.assign({}, flow, {
            type: '', FILTERS: ['q', 'type'], users: [], busy: false,
            pick: { open: false, q: '', lpn: false, rows: [], idx: 0, busy: false },
            MT: { item: ['ทีละรายการ', 'ti-arrows-move'], lpn: ['ทั้ง LPN', 'ti-box-multiple'], replen: ['เติมหน้าหยิบ', 'ti-arrow-big-up-lines'], consol: ['รวมช่อง', 'ti-arrows-join'] },
            REASONS: ['ของวางผิดช่อง', 'จัดโซนใหม่', 'หน้าหยิบต่ำกว่าจุดเติม', 'รวมช่องเศษ เพิ่มช่องว่าง', 'ช่องชำรุด ต้องย้ายออก', 'อื่นๆ'],
            BLOCK: { LpnHold: 'LPN ถูกกัก', BlockedBin: 'ช่องถูกบล็อก', Hold: 'LPN ถูกกัก', Damaged: 'LPN ชำรุด', OnMove: 'อยู่ในใบย้ายอื่น', Allocated: 'มีของจองแล้ว' },
            init: function () {
                var self = this;
                P.realKeys([['F2', 'เลือกสต็อก / LPN ที่จะย้าย']]);
                P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.code || 'ใหม่ ยังไม่บันทึก' } : null; };
                P.getJson('/Inventory/Moves/Users').then(function (u) { self.users = u || []; }).catch(function () { });
                var q = new URLSearchParams(location.search).get('q'); if (q) self.q = q;
                self.load();
                var lpns = new URLSearchParams(location.search).get('lpns');
                if (lpns) self.fromLpns(lpns.split(','));
            },
            params: function () { var p = { tab: this.stage, page: this.page, size: this.size }; if (this.q) p.q = this.q; if (this.type) p.type = this.type; return p; },
            mtText: function (t) { return (this.MT[t] || [t])[0]; }, mtIcon: function (t) { return (this.MT[t] || ['', 'ti-arrows-move'])[1]; },
            tabs: function () { var t = ['หัวใบย้าย', 'รายการย้าย']; if (!this.isNew) t.push('ประวัติ'); return t; },
            canEdit: function () { return this.rec && (this.isNew || this.rec.head.status === 'Open'); },
            canRun: function () { return this.rec && !this.isNew && (this.rec.head.status === 'Open' || this.rec.head.status === 'Doing'); },
            fromServer: function (j) {
                j.code = j.head.code; j.head.whoId = j.head.whoId || ''; j.head.note = j.head.note || ''; j.head.reason = j.head.reason || '';
                j.lines.forEach(function (l) { l.qty = l.qty; l.to = l.to || ''; });
                return j;
            },
            payload: function () {
                var r = this.rec, h = r.head;
                return { id: r.id || null, head: { type: h.type, reason: h.reason, whoId: h.whoId || null, prio: Number(h.prio) || 2, scan: !!h.scan, note: h.note },
                    lines: r.lines.map(function (l) { return { stockId: l.stockId || null, palletId: l.palletId || null, qty: num(l.qty) || 0, to: String(l.to || '').trim().toUpperCase() }; }) };
            },
            validate: function () {
                var self = this, e = {};
                if (!self.rec.lines.length) e.lines = 1;
                self.rec.lines.forEach(function (l, k) { if (!l.palletId && self.lineBad(l)) e['q' + k] = 1; if (!String(l.to || '').trim()) e['t' + k] = 1; });
                self.errs = e;
                if (e.lines) { self.err = 'ใส่รายการที่จะย้ายอย่างน้อย 1 รายการ'; }
                return !Object.keys(e).length;
            },
            firstBadTab: function () { return 1; },
            afterOpen: function () { this.entReset(); },
            ent: { line: {} },
            entNew: function () { return { from: '', stockId: null, palletId: null, sku: '', name: '', uom: '', lot: '', lpn: '', qty: '', avail: 0, to: '', done: 0, status: 'Open' }; },
            add: function () {
                this.startNew({ id: null, code: '', head: { code: '', type: 'item', status: 'Open', reason: 'ของวางผิดช่อง', whoId: '', who: '', prio: 2, created: new Date().toISOString(), done: null, by: '', note: '', scan: true }, lines: [] });
                this.goTab(1);
                var self = this; self.$nextTick(function () { var f = document.querySelector('[data-ent="line"] [data-f="from"]'); if (f) f.focus(); });
            },
            fromLpns: function (nos) {
                var self = this;
                self.add(); self.rec.head.type = 'lpn';
                Promise.all(nos.filter(Boolean).map(function (no) { return P.getJson('/Inventory/Moves/Pick?lpn=true&q=' + encodeURIComponent(no)).then(function (r) { return (r || []).filter(function (x) { return x.lpn === no; })[0]; }).catch(function () { return null; }); }))
                    .then(function (list) { list.filter(Boolean).forEach(function (x) { var l = self.entNew(); self.fill(l, x); self.rec.lines.push(l); }); history.replaceState(null, '', '/Inventory/Moves'); });
            },
            fill: function (l, x) {
                Object.assign(l, { from: x.from, stockId: x.stockId || null, palletId: x.palletId || null, sku: x.palletId ? (x.sku || x.skus + ' SKU') : x.sku, name: x.palletId ? (x.skus > 1 ? 'หลาย SKU' : x.name || '') : x.name,
                    uom: x.uom || '', lot: x.lot || '', lpn: x.lpn || '', avail: x.avail, qty: x.palletId ? x.avail : (l.qty || x.avail) });
            },
            // ---- F2 picker ----
            openPick: function () {
                var self = this, e = self.ent.line;
                self.pick = { open: true, q: e.from || '', lpn: self.rec.head.type === 'lpn', rows: [], idx: 0, busy: false };
                self.runPick();
                self.$nextTick(function () { var f = document.getElementById('pickQ'); if (f) f.focus(); });
            },
            runPick: function () {
                var self = this, k = self.pick;
                k.busy = true;
                var u = '/Inventory/Moves/Pick?lpn=' + k.lpn + '&q=' + encodeURIComponent(k.q || '') + (self.rec.id ? '&ex=' + self.rec.id : '');
                k.lastQ = k.q;
                P.getJson(u).then(function (r) { k.rows = r || []; k.idx = 0; }).catch(function (e) { oms.toast(e.message); }).finally(function () { k.busy = false; });
            },
            pickKey: function (ev) {
                var k = this.pick;
                if (ev.key === 'ArrowDown') { ev.preventDefault(); k.idx = Math.min(k.rows.length - 1, k.idx + 1); }
                else if (ev.key === 'ArrowUp') { ev.preventDefault(); k.idx = Math.max(0, k.idx - 1); }
                else if (ev.key === 'Enter') { ev.preventDefault(); if (ev.target.id === 'pickQ' && document.activeElement === ev.target && k.lastQ !== k.q) { k.lastQ = k.q; this.runPick(); } else if (k.rows[k.idx]) this.choose(k.rows[k.idx]); }
                else if (ev.key === 'Escape') { ev.preventDefault(); ev.stopPropagation(); k.open = false; }
            },
            choose: function (x) {
                var self = this;
                if (x.blocked) { oms.toast('เลือกไม่ได้: ' + (self.BLOCK[x.blocked] || x.blocked)); return; }
                var dup = self.rec.lines.some(function (l) { return (x.stockId && l.stockId === x.stockId) || (x.palletId && l.palletId === x.palletId); });
                if (dup) { oms.toast('รายการนี้อยู่ในใบแล้ว'); return; }
                self.fill(self.ent.line, x); self.pick.open = false;
                self.$nextTick(function () { var f = document.querySelector('[data-ent="line"] [data-f="' + (x.palletId ? 'to' : 'qty') + '"]'); if (f) { f.focus(); f.select && f.select(); } });
            },
            addLine: function () {
                var e = this.ent.line;
                if (!e.stockId && !e.palletId) { this.openPick(); return; }
                if (!e.palletId && this.lineBad(e)) { var q = document.querySelector('[data-ent="line"] [data-f="qty"]'); if (q) q.focus(); return; }
                this.gridAdd('line', this.rec.lines, ['qty', 'to']);
            },
            lineBad: function (l) { var v = num(l.qty); return (l.stockId || l.palletId) && !l.palletId && (v == null || v <= 0 || v > l.avail); },
            totQty: function () { return this.rec ? this.rec.lines.reduce(function (a, l) { return a + (num(l.qty) || 0); }, 0) : 0; },
            doneQty: function () { return this.rec ? this.rec.lines.reduce(function (a, l) { return a + (Number(l.done) || 0); }, 0) : 0; },
            whoName: function (id) { var u = this.users.filter(function (x) { return x.id === id; })[0]; return u ? u.name : ''; },
            confirmAll: function () {
                var self = this, h = self.rec.head;
                if (self.dirty()) { oms.toast('บันทึกการแก้ไขก่อน แล้วค่อยยืนยันการย้าย'); return; }
                var open = self.rec.lines.filter(function (l) { return l.status === 'Open'; }).length;
                oms.ask({ title: 'ยืนยันย้ายของ ' + h.code + '?', message: 'ย้ายจริง ' + open + ' รายการจากหน้าเว็บ (ไม่ผ่านการสแกน) ยอดสต็อกตามตำแหน่งจะเปลี่ยนทันที', ok: 'ย้ายเลย', cancel: 'ยกเลิก' })
                    .then(function (y) {
                        if (!y || self.busy) return;
                        self.busy = true;
                        self.post('/Inventory/Moves/Confirm/' + self.rec.id, {}, function (j) { return 'ยืนยันใบย้าย ' + h.code + ' แล้ว · ย้าย ' + j.done + ' รายการ'; })
                            .catch(function () { }).finally(function () { self.busy = false; self.refresh(self.rec.id); });
                    });
            },
            cancelDoc: function () {
                var self = this, h = self.rec.head;
                oms.ask({ title: 'ยกเลิกใบย้าย ' + h.code + '?', message: 'รายการที่ยังไม่ย้ายจะถูกยกเลิก · ที่ย้ายไปแล้วไม่ถูกย้อนกลับ', ok: 'ยกเลิกใบ', cancel: 'ไม่ยกเลิก', danger: true, input: { label: 'เหตุผล', min: 3 } })
                    .then(function (y) { if (y) self.post('/Inventory/Moves/Cancel/' + self.rec.id, { reason: y }, 'ยกเลิก ' + h.code + ' แล้ว').then(function () { self.refresh(self.rec.id); }); });
            },
            bulk: function (what) {
                var self = this;
                if (what !== 'cancel') return self.notReady(what === 'print' ? 'พิมพ์ใบย้าย' : 'มอบงานหลายใบ');
                oms.ask({ title: 'ยกเลิก ' + self.sel.length + ' ใบย้าย?', message: 'เฉพาะใบที่ยังย้ายไม่เสร็จ', ok: 'ยกเลิกใบ', cancel: 'ไม่ยกเลิก', danger: true, input: { label: 'เหตุผล', min: 3 } })
                    .then(function (y) { if (y) self.post('/Inventory/Moves/BulkCancel', { ids: self.sel, reason: y }, function (j) { return 'ยกเลิก ' + j.done + ' ใบ'; }).then(function () { self.sel = []; self.refresh(self.open && self.rec ? self.rec.id : null); }); });
            },
        }));
    };

    // ---------------- Movement history ----------------
    window.histPage = function () {
        return P.realPage({ fullKey: 'wms.mvt.full', base: '/Inventory/History', getUrl: '/Inventory/History/Get/', histUrl: '', histTab: -1 }, Object.assign({}, flow, {
            type: '', range: '7', owner: '', FILTERS: ['q', 'type', 'owner'],
            T: { Receive: ['รับเข้า', 'ok', 'ti-package-import'], Putaway: ['จัดเก็บ', 'info', 'ti-arrow-bar-to-down'], Pick: ['หยิบ', 'acc', 'ti-hand-grab'],
                Move: ['ย้ายในคลัง', 'info', 'ti-arrows-move'], Replen: ['เติมหน้าหยิบ', 'info', 'ti-arrow-big-up-lines'], Adjust: ['ปรับสต็อก', 'warn', 'ti-adjustments'], Count: ['ผลนับ', 'warn', 'ti-checklist'],
                Return: ['รับคืน', 'ok', 'ti-arrow-back-up'], Transfer: ['โอน', 'acc', 'ti-transfer'], Split: ['แยกล็อต', 'info', 'ti-arrows-split-2'],
                KitConsume: ['ใช้ประกอบ', 'acc', 'ti-puzzle'], KitProduce: ['ได้ชุด', 'ok', 'ti-puzzle'] },
            init: function () { var self = this, q = new URLSearchParams(location.search).get('q'); if (q) { self.q = q; self.range = '90'; } P.realKeys(); P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.doc || '' } : null; }; self.load(); },
            params: function () { var p = { tab: this.stage, range: this.range, page: this.page, size: this.size }; if (this.q) p.q = this.q; if (this.type) p.type = this.type; if (this.owner) p.owner = this.owner; return p; },
            tText: function (t) { return (this.T[t] || [t])[0]; }, tChip: function (t) { return (this.T[t] || ['', 'mute'])[1]; }, tIcon: function (t) { return (this.T[t] || ['', '', 'ti-point'])[2]; },
            isInt: function (r) { return r.grp === 'int'; },
            qtyText: function (r) { return this.isInt(r) ? this.n(Math.abs(r.qty)) : (r.qty > 0 ? '+' : '') + this.n(r.qty); },
            qtyCls: function (r) { return this.isInt(r) ? 'dim' : r.qty < 0 ? 'bad' : 'okc'; },
            tabs: function () { return ['รายละเอียด', 'ความเคลื่อนไหวของ SKU นี้']; },
            fromServer: function (j) { j.code = j.head.doc; return j; },
            payload: function () { return {}; },
            add: function () { oms.toast('ความเคลื่อนไหวเกิดจากงานจริงเท่านั้น แก้ไม่ได้'); },
            docHref: function (h) {
                var t = h && h.docType;
                return { ReceivingLine: '/Inbound/Receive', ReceivingLineCancellation: '/Inbound/Receive', Adjustment: '/Inventory/Adjust', CycleCountLine: '/Inventory/Counts',
                    MoveDocLine: '/Inventory/Moves', PickTaskLine: '/Outbound/Picks', SalesOrderCancel: '/Outbound/Orders', TransferOrderLine: '/Inventory/Transfers', KitWorkOrderLine: '/Inventory/Kitting', KitWorkOrderOutput: '/Inventory/Kitting' }[t] || null;
            },
        }));
    };

    // ---------------- Audit log (ประวัติการแก้ไข): audit.ChangeLog + security.AuditLog, read only ----------------
    window.auditPage = function () {
        return P.realPage({ fullKey: 'wms.audit.full', base: '/System/Audit', getUrl: '/System/Audit/Get?id=' }, Object.assign({}, flow, {
            range: '7', user: '', FILTERS: ['q', 'user'],
            A: { Update: ['แก้ไข', 'info', 'ti-pencil'], Insert: ['เพิ่ม', 'ok', 'ti-plus'], Delete: ['ลบ', 'error', 'ti-trash'],
                LoginSuccess: ['เข้าระบบ', 'mute', 'ti-login'], LoginFailure: ['เข้าระบบไม่สำเร็จ', 'warn', 'ti-lock-exclamation'], AccountLockout: ['บัญชีถูกล็อก', 'error', 'ti-lock'],
                PasswordChangedSelf: ['เปลี่ยนรหัสผ่าน', 'mute', 'ti-key'], PasswordResetAdmin: ['รีเซ็ตรหัสผ่าน', 'warn', 'ti-key'] },
            init: function () { var self = this; P.realKeys([]); P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.code } : null; }; self.load(); },
            params: function () { var p = { tab: this.stage, range: this.range, page: this.page, size: this.size }; if (this.q) p.q = this.q; if (this.user) p.user = this.user; return p; },
            aText: function (a) { return (this.A[a] || [a])[0]; }, aChip: function (a) { return (this.A[a] || ['', 'mute'])[1]; }, aIcon: function (a) { return (this.A[a] || ['', '', 'ti-point'])[2]; },
            who: function (u) { return u || 'ระบบ'; },
            screen: function (t) { return t === 'security.AuditLog' ? 'เข้าระบบ / รหัสผ่าน' : (P.histEnt || {})[t] || t; },
            label: function (f) { return (P.histField || {})[f] || f; },
            fieldsText: function (r) { return r.table === 'security.AuditLog' ? '—' : r.rows > 1 ? r.rows + ' แถวพร้อมกัน' : r.action === 'Update' ? r.fields + ' ฟิลด์' : 'ทั้งเรคคอร์ด'; },
            tabs: function () { return ['สิ่งที่เปลี่ยน', 'ประวัติของรายการนี้']; },
            payload: function () { return null; },
            fromServer: function (j) { j.code = j.head.code; return j; },
            add: function () { oms.toast('ประวัติการแก้ไขบันทึกอัตโนมัติ เพิ่มหรือแก้เองไม่ได้'); },
            openSource: function () {
                var h = this.rec && this.rec.head; if (!h) return;
                var map = { 'inventory.Lots': '/Inventory/Lots?q=', 'inventory.Pallets': '/Inventory/Lots?view=lpn&q=', 'inventory.MoveDocs': '/Inventory/Moves?q=', 'master.Locations': '/Master/Locations?q=',
                    'master.Warehouses': '/Master/Warehouses?q=', 'master.Owners': '/Master/Storers?q=', 'master.Customers': '/Master/Consignees?q=', 'master.Products': '/Master/Skus?q=',
                    'outbound.SalesOrders': '/Outbound/Orders?q=', 'inbound.PurchaseOrders': '/Inbound/PurchaseOrders?q=' };
                var u = map[h.table]; if (!u) { oms.toast('หน้านี้ยังเปิดจากประวัติไม่ได้'); return; }
                location.href = u + encodeURIComponent(h.record || '');
            },
        }));
    };
})();
