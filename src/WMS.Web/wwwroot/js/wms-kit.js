// /Inventory/Kitting ประกอบชุด (BOM step 4, migration 109). Data: KittingController.
// Needs wms-master.js + wms-site.js (P.realPage) + wms-flow.js (flow helpers, dtm) loaded first.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var dtm = function (d) { if (!d) return '—'; var x = new Date(d); return ('0' + x.getDate()).slice(-2) + '/' + ('0' + (x.getMonth() + 1)).slice(-2) + ' ' + ('0' + x.getHours()).slice(-2) + ':' + ('0' + x.getMinutes()).slice(-2); };
    var num = function (v) { if (v === '' || v == null) return null; var x = Number(String(v).replace(/,/g, '')); return isNaN(x) ? null : x; };
    var r4 = function (v) { return Math.round(v * 10000) / 10000; };
    var local = function (d) { if (!d) return ''; var x = new Date(d); x.setMinutes(x.getMinutes() - x.getTimezoneOffset()); return x.toISOString().slice(0, 16); };
    var WS = { Draft: ['ร่าง', 'warn'], Released: ['ปล่อยแล้ว', 'info'], Picking: ['รอหยิบชิ้นส่วน', 'info'], InProgress: ['กำลังประกอบ', 'warn'], Completed: ['เสร็จ', 'ok'], Cancelled: ['ยกเลิก', 'mute'] };
    Object.assign(P.histEnt || {}, { 'inventory.KitWorkOrders': 'ใบงานประกอบ', 'inventory.KitWorkOrderLines': 'ชิ้นส่วน' });
    Object.assign(P.histField || {}, { WoNumber: 'เลขที่ใบงาน', WoType: 'ประเภท', PlannedQty: 'จำนวนสั่ง', ProducedQty: 'ประกอบแล้ว', StationLocationId: 'สถานี', OutputLocationId: 'ตำแหน่งเก็บ',
        OutputLotNo: 'ล็อตชุด', OutputExpiry: 'หมดอายุชุด', DueAt: 'กำหนดเสร็จ', ReleasedAt: 'ปล่อยเมื่อ', StartedAt: 'เริ่มประกอบ', CompletedAt: 'เสร็จเมื่อ', CloseNote: 'ปิดใบงาน',
        QtyPerKit: 'ต่อชุด', RequiredQty: 'ต้องใช้', AllocatedQty: 'จอง', ConsumedQty: 'ใช้ไป', ScrapQty: 'เสีย', BomId: 'BOM' });

    window.kitPage = function () {
        return P.realPage({ fullKey: 'wms.kit.full', base: '/Inventory/Kitting', getUrl: '/Inventory/Kitting/Get/', histUrl: '/Inventory/Kitting/History/', histTab: 4 }, {
            stage: 'open', type: '', FILTERS: ['q', 'type'], busy: false, dtm: dtm, num: num,
            kits: { open: false, q: '', rows: [], idx: 0, busy: false },
            bt: { open: false, qty: '', note: '', scrap: {} },
            rl: { open: false, plan: null, mode: 'now' },
            picks: [],
            sn: { lines: {}, kit: null, counts: {} },
            init: function () {
                var self = this;
                P.realKeys([['F2', 'เลือกชุด (ใบใหม่) / บันทึกผลประกอบ']]);
                P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.code || 'ใหม่ ยังไม่บันทึก' } : null; };
                self.load();
            },
            params: function () { var p = { tab: this.stage, page: this.page, size: this.size }; if (this.q) p.q = this.q; if (this.type) p.type = this.type; return p; },
            // de-kit (WoType Disassemble, step 5): line 0 = the kit taken apart, other lines = parts returned
            isDk: function () { return !!this.rec && this.rec.head.type === 'Disassemble'; },
            L: function (asm, dk) { return this.isDk() ? dk : asm; },
            isKitLine: function (l) { return this.isDk() && l.lineNo === 0; },
            kitLine: function () { var ls = this.rec.lines; for (var i = 0; i < ls.length; i++) if (ls[i].lineNo === 0) return ls[i]; return null; },
            partLines: function () { var self = this; return self.rec.lines.filter(function (l) { return !self.isKitLine(l); }); },
            wsText: function (s) { return (WS[s] || [s])[0]; }, wsChip: function (s) { return (WS[s] || ['', 'mute'])[1]; },
            // pane chip: a released order says whether its reservation covers the whole plan (kitting v2 partial reserve)
            headSt: function () { var s = this.rec.head.status; if (s !== 'Released' && s !== 'Picking') return this.wsText(s); return this.wsText(s) + (this.partial() ? ' · จองบางส่วน ' + this.n(this.covered()) + '/' + this.n(this.rec.head.planned) : ' · จองครบ'); },
            // whole kits the reservations cover (same rule as KitWorkOrderService.Target: line RequiredQty scaled to K kits)
            target: function (l, k) {
                var p = this.rec.head.planned || 0;
                if (k >= p) return l.required || 0;
                if (this.isDk()) return r4(l.per * k);
                var t = (l.required || 0) * k / p;
                return l.required === Math.floor(l.required) ? Math.ceil(t - 0.000001) : r4(t);
            },
            covered: function () {
                var self = this, h = self.rec.head; if (!self.rec.lines.length || h.status === 'Draft') return 0;
                var ls = self.isDk() ? [self.kitLine()].filter(Boolean) : self.rec.lines, k = h.planned || 0;
                while (k > 0 && ls.some(function (l) { return self.target(l, k) > (l.allocated || 0) + 0.00001; })) k--;
                return Math.max(k, h.produced || 0);
            },
            partial: function () { var s = this.rec && !this.isNew && this.rec.head.status; return (s === 'Released' || s === 'Picking' || s === 'InProgress') && this.covered() < (this.rec.head.planned || 0); },
            isOpenSt: function (s) { return s !== 'Completed' && s !== 'Cancelled'; },
            tabs: function () { return this.isNew ? ['ใบงาน', 'ชิ้นส่วน'] : ['ใบงาน', 'ชิ้นส่วน', 'ผลผลิต', 'ที่มาของล็อต', 'ประวัติ']; },
            canEdit: function () { return this.rec && (this.isNew || this.rec.head.status === 'Draft'); },
            canBatch: function () { var s = this.rec && !this.isNew && this.rec.head.status; return (s === 'Released' || s === 'Picking' || s === 'InProgress') && this.canMake() > 0; },
            canCancel: function () { var h = this.rec && !this.isNew && this.rec.head; return h && (h.status === 'Draft' || h.status === 'Released' || h.status === 'Picking') && !h.produced; },
            fromServer: function (j) {
                var h = j.head;
                j.id = h.id; j.code = h.code;
                ['station', 'outputLoc', 'lotNo', 'note'].forEach(function (k) { h[k] = h[k] || ''; });
                h.expiry = h.expiry ? String(h.expiry).slice(0, 10) : ''; h.due = local(h.due);
                this.picks = [];
                if (h.type !== 'Disassemble' && h.station && /^(Released|Picking|InProgress)$/.test(h.status)) this.loadPicks(h.id);
                return j;
            },
            payload: function () {
                var r = this.rec, h = r.head;
                return { id: r.id || null, head: { type: h.type || 'Assemble', kitProductId: h.kitProductId || null, planned: num(h.planned) || 0, station: h.station || null, outputLoc: h.outputLoc || null,
                    lotNo: h.lotNo || null, expiry: h.expiry || null, due: h.due ? new Date(h.due).toISOString() : null, prio: Number(h.prio) || 2, note: h.note || null } };
            },
            validate: function () {
                var h = this.rec.head, e = {}, q = num(h.planned);
                if (!h.kitProductId) e.kit = 1;
                if (q == null || q <= 0 || q !== Math.floor(q)) e.planned = 1;
                this.errs = e;
                return !Object.keys(e).length;
            },
            firstBadTab: function () { return 0; },
            afterOpen: function () { this.bt.open = false; this.rl.open = false; },
            add: function (type) {
                this.startNew({ id: null, code: '', head: { code: '', type: type === 'Disassemble' ? 'Disassemble' : 'Assemble', status: 'Draft', kitProductId: null, kitCode: '', kitName: '', owner: '', bomVersion: 0, kitTracking: '',
                    planned: '', produced: 0, prio: 2, station: '', outputLoc: '', lotNo: '', expiry: '', due: '', note: '' }, lines: [], outputs: [], trace: [] });
                var self = this; self.$nextTick(function () { self.openKits(); });
            },
            // ---- kit picker (F2 on a new order) ----
            openKits: function () { var self = this; self.kits = { open: true, q: '', rows: [], idx: 0, busy: false }; self.runKits(); self.$nextTick(function () { var f = document.getElementById('kitQ'); if (f) f.focus(); }); },
            runKits: function () {
                var k = this.kits; k.busy = true; k.lastQ = k.q;
                P.getJson('/Inventory/Kitting/Kits?q=' + encodeURIComponent(k.q || '')).then(function (r) { k.rows = r || []; k.idx = 0; }).catch(function (e) { oms.toast(e.message); }).finally(function () { k.busy = false; });
            },
            kitKey: function (ev) {
                var k = this.kits;
                if (ev.key === 'ArrowDown') { ev.preventDefault(); k.idx = Math.min(k.rows.length - 1, k.idx + 1); }
                else if (ev.key === 'ArrowUp') { ev.preventDefault(); k.idx = Math.max(0, k.idx - 1); }
                else if (ev.key === 'Enter') { ev.preventDefault(); if (ev.target.id === 'kitQ' && k.lastQ !== k.q) this.runKits(); else if (k.rows[k.idx]) this.chooseKit(k.rows[k.idx]); }
                else if (ev.key === 'Escape') { ev.preventDefault(); ev.stopPropagation(); k.open = false; }
            },
            chooseKit: function (x) {
                var self = this, h = self.rec.head;
                Object.assign(h, { kitProductId: x.id, kitCode: x.code, kitName: x.name, owner: x.owner, bomVersion: x.version, station: h.station || x.station || '', buildable: x.buildable, pick: x });
                var can = self.isDk() ? x.onHand : x.buildable;
                if (!h.planned && can > 0) h.planned = String(Math.floor(can));
                self.kits.open = false;
                P.getJson('/Inventory/Kitting/Components/' + x.id).then(function (r) {
                    var ls = (r || []).map(function (c, i) { return { id: null, lineNo: i + 1, sku: c.sku, name: c.name, uom: c.uom, subKit: c.subKit, per: c.per, scrapPct: self.isDk() ? 0 : (c.scrapPct || 0), required: 0, allocated: 0, consumed: 0, scrap: 0, isPackaging: c.isPackaging, avail: c.avail }; });
                    if (self.isDk()) ls.unshift({ id: null, lineNo: 0, sku: x.code, name: x.name, uom: '', per: 1, scrapPct: 0, required: 0, allocated: 0, consumed: 0, scrap: 0, isPackaging: false, avail: x.onHand });
                    self.rec.lines = ls;
                }).catch(function (e) { oms.toast(e.message); });
                self.$nextTick(function () { var f = self.$refs.body && self.$refs.body.querySelector('[x-model="rec.head.planned"]'); if (f) { f.focus(); f.select(); } });
            },
            setType: function () { var h = this.rec.head; if (h.pick) { h.planned = ''; this.chooseKit(h.pick); } },
            // ---- figures ----
            reqOf: function (l) {
                if (!(this.isNew || this.rec.head.status === 'Draft')) return l.required;
                if (this.isDk()) return r4(l.per * (num(this.rec.head.planned) || 0));
                // same rule as KitComponent.Required on the server: BOM qty + scrap allowance, whole units stay whole
                var bom = r4(l.per * (num(this.rec.head.planned) || 0)), sp = l.scrapPct || 0;
                if (sp <= 0) return bom;
                var t = bom * (1 + sp / 100);
                return bom === Math.floor(bom) ? Math.ceil(t - 0.000001) : r4(t);
            },
            // more than the reservation still holds: the server reserves the difference from free stock in the same step
            extraOf: function (l) { return r4(Math.max(0, this.useOf(l) + (num(this.bt.scrap[l.id]) || 0) - this.reservedOf(l))); },
            reservedOf: function (l) { return r4(Math.max(0, (l.allocated || 0) - (l.consumed || 0) - (l.scrap || 0))); },
            left: function () { return this.rec ? Math.max(0, (this.rec.head.planned || 0) - (this.rec.head.produced || 0)) : 0; },
            pct: function () { var h = this.rec.head; return Math.min(100, Math.round((h.produced || 0) * 100 / Math.max(1, num(h.planned) || 1))); },
            canMake: function () {
                var self = this, ls = self.rec.lines;
                if (!ls.length || self.rec.head.status === 'Draft' || self.isNew) return 0;
                // de-kit: kits reserved + free kits (a batch tops up the reservation)
                if (self.isDk()) { var kl = self.kitLine(); return kl ? Math.min(self.left(), Math.floor(self.reservedOf(kl) + (kl.avail || 0) + 0.00001)) : 0; }
                return Math.min(self.left(), Math.min.apply(null, ls.map(function (l) { return Math.floor(r4(self.reservedOf(l) / l.per) + 0.00001); })));
            },
            buildable: function () { if (this.isDk()) { var kl = this.kitLine(); return kl ? Math.floor(kl.avail || 0) : 0; } var ls = this.rec.lines; return ls.length ? Math.min.apply(null, ls.map(function (l) { return Math.floor((l.avail || 0) / l.per); })) : 0; },
            scrapTot: function () { return this.partLines().reduce(function (a, l) { return a + (Number(l.scrap) || 0); }, 0); },
            scrapText: function () { var s = this.partLines().filter(function (l) { return l.scrap > 0; }).map(function (l) { return l.sku + ' ' + l.scrap; }); return s.length ? s.join(' · ') : 'ไม่มีของเสีย'; },
            expiryRuleText: function () { var r = this.rec.head.expiryRule; return r === 'ShelfLife' ? 'วันประกอบ + อายุสินค้า' : r === 'Manual' ? 'ไม่ระบุ' : 'วันหมดอายุของชิ้นส่วนที่เร็วสุด'; },
            flowSteps: function () {
                var s = this.rec.head.status, h = this.rec.head, order = ['Draft', 'Released', 'InProgress', 'Completed'], at = order.indexOf(s === 'Picking' ? 'Released' : s);
                if (s === 'Cancelled') return [{ t: 'ร่าง', c: 'd' }, { t: 'ยกเลิก · ' + (h.cancelReason || ''), c: 'x' }];
                var lab = this.isDk() ? ['ร่าง', 'ปล่อย + จองชุด', 'กำลังแยก ' + this.n(h.produced) + ' / ' + this.n(h.planned), 'เสร็จ · ตัดชุด + คืนชิ้นส่วนเข้าสต็อก']
                    : ['ร่าง', 'ปล่อย + จองชิ้นส่วน', 'กำลังประกอบ ' + this.n(h.produced) + ' / ' + this.n(h.planned), 'เสร็จ · ตัดชิ้นส่วน + เพิ่มสต็อกชุด'];
                return lab.map(function (t, i) { return { t: t, c: i < at || s === 'Completed' ? 'd' : i === at ? 'c' : '' }; });
            },
            barText: function () {
                if (!this.rec || this.isNew) return this.L('บันทึกเป็นร่างก่อน แล้วกด ปล่อย + จองชิ้นส่วน', 'บันทึกเป็นร่างก่อน แล้วกด ปล่อย + จองชุด');
                var s = this.rec.head.status;
                if (this.isDk()) return s === 'Draft' ? 'ร่าง · แก้ได้ · ปล่อยแล้วระบบจองชุดที่จะแยกตาม FIFO / FEFO' : this.canBatch() ? 'เหลือ ' + this.n(this.left()) + ' ชุด · ปิดใบงานตอนนี้ = ชุดที่จองเหลือคืนเป็นของว่าง' : s === 'Completed' ? 'เสร็จแล้ว · แยกได้ ' + this.n(this.rec.head.produced) + ' ชุด' : 'ยกเลิกแล้ว';
                return s === 'Draft' ? 'ร่าง · แก้ได้ · ปล่อยแล้วระบบจองชิ้นส่วนตาม FIFO / FEFO' : this.canBatch() ? 'เหลือ ' + this.n(this.left()) + ' ชุด · ปิดใบงานตอนนี้ = ชิ้นส่วนที่จองเหลือคืนเข้าสต็อก' : s === 'Completed' ? 'เสร็จแล้ว · ประกอบได้ ' + this.n(this.rec.head.produced) + ' ชุด' : 'ยกเลิกแล้ว';
            },
            // ---- actions ----
            act: function (url, body, msg) {
                var self = this, id = self.rec.id;
                if (self.busy) return Promise.resolve();
                self.busy = true; self.err = '';
                return P.postJson(url, body || {}).then(function (j) { oms.toast(typeof msg === 'function' ? msg(j) : msg); self.orig = JSON.stringify(self.payload()); self.load(id); self.fetchRec(id); return j; })
                    .catch(function (e) { self.err = e.message; oms.toast(e.message); throw e; }).finally(function () { self.busy = false; });
            },
            // release dialog (kitting v2): server says how many whole kits free stock covers; reserve all, only those, or wait
            release: function () {
                var self = this;
                if (self.dirty()) { oms.toast('บันทึกการแก้ไขก่อน แล้วค่อยปล่อยใบงาน'); return; }
                if (self.busy) return;
                self.busy = true;
                P.getJson('/Inventory/Kitting/ReservePlan/' + self.rec.id).then(function (j) {
                    self.rl = { open: true, plan: j, mode: j.reachable > 0 ? 'now' : 'wait' };
                    self.$nextTick(function () { var b = document.querySelector('.mk-rel .ft .pri'); if (b) b.focus(); });
                }).catch(function (e) { oms.toast(e.message); }).finally(function () { self.busy = false; });
            },
            rlFull: function () { return this.rl.plan && this.rl.plan.reachable >= this.rl.plan.planned; },
            rlShortText: function () {
                var p = this.rl.plan; if (!p) return '';
                var s = p.lines.filter(function (l) { return l.kits < p.planned; }).map(function (l) { return l.sku + ' อีก ' + r4(l.need - l.allocated - l.free); });
                return s.length ? ' (ขาด ' + s.join(', ') + ')' : '';
            },
            submitRelease: function () {
                var self = this, p = self.rl.plan, h = self.rec.head;
                if (!p || self.rl.mode === 'wait') { self.rl.open = false; return; }
                var full = self.rlFull(), body = full ? {} : { kits: p.reachable };
                self.act('/Inventory/Kitting/Release/' + self.rec.id, body, 'ปล่อย ' + h.code + ' แล้ว · ' + (full ? self.L('จองชิ้นส่วนครบ', 'จองชุดครบ') : 'จอง ' + self.n(p.reachable) + ' / ' + self.n(p.planned) + ' ชุด'))
                    .then(function () { self.rl.open = false; }).catch(function () { });
            },
            // ---- pick to station (kitting v2 step 4) ----
            loadPicks: function (id) {
                var self = this;
                P.getJson('/Inventory/Kitting/Picks/' + id).then(function (j) {
                    if (!self.rec || self.rec.id !== id) return;
                    self.picks = j.rows || [];
                    self.loadSn();
                }).catch(function () { });
            },
            showPicks: function () { return this.rec && !this.isNew && !this.isDk() && this.picks.length > 0; },
            pickSum: function () {
                var todo = this.picks.filter(function (p) { return !p.picked; }).length, st = this.rec.head.station;
                return todo ? 'รอหยิบ ' + todo + ' รายการไปสถานี ' + st + ' · คนหยิบเห็นงานนี้ในแอปสแกน "หยิบ" (ใบงานประกอบ) · ยิง Serial ตอนหยิบได้เลย ไม่ต้องยิงซ้ำตอนประกอบ'
                    : 'ชิ้นส่วนที่จองอยู่ที่สถานี ' + st + ' ครบแล้ว';
            },
            pickOne: function (p) {
                var self = this;
                self.act('/Inventory/Kitting/Pick/' + self.rec.id, { allocId: p.allocId }, 'หยิบ ' + p.sku + ' ' + self.n(p.qty) + ' ไป ' + self.rec.head.station + ' แล้ว').catch(function () { });
            },
            topUp: function () {
                var self = this;
                self.act('/Inventory/Kitting/TopUp/' + self.rec.id, {}, function (j) { return 'จองเพิ่ม ' + self.n(j.added) + ' ชุด'; }).catch(function () { });
            },
            useOf: function (l) {
                var q = num(this.bt.qty) || 0, use = r4(l.per * q);
                if (this.isDk()) return use;
                // last batch only absorbs a rounding remainder (fractional parts), never the scrap allowance
                if (q > 0 && q === this.left()) { var rest = r4(this.reservedOf(l) - (num(this.bt.scrap[l.id]) || 0) - use); if (rest > 0 && rest <= 0.001) use = r4(use + rest); }
                return use;
            },
            bLines: function () { return this.isDk() ? this.partLines() : this.rec.lines; },
            backOf: function (l) { return r4(Math.max(0, this.useOf(l) - (num(this.bt.scrap[l.id]) || 0))); },
            batchBad: function () {
                var self = this, q = num(self.bt.qty);
                if (q == null || q <= 0 || q !== Math.floor(q) || q > self.left()) return true;
                if (self.isDk()) return q > self.canMake() || self.partLines().some(function (l) { var s = num(self.bt.scrap[l.id]) || 0; return s < 0 || s > self.useOf(l) + 0.00001; });
                return self.rec.lines.some(function (l) { var s = num(self.bt.scrap[l.id]) || 0; return s < 0 || self.extraOf(l) > (l.avail || 0) + 0.00001; });
            },
            // ---- serials (kitting v2): lines whose SKU tracks serials, scanned per batch in the shared serial panel ----
            loadSn: function () {
                var self = this, id = self.rec && self.rec.id;
                self.sn = { lines: {}, kit: null, counts: {} };
                if (!id) return Promise.resolve();
                return P.getJson('/Inventory/Kitting/SerialNeeds/' + id).then(function (j) {
                    var c = {};
                    (j.counts || []).forEach(function (x) { c[(x.line || 'kit') + ':' + x.kind] = x.count; });
                    if (self.rec && self.rec.id === id) self.sn = { lines: j.lines || {}, kit: j.kit, counts: c };
                }).catch(function () { });
            },
            anySn: function () { var self = this; return this.bLines().some(function (l) { return !!self.sn.lines[l.id]; }); },
            mainKind: function () { return this.isDk() ? 'Back' : 'Use'; },
            snCount: function (lineId, kind) { return this.sn.counts[(lineId || 'kit') + ':' + kind] || 0; },
            snMain: function (l) { return this.isDk() ? this.backOf(l) : this.useOf(l); },
            snCls: function (have, need, ahead) { return have === need || (ahead && have > need) ? (need ? 'grn' : '') : have > need ? 'red' : 'amb'; },
            // kit serials: assemble = Make (kit SKU records serials at receive), de-kit = Take on line 0
            kitSn: function () {
                if (!this.isDk()) return this.sn.kit;
                var kl = this.kitLine(); return kl && this.sn.lines[kl.id] ? Object.assign({ required: true }, this.sn.lines[kl.id]) : null;
            },
            kitSnCount: function () { return this.isDk() ? this.snCount(this.kitLine().id, 'Take') : this.snCount(null, 'Make'); },
            snBad: function () {
                var self = this, q = num(self.bt.qty) || 0, bad = [];
                self.bLines().forEach(function (l) {
                    if (!self.sn.lines[l.id]) return;
                    var m = self.snMain(l), s = num(self.bt.scrap[l.id]) || 0, hm = self.snCount(l.id, self.mainKind()), hs = self.snCount(l.id, 'Scrap');
                    if (self.isDk() ? hm !== m : hm < m) bad.push(l.sku + ' ' + hm + '/' + self.n(m));   // assemble: extra scanned at pick wait for the next batch
                    if (hs !== s) bad.push(l.sku + ' ของเสีย ' + hs + '/' + self.n(s));
                });
                var k = self.kitSn();
                if (k) { var c = self.kitSnCount(); if (k.required === false ? (c !== 0 && c !== q) : c !== q) bad.push('Serial ชุด ' + c + '/' + self.n(q)); }
                return bad.join(', ');
            },
            snDetail: function (kind, line, title, need) {
                var self = this, id = self.rec.id, h = self.rec.head, path = id + '/' + kind + (line ? '/' + line : ''), rule = line ? self.sn.lines[line] : self.kitSn();
                return {
                    key: 'kit:' + id + ':' + (line || 'kit') + ':' + kind, title: title, sub: h.code + ' · ' + h.kitCode + ' · ' + self.L('ประกอบ ', 'แยก ') + self.n(num(self.bt.qty) || 0) + ' ชุด',
                    need: need, count: self.snCount(line, kind), canEdit: true, allowPaste: rule ? rule.paste !== false : true,
                    hint: ({ Strict: kind === 'Make' ? 'Serial ใหม่ของชุด · ต้องไม่ซ้ำกับที่มีในระบบ' : kind === 'Back' ? 'Serial ที่ประกอบอยู่ในชุดนี้' : 'ต้องเป็น Serial ที่อยู่ในสต็อก ณ ตำแหน่งที่จองไว้', Warn: 'Serial ที่ไม่เคยรับเข้าจะเตือน', None: '' })[rule && rule.check] || '',
                    url: '/Inventory/Kitting/Serials/' + path, listUrl: '/Inventory/Kitting/Serials/' + path, removeUrl: '/Inventory/Kitting/SerialsRemove/' + path,
                    onCount: function (c) { var m = Object.assign({}, self.sn.counts); m[(line || 'kit') + ':' + kind] = c; self.sn.counts = m; },
                    onClose: function () { self.loadSn(); }
                };
            },
            openPanel: function (d) { window.dispatchEvent(new CustomEvent('sn-open', { detail: d })); },
            // F3 in the panel switches between used / returned and scrapped serials of the same line
            openSn: function (l, scrap) {
                var back = this.isDk() ? 'กลับไปยิงของคืน' : 'กลับไปยิงของใช้';
                var main = this.snDetail(this.mainKind(), l.id, 'Serial · ' + l.sku + (this.isDk() ? ' (คืนเข้าสต็อก)' : ' (ใช้ประกอบ)'), this.snMain(l));
                var sc = this.snDetail('Scrap', l.id, 'Serial ของเสีย · ' + l.sku, num(this.bt.scrap[l.id]) || 0);
                main.altLabel = 'ยิงเป็นของเสีย'; sc.altLabel = back;
                main.alt = sc; sc.alt = main;
                this.openPanel(scrap ? sc : main);
            },
            openKitSn: function () {
                var q = num(this.bt.qty) || 0, h = this.rec.head;
                this.openPanel(this.isDk() ? this.snDetail('Take', this.kitLine().id, 'Serial ชุดที่แยก · ' + h.kitCode, q) : this.snDetail('Make', null, 'Serial ชุดที่ประกอบได้ · ' + h.kitCode, q));
            },
            openBatch: function () {
                if (!this.canBatch()) return;
                var self = this, sc = {};
                self.rec.lines.forEach(function (l) { sc[l.id] = ''; });
                self.loadSn();
                self.bt = { open: true, qty: String(self.canMake() || ''), note: '', scrap: sc };
                self.$nextTick(function () { var f = document.getElementById('btQty'); if (f) { f.focus(); f.select(); } });
            },
            submitBatch: function () {
                var self = this, b = self.bt, sc = {};
                if (self.batchBad() || self.busy) return;
                if (self.snBad()) { oms.toast('ยิง Serial ให้ครบก่อนบันทึก · ' + self.snBad()); return; }
                Object.keys(b.scrap).forEach(function (k) { var v = num(b.scrap[k]); if (v) sc[k] = v; });
                self.act('/Inventory/Kitting/Batch/' + self.rec.id, { qty: num(b.qty), scrap: sc, note: b.note || null },
                    function (j) { return 'บันทึกครั้งที่ ' + j.batchNo + ' · ' + self.n(j.qty) + ' ชุด' + (j.lot ? ' · ล็อต ' + j.lot : '') + (j.completed ? ' · ใบงานเสร็จแล้ว' : ''); })
                    .then(function () { b.open = false; self.goTab(2); }).catch(function () { });
            },
            closeShort: function () {
                var self = this, h = self.rec.head;
                oms.ask({ title: 'ปิดใบงาน ' + h.code + ' ทั้งที่ยังไม่ครบ?', message: 'ประกอบได้ ' + self.n(h.produced) + ' / ' + self.n(h.planned) + ' ชุด · ชิ้นส่วนที่จองไว้แต่ไม่ได้ใช้จะคืนเป็นของว่าง', ok: 'ปิดใบงาน', cancel: 'ยังไม่ปิด' })
                    .then(function (y) { if (y) self.act('/Inventory/Kitting/Close/' + self.rec.id, { note: null }, 'ปิด ' + h.code + ' แล้ว').catch(function () { }); });
            },
            cancelDoc: function () {
                var self = this, h = self.rec.head;
                oms.ask({ title: 'ยกเลิกใบงาน ' + h.code + '?', message: h.status === 'Draft' ? 'ใบงานยังไม่ได้จองชิ้นส่วน' : 'ชิ้นส่วนที่จองไว้จะคืนเป็นของว่างทั้งหมด', ok: 'ยกเลิกใบงาน', cancel: 'ไม่ยกเลิก', danger: true, input: { label: 'เหตุผลที่ยกเลิก', min: 3 } })
                    .then(function (why) { if (!why) return; self.act('/Inventory/Kitting/Cancel/' + self.rec.id, { note: why }, 'ยกเลิก ' + h.code + ' แล้ว').catch(function () { }); });
            },
        });
    };
})();
