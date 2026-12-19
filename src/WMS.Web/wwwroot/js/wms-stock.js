// Stock screens. Balance, Adjust and Counts are real (P.realPage from wms-site.js); putaway is still a mockup on
// InventoryStockMockController sample data.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var utc = function (d) { return new Date(/Z$|[+-]\d\d:\d\d$/.test(d) ? d : d + 'Z'); };
    var n = function (v) { return v == null || v === '' ? '—' : Number(v).toLocaleString('en-US', { maximumFractionDigits: 2 }); };
    var sg = function (v) { return v == null ? '—' : (v > 0 ? '+' : '') + n(v); };
    var dt = function (d) { if (!d) return '—'; var x = new Date(d); return ('0' + x.getDate()).slice(-2) + '/' + ('0' + (x.getMonth() + 1)).slice(-2) + '/' + String(x.getFullYear()).slice(-2); };
    var dtm = function (d) { if (!d) return '—'; var x = utc(d); return ('0' + x.getDate()).slice(-2) + '/' + ('0' + (x.getMonth() + 1)).slice(-2) + ' ' + x.toLocaleTimeString('th-TH', { hour: '2-digit', minute: '2-digit' }); };
    var ago = function (min) { return min < 60 ? min + ' นาที' : min < 1440 ? Math.floor(min / 60) + ' ชม. ' + (min % 60) + ' น.' : Math.floor(min / 1440) + ' วัน'; };
    var common = {
        n: n, sg: sg, dt: dt, dtm: dtm, ago: ago,
        expCls: function (days) { return days == null ? '' : days <= 15 ? 'bad' : days <= 30 ? 'warn' : ''; },
        expText: function (exp, days) { return exp ? dt(exp) + (days != null && days <= 30 ? ' · เหลือ ' + days + ' วัน' : '') : '—'; },
        stk: function (kind, pct, tone) { return window.QmsStacks ? QmsStacks.svg(kind, Math.max(0, Math.min(100, pct)), tone, 0) : ''; },
        mock: function (msg) { oms.toast('ตัวอย่างหน้าจอ · ' + msg); },
        STOCKST: { Available: ['พร้อมใช้', 'ok'], Hold: ['กัก / บล็อก', 'warn'], Damaged: ['เสียหาย', 'error'], Expired: ['หมดอายุ', 'error'] },
        stText: function (s) { return (this.STOCKST[s] || [s])[0]; }, stChip: function (s) { return (this.STOCKST[s] || ['', 'mute'])[1]; },
    };
    var keys = function (extra) { P.keys = [['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิด']].concat(extra || [])], ['แผง', [['F11', 'เต็มจอ ↔ แผงข้าง'], ['Alt+↑ / Alt+↓', 'ก่อนหน้า / ถัดไป'], ['Ctrl+1..4', 'ไปส่วนที่ 1..4'], ['Esc', 'ปิด']]]]; };
    var page = function (o, ext) {
        var base = P.listPane({ fullKey: o.fullKey, dataUrl: o.dataUrl, getUrl: o.getUrl, histUrl: '', saveUrl: '', histTab: -1 });
        return Object.assign(base, common, {
            stage: o.stage, counts: {}, FILTERS: ['q'],
            params: function () { var p = { tab: this.stage }; if (this.q) p.q = this.q; return p; },
            setTab: function (k) { this.stage = k; this.search(); },
            fromServer: function (j) { return j; }, payload: function () { return this.rec ? this.rec.head : {}; },
            loadHistory: function () { }, afterOpen: function () { }, validate: function () { return true; }, firstBadTab: function () { return 0; },
            sum: function (k) { return this.rows.reduce(function (a, r) { return a + (Number(r[k]) || 0); }, 0); },
        }, ext);
    };

    // ---------------- Balance (real: InventoryBalanceController) ----------------
    var MVT = { Receive: 'รับเข้า', Putaway: 'จัดเก็บ', Pick: 'หยิบ', Adjust: 'ปรับยอด', Transfer: 'ย้าย', Return: 'รับคืน', Cycle: 'ตรวจนับ', KitConsume: 'ใช้ประกอบ', KitProduce: 'ได้ชุด' };
    var SOST = { Allocating: ['จัดสรรบางส่วน', 'warn'], Allocated: ['จัดสรรแล้ว', 'mute'], Picking: ['กำลังหยิบ', 'info'], PartiallyPicked: ['หยิบบางส่วน', 'info'] };
    window.balancePage = function (cfg) {
        return P.realPage({ fullKey: 'wms.bal.full', base: '/Inventory/Balance', getUrl: '/Inventory/Balance/Get?id=', histUrl: '', histTab: -1 }, Object.assign({}, common, {
            cfg: cfg, view: 'sku', owner: '', FILTERS: ['q', 'owner'], busy: false,
            init: function () { var self = this; keys([['V', 'สลับมุมมอง SKU / ตำแหน่ง / ล็อต']]); P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.sku } : null; }; self.load(); },
            params: function () { var p = { tab: this.stage, view: this.view, page: this.page, size: this.size }; if (this.q) p.q = this.q; if (this.owner) p.owner = this.owner; return p; },
            setView: function (v) { if (this.view === v) return; this.rows = []; this.view = v; this.page = 1; this.search(); },
            tabs: function () { return ['ตำแหน่ง / ล็อต', 'จองให้ออเดอร์', 'ความเคลื่อนไหว']; },
            fromServer: function (j) { return j; }, payload: function () { return {}; }, add: function () { },
            pct: function () { var h = this.rec.head; return h.onHand ? Math.round(h.avail / h.onHand * 100) : 0; },
            mvText: function (t) { return MVT[t] || t; },
            soText: function (s) { return (SOST[s] || [s])[0]; }, soChip: function (s) { return (SOST[s] || ['', 'mute'])[1]; },
            refText: function (m) { return m.ref || m.refType || '—'; },
            newCount: function () {
                var self = this, h = self.rec.head;
                oms.ask({ title: 'สร้างรอบนับ ' + h.sku + '?', message: 'วางแผนรอบนับแบบตาม SKU (นับไม่เห็นยอด) แล้วเปิดหน้าตรวจนับให้กดเริ่มนับ', ok: 'สร้างรอบนับ', cancel: 'ยกเลิก' }).then(function (y) {
                    if (!y) return;
                    self.busy = true;
                    P.postJson('/Inventory/Counts/Save', { id: null, head: { type: 'sku', scope: h.sku, blind: true, recountPct: 2, recountMinQty: 1 } })
                        .then(function () { location.href = '/Inventory/Counts'; }).catch(function (e) { oms.toast(e.message); }).finally(function () { self.busy = false; });
                });
            },
            listKey2: function (e) { if (!this.open && (e.key === 'v' || e.key === 'V') && !/INPUT|SELECT|TEXTAREA/.test(e.target.tagName)) { e.preventDefault(); this.setView({ sku: 'loc', loc: 'lot', lot: 'sku' }[this.view]); return; } this.listKey(e); },
        }));
    };

    // ---------------- Adjust (real: InventoryAdjustController) ----------------
    var REASONS = [['Damaged', 'เสียหาย'], ['Expired', 'หมดอายุ'], ['Lost', 'สูญหาย / หาไม่เจอ'], ['Found', 'พบของเกิน'], ['ReturnedToSupplier', 'คืนผู้ขาย'], ['Sample', 'เบิกเป็นตัวอย่าง'], ['Other', 'อื่น ๆ (ระบุในหมายเหตุ)']];
    var MINUSONLY = { Damaged: 1, Expired: 1, Lost: 1, ReturnedToSupplier: 1, Sample: 1 };
    var ADJST = { Draft: ['ร่าง', 'mute'], Pending: ['รออนุมัติ', 'warn'], Applied: ['ปรับแล้ว', 'ok'], Rejected: ['ไม่อนุมัติ', 'error'], Cancelled: ['ยกเลิก', 'mute'] };
    var num = function (v) { if (v === '' || v == null) return null; var x = Number(String(v).replace(/,/g, '')); return isNaN(x) ? null : x; };
    window.adjustPage = function (cfg) {
        var adj = {
            post: function (url, body, okMsg) {
                var self = this; self.busy = true;
                return P.postJson(url, body || {}).then(function (j) { if (okMsg) oms.toast(typeof okMsg === 'function' ? okMsg(j) : okMsg); return j; })
                    .catch(function (e) { oms.toast(e.message); throw e; }).finally(function () { self.busy = false; });
            },
            refresh: function (id) { var self = this; self.orig = JSON.stringify(self.payload()); self.load(id); if (self.open && id) self.fetchRec(id); },
        };
        return P.realPage({ fullKey: 'wms.adj.full', base: '/Inventory/Adjust', getUrl: '/Inventory/Adjust/Get/', histUrl: '', histTab: -1 }, Object.assign(adj, common, {
            cfg: cfg, REASONS: REASONS, busy: false, pick: { open: false, q: '', rows: [], idx: 0, busy: false },
            ent: { line: {} },
            init: function () { var self = this; keys([['N', 'ใบปรับยอดใหม่'], ['F2', 'เลือกสต็อก (ในแถวเพิ่ม)']]); P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.no || 'ใหม่ ยังไม่บันทึก' } : null; }; self.load(); },
            rsText: function (r) { var x = REASONS.filter(function (o) { return o[0] === r; })[0]; return x ? x[1].split(' (')[0] : r; },
            aText: function (s) { return (ADJST[s] || [s])[0]; }, aChip: function (s) { return (ADJST[s] || ['', 'mute'])[1]; },
            ownerText: function (id) { var o = (cfg.owners || []).filter(function (x) { return x.id === id; })[0]; return o ? o.code + ' · ' + o.name : ''; },
            tabs: function () { return ['ใบปรับยอด', 'รายการ', 'อนุมัติ']; },
            st: function () { return this.rec ? this.rec.head.status : ''; },
            editable: function () { return !!this.rec && (this.isNew || this.st() === 'Draft' || this.st() === 'Rejected'); },
            entNew: function () { return { loc: '', stockId: null, sku: '', name: '', uom: '', lot: '', exp: null, lpn: '', onHand: 0, alloc: 0, cost: 0, delta: '', notes: '', openDoc: null }; },
            fromServer: function (j) {
                j.head.ownerId = j.head.ownerId || ''; j.head.refDoc = j.head.refDoc || ''; j.head.notes = j.head.notes || '';
                j.lines = (j.lines || []).map(function (l) { return { loc: l.loc, stockId: l.stockId, sku: l.sku, name: l.name, uom: l.uom, lot: l.lot || '', exp: l.exp, lpn: l.lpn || '', onHand: l.onHand, alloc: l.alloc, cost: l.cost, systemQty: l.systemQty, delta: l.delta, notes: l.notes || '' }; });
                return j;
            },
            payload: function () {
                if (!this.rec) return {};
                var h = this.rec.head;
                return { id: this.rec.id || null, reason: h.reason, ownerId: h.ownerId || null, refDoc: h.refDoc || null, notes: h.notes || null,
                    lines: this.rec.lines.map(function (l) { return { stockId: l.stockId, delta: num(l.delta), notes: l.notes || null }; }) };
            },
            lineAfter: function (l) { return Number(l.onHand) + (num(l.delta) || 0); },
            // a line is wrong when the amount is empty / 0, the sign does not fit the reason, or the stock would go below 0
            lineBad: function (l) {
                var d = num(l.delta), r = this.rec.head.reason;
                if (!l.stockId || d == null || d === 0) return true;
                if (r === 'Found' && d < 0) return true;
                if (MINUSONLY[r] && d > 0) return true;
                return Number(l.onHand) + d < 0;
            },
            badWhy: function (l) {
                var d = num(l.delta), r = this.rec.head.reason;
                if (d == null || d === 0) return 'ใส่จำนวนปรับ เช่น -3 หรือ +2';
                if (r === 'Found' && d < 0) return 'พบของเกิน ใช้ได้กับการเพิ่ม (+)';
                if (MINUSONLY[r] && d > 0) return 'เหตุผลนี้ใช้กับการลด (−) · ของเกินให้ใช้ พบของเกิน';
                if (Number(l.onHand) + d < 0) return 'ลดเกินคงเหลือ';
                return '';
            },
            tot: function (sign) { return (this.rec ? this.rec.lines : []).reduce(function (a, l) { var d = num(l.delta) || 0; return a + (sign > 0 ? Math.max(0, d) : Math.min(0, d)); }, 0); },
            value: function () {
                if (!this.rec) return 0;
                if (!this.editable()) return this.rec.sum.value;
                return this.rec.lines.reduce(function (a, l) { return a + Math.abs(num(l.delta) || 0) * (Number(l.cost) || 0); }, 0);
            },
            noCost: function () { return this.rec.lines.some(function (l) { return !(Number(l.cost) > 0); }); },
            level: function () { return this.editable() ? (this.value() > cfg.limit || this.noCost() ? 'manager' : 'lead') : this.rec.head.needLevel; },
            levelText: function (lv) {
                if (lv !== 'manager') return 'หัวหน้าคลังอนุมัติได้ (ไม่เกิน ' + n(cfg.limit) + ' บาท)';
                return this.noCost() && this.value() <= cfg.limit ? 'ผู้จัดการคลังอนุมัติ (บางรายการไม่มีราคาทุน มูลค่าไม่ครบ)' : 'ผู้จัดการคลังอนุมัติ (เกิน ' + n(cfg.limit) + ' บาท)';
            },
            validate: function () {
                var h = this.rec.head, e = {}, self = this;
                if (!h.ownerId) e.owner = 1;
                if (h.reason === 'Other' && !String(h.notes || '').trim()) e.notes = 1;
                this.rec.lines.forEach(function (l, k) { if (self.lineBad(l)) e['d' + k] = 1; });
                this.errs = e; return !Object.keys(e).length;
            },
            firstBadTab: function () { return this.errs.owner || this.errs.notes ? 0 : 1; },
            add: function () {
                var o = (cfg.owners || []).length === 1 ? cfg.owners[0].id : '';
                this.startNew({ id: null, mine: true, canDecide: false, head: { no: '', status: 'Draft', reason: 'Damaged', ownerId: o, refDoc: '', notes: '', files: 0, by: '', needLevel: null }, sum: { plus: 0, minus: 0, value: 0 }, lines: [] });
                this.goTab(0);
            },
            setOwner: function (v) {
                var self = this, h = self.rec.head;
                if (v === h.ownerId) return;
                if (!self.rec.lines.length) { h.ownerId = v; return; }
                var old = h.ownerId; h.ownerId = v;
                oms.ask({ title: 'เปลี่ยน Storer?', message: 'รายการเดิม ' + self.rec.lines.length + ' บรรทัดเป็นสต็อกของ Storer เดิม จะถูกลบออกจากใบ', ok: 'เปลี่ยน + ลบรายการ', cancel: 'ไม่เปลี่ยน', danger: true })
                    .then(function (y) { if (y) { self.rec.lines.splice(0); self.entReset(); } else h.ownerId = old; });
            },
            // resolves with the saved doc, or null when the form is invalid / the server refused (message in the bar)
            save: function () {
                var self = this;
                if (self.saving || !self.rec || !self.editable()) return Promise.resolve(null);
                if (!self.validate()) { self.err = 'กรอกช่องที่มีกรอบแดงให้ครบ'; self.goTab(self.firstBadTab()); self.errStart(); return Promise.resolve(null); }
                self.saving = true; self.err = '';
                return P.postJson('/Inventory/Adjust/Save', self.payload()).then(function (j) {
                    oms.toast('บันทึก ' + j.no + ' แล้ว · ' + j.lines + ' รายการ'); self.refresh(j.id); return j;
                }).catch(function (e) { self.err = e.message; return null; }).finally(function () { self.saving = false; });
            },
            submit: function () {
                var self = this;
                if (!self.rec.lines.length) { self.err = 'ยังไม่มีรายการ · กด F2 ที่แถวบนสุดเพื่อเลือกสต็อก'; self.goTab(1); return; }
                var send = function (id) {
                    var lv = self.level(), v = self.value();
                    oms.ask({ title: 'ส่งขออนุมัติ ' + (self.rec.head.no || '') + '?', message: self.rec.lines.length + ' รายการ · มูลค่า ' + n(v) + ' บาท · ' + self.levelText(lv) + ' · ผู้อนุมัติต้องไม่ใช่คุณ', ok: 'ส่งขออนุมัติ', cancel: 'ยกเลิก' })
                        .then(function (y) { if (y) self.post('/Inventory/Adjust/Submit/' + id, {}, 'ส่งขออนุมัติแล้ว').then(function () { self.refresh(id); self.goTab(2); }).catch(function () { }); });
                };
                if (self.isNew || self.dirty()) self.save().then(function (j) { if (j) send(j.id); });
                else send(self.rec.id);
            },
            approve: function () {
                var self = this, id = self.rec.id, h = self.rec.head;
                oms.ask({ title: 'อนุมัติและปรับยอด ' + h.no + '?', message: 'สต็อกจะถูกปรับทันที ' + self.rec.lines.length + ' รายการ (เพิ่ม ' + sg(self.rec.sum.plus) + ' · ลด ' + n(self.rec.sum.minus) + ') และบันทึกในความเคลื่อนไหว · ย้อนกลับได้ด้วยใบปรับยอดใหม่เท่านั้น', ok: 'อนุมัติ + ปรับยอด', cancel: 'ยกเลิก' })
                    .then(function (y) { if (y) self.post('/Inventory/Adjust/Approve/' + id, {}, 'อนุมัติแล้ว · ปรับสต็อกเรียบร้อย').then(function () { self.refresh(id); }).catch(function () { }); });
            },
            reject: function () {
                var self = this, id = self.rec.id;
                oms.ask({ title: 'ไม่อนุมัติ ' + self.rec.head.no + '?', message: 'ส่งกลับให้ผู้ขอแก้แล้วส่งใหม่', ok: 'ไม่อนุมัติ', cancel: 'ยกเลิก', danger: true, input: { label: 'เหตุผล', min: 3 } })
                    .then(function (y) { if (y) self.post('/Inventory/Adjust/Reject/' + id, { reason: y }, 'ไม่อนุมัติ · ส่งกลับผู้ขอแล้ว').then(function () { self.refresh(id); }).catch(function () { }); });
            },
            cancelDoc: function () {
                var self = this, id = self.rec.id;
                oms.ask({ title: 'ยกเลิกใบ ' + self.rec.head.no + '?', message: 'สต็อกจะไม่ถูกปรับ', ok: 'ยกเลิกใบ', cancel: 'ไม่ยกเลิก', danger: true })
                    .then(function (y) { if (y) self.post('/Inventory/Adjust/Cancel/' + id, {}, 'ยกเลิกใบแล้ว').then(function () { self.refresh(id); }).catch(function () { }); });
            },
            attach: function (ev) {
                var self = this, f = ev.target.files && ev.target.files[0]; ev.target.value = '';
                if (!f || !self.rec.id) return;
                var fd = new FormData(); fd.append('file', f); fd.append('entityType', 'AdjustDoc'); fd.append('entityId', self.rec.id); fd.append('category', 'Photo');
                self.busy = true;
                fetch('/Documents/Upload', { method: 'POST', body: fd, headers: { RequestVerificationToken: P.csrf() } })
                    .then(function (r) { return r.json().then(function (j) { if (!r.ok || j.error) throw new Error(j.error || 'แนบไฟล์ไม่สำเร็จ'); return j; }); })
                    .then(function () { self.rec.head.files++; oms.toast('แนบ ' + f.name + ' แล้ว'); }).catch(function (e) { oms.toast(e.message); }).finally(function () { self.busy = false; });
            },
            // ---- F2 picker: stock of this Storer in this warehouse ----
            openPick: function () {
                var self = this;
                if (!self.rec.head.ownerId) { self.errs = { owner: 1 }; self.err = 'เลือก Storer ก่อน'; self.goTab(0); return; }
                self.pick = { open: true, q: self.ent.line.loc || '', rows: [], idx: 0, busy: false };
                self.runPick();
                self.$nextTick(function () { var f = document.getElementById('pickQ'); if (f) f.focus(); });
            },
            runPick: function () {
                var self = this, k = self.pick;
                k.busy = true; k.lastQ = k.q;
                P.getJson('/Inventory/Adjust/Stock?owner=' + self.rec.head.ownerId + '&q=' + encodeURIComponent(k.q || '') + (self.rec.id ? '&doc=' + self.rec.id : ''))
                    .then(function (r) { k.rows = r || []; k.idx = 0; }).catch(function (e) { oms.toast(e.message); }).finally(function () { k.busy = false; });
            },
            pickKey: function (ev) {
                var k = this.pick;
                if (ev.key === 'ArrowDown') { ev.preventDefault(); k.idx = Math.min(k.rows.length - 1, k.idx + 1); }
                else if (ev.key === 'ArrowUp') { ev.preventDefault(); k.idx = Math.max(0, k.idx - 1); }
                else if (ev.key === 'Enter') { ev.preventDefault(); if (ev.target.id === 'pickQ' && k.lastQ !== k.q) this.runPick(); else if (k.rows[k.idx]) this.choose(k.rows[k.idx]); }
                else if (ev.key === 'Escape') { ev.preventDefault(); ev.stopPropagation(); k.open = false; }
            },
            choose: function (x) {
                var self = this;
                if (self.rec.lines.some(function (l) { return l.stockId === x.id; })) { oms.toast('รายการนี้อยู่ในใบแล้ว · แก้จำนวนที่บรรทัดเดิม'); return; }
                if (x.openDoc) oms.toast('สต็อกนี้อยู่ในใบ ' + x.openDoc + ' ที่ยังไม่ปิดด้วย · ตรวจว่าไม่ปรับซ้ำ');
                Object.assign(self.ent.line, { loc: x.loc, stockId: x.id, sku: x.sku, name: x.name, uom: x.uom, lot: x.lot || '', exp: x.exp, lpn: x.lpn || '', onHand: x.onHand, alloc: x.alloc, cost: x.cost, openDoc: x.openDoc, delta: '' });
                self.pick.open = false;
                self.$nextTick(function () { var f = document.querySelector('[data-ent="line"] [data-f="delta"]'); if (f) f.focus(); });
            },
            addLine: function () {
                var e = this.ent.line;
                if (!e.stockId) { this.openPick(); return; }
                if (this.lineBad(e)) { var q = document.querySelector('[data-ent="line"] [data-f="delta"]'); if (q) q.focus(); oms.toast(this.badWhy(e)); return; }
                this.gridAdd('line', this.rec.lines, ['delta']);
            },
        }));
    };

    // ---------------- Counts (real: InventoryCountsController) ----------------
    var CCST = { Planned: ['วางแผน', 'mute'], Counting: ['กำลังนับ', 'info'], Review: ['รอตรวจผลต่าง', 'warn'], Applied: ['ปรับยอดแล้ว', 'ok'], Cancelled: ['ยกเลิก', 'mute'] };
    var CCTYPE = [['loc', 'ตามตำแหน่ง (โซน / ทางเดิน / ชั้น)'], ['sku', 'ตาม SKU'], ['abc', 'ตามกลุ่ม ABC'], ['random', 'สุ่มตำแหน่ง']];
    var SCOPEHINT = { loc: 'รหัสโซน หรือขึ้นต้นรหัสตำแหน่ง คั่นด้วย , เช่น A, 01-02', sku: 'รหัส SKU คั่นด้วย , เช่น SMP-005, SMP-009', abc: 'กลุ่ม A / B / C เช่น A', random: 'จำนวนตำแหน่งที่สุ่ม (1-500)' };
    window.countPage = function (cfg) {
        var cnt = {
            post: function (url, body, okMsg) {
                var self = this; self.busy = true; self.err = '';
                return P.postJson(url, body || {}).then(function (j) { if (okMsg) oms.toast(typeof okMsg === 'function' ? okMsg(j) : okMsg); return j; })
                    .catch(function (e) { self.err = e.message; oms.toast(e.message); throw e; }).finally(function () { self.busy = false; });
            },
            refresh: function (id) { var self = this; self.orig = JSON.stringify(self.payload()); self.load(id); if (self.open && id) self.fetchRec(id); },
        };
        return P.realPage({ fullKey: 'wms.cc.full', base: '/Inventory/Counts', getUrl: '/Inventory/Counts/Get/', histUrl: '', histTab: -1 }, Object.assign(cnt, common, {
            cfg: cfg, CCTYPE: CCTYPE, SCOPEHINT: SCOPEHINT, showSys: false, busy: false, ed: {},
            init: function () { var self = this; keys([['N', 'รอบนับใหม่']]); P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.no || 'ใหม่ ยังไม่บันทึก' } : null; }; self.load(); },
            cText: function (s) { return (CCST[s] || [s])[0]; }, cChip: function (s) { return (CCST[s] || ['', 'mute'])[1]; },
            tText: function (t) { var x = CCTYPE.filter(function (o) { return o[0] === t; })[0]; return x ? x[1].split(' (')[0] : t; },
            scopeText: function (h) { return h.type === 'random' ? 'สุ่ม ' + (h.scope || 20) + ' ตำแหน่ง' : (h.scope || (h.no ? 'ทั้งคลัง' : '')); },
            tabs: function () { return ['แผนการนับ', 'รายการนับ', 'ผลต่าง + อนุมัติ']; },
            pct: function (r) { return r.total ? Math.round(r.counted / r.total * 100) : 0; },
            st: function () { return this.rec ? this.rec.head.status : ''; },
            hideSys: function () { return this.rec.head.blind && this.st() === 'Counting' && !this.showSys; },
            vlines: function () { return this.rec.lines.filter(function (l) { return l.diff != null && l.diff !== 0; }); },
            // which count a line takes now: round 1 = first count on every line; round 2+ = second count on lines sent back
            canKey: function (l) { var h = this.rec.head; return this.st() === 'Counting' && (h.round < 2 || l.needsRecount); },
            mine: function (l) { return this.rec.head.round >= 2 && l.by1Id === this.rec.me; },
            keyVal: function (l) { return this.ed[l.id] !== undefined ? this.ed[l.id] : (this.rec.head.round >= 2 ? l.c2 : l.c1); },
            setVal: function (l, v) { var x = String(v).trim(); this.ed[l.id] = x; },
            bad: function (l) { var v = this.ed[l.id]; return v !== undefined && v !== '' && (isNaN(+v) || +v < 0); },
            edits: function () {
                var self = this;
                return self.rec ? Object.keys(self.ed).filter(function (k) { return self.ed[k] !== ''; }).map(function (k) { return { id: k, qty: +self.ed[k] }; }) : [];
            },
            fromServer: function (j) { j.head.due = j.head.due ? String(j.head.due).slice(0, 10) : ''; this.ed = {}; this.showSys = false; return j; },
            payload: function () {
                if (!this.rec) return {};
                var h = this.rec.head;
                return { id: this.rec.id || null, head: { type: h.type, scope: h.scope, blind: !!h.blind, recountPct: Number(h.recountPct) || 0, recountMinQty: Number(h.recountMinQty) || 0, due: h.due || null, notes: h.notes || null }, edits: this.edits() };
            },
            validate: function () {
                var h = this.rec.head, e = {}, self = this;
                if (h.type !== 'random' && !String(h.scope || '').trim()) e.scope = 1;
                if (!(Number(h.recountPct) >= 0 && Number(h.recountPct) <= 50)) e.pct = 1;
                if (!(Number(h.recountMinQty) >= 0)) e.minq = 1;
                this.rec.lines.forEach(function (l) { if (self.bad(l)) e['q' + l.id] = 1; });
                this.errs = e; return !Object.keys(e).length;
            },
            firstBadTab: function () { return this.errs.scope || this.errs.pct || this.errs.minq ? 0 : 1; },
            add: function () {
                var d = new Date(); d.setDate(d.getDate() + 1);
                this.startNew({ id: null, me: null, head: { no: '', status: 'Planned', type: 'loc', scope: '', blind: true, recountPct: 2, recountMinQty: 1, due: d.toISOString().slice(0, 10), round: 1, notes: '', by: '' },
                    sum: { total: 0, counted: 0, recount: 0, variance: 0, net: 0, value: 0 }, lines: [] });
                this.ed = {}; this.goTab(0);
            },
            // Ctrl+S: plan fields while Planned (or due / tolerance later); counts while counting
            save: function () {
                var self = this;
                if (self.saving || !self.rec) return Promise.resolve();
                if (!self.validate()) { self.err = 'กรอกช่องที่มีกรอบแดงให้ครบ'; self.goTab(self.firstBadTab()); self.errStart(); return Promise.reject(new Error('invalid')); }
                self.saving = true; self.err = '';
                var p = self.payload(), id = self.rec.id;
                var job = self.st() === 'Counting'
                    ? (p.edits.length ? P.postJson('/Inventory/Counts/Count/' + id, { lines: p.edits }) : Promise.resolve({ id: id }))
                    : P.postJson('/Inventory/Counts/Save', { id: p.id, head: p.head });
                return job.then(function (j) {
                    oms.toast(self.st() === 'Counting' ? 'บันทึกยอดนับ ' + (j.saved || 0) + ' รายการ' : 'บันทึก ' + (self.rec.head.no || 'รอบนับใหม่') + ' แล้ว');
                    self.refresh(j.id); return j;
                }).catch(function (e) { self.err = e.message; throw e; }).finally(function () { self.saving = false; });
            },
            start: function () {
                var self = this, go = function (id) { return self.post('/Inventory/Counts/Start/' + id, {}, function (j) { return 'เริ่มนับแล้ว · ' + j.lines + ' รายการ ส่งงานไปแอปสแกน'; }).then(function () { self.refresh(id); self.goTab(1); }); };
                if (self.isNew || self.dirty()) self.save().then(function (j) { go(j.id); }).catch(function () { });
                else go(self.rec.id).catch(function () { });
            },
            submit: function () {
                var self = this, id = self.rec.id, no = self.rec.head.no;
                var send = function () {
                    oms.ask({ title: 'ส่งตรวจ ' + no + '?', message: 'รายการที่ต่างจากระบบเกินเกณฑ์จะถูกส่งกลับให้พนักงานคนอื่นนับซ้ำ', ok: 'ส่งตรวจ', cancel: 'ยกเลิก' }).then(function (y) {
                        if (y) self.post('/Inventory/Counts/Submit/' + id, {}, function (j) { return j.recount ? 'ต่างเกินเกณฑ์ ' + j.recount + ' รายการ · ส่งนับซ้ำแล้ว' : 'ส่งตรวจผลต่างแล้ว'; }).then(function (j) { self.refresh(id); self.goTab(j.recount ? 1 : 2); }).catch(function () { });
                    });
                };
                if (self.edits().length) self.save().then(send).catch(function () { }); else send();
            },
            recount: function () {
                var self = this, id = self.rec.id;
                oms.ask({ title: 'นับซ้ำรายการที่ต่าง?', message: self.vlines().length + ' รายการ กลับไปนับใหม่โดยพนักงานคนอื่น', ok: 'สั่งนับซ้ำ', cancel: 'ยกเลิก' })
                    .then(function (y) { if (y) self.post('/Inventory/Counts/Recount/' + id, {}, function (j) { return 'สั่งนับซ้ำ ' + j.recount + ' รายการ'; }).then(function () { self.refresh(id); self.goTab(1); }).catch(function () { }); });
            },
            approve: function () {
                var self = this, id = self.rec.id, s = self.rec.sum;
                oms.ask({ title: 'อนุมัติผลต่าง ' + self.rec.head.no + '?', message: 'ปรับสต็อก ' + s.variance + ' รายการ (สุทธิ ' + sg(s.net) + ' · มูลค่า ' + sg(s.value) + ' บาท) ทันที และบันทึกความเคลื่อนไหวแบบตรวจนับ', ok: 'อนุมัติ + ปรับยอด', cancel: 'ยกเลิก' })
                    .then(function (y) { if (y) self.post('/Inventory/Counts/Approve/' + id, {}, 'อนุมัติแล้ว · ปรับสต็อกเรียบร้อย').then(function () { self.refresh(id); }).catch(function () { }); });
            },
            cancelRound: function () {
                var self = this, id = self.rec.id;
                oms.ask({ title: 'ยกเลิกรอบนับ ' + self.rec.head.no + '?', message: 'ยอดที่นับไว้จะไม่ถูกนำไปปรับสต็อก', ok: 'ยกเลิกรอบ', cancel: 'ไม่ยกเลิก', danger: true, input: { label: 'เหตุผล', min: 3 } })
                    .then(function (y) { if (y) self.post('/Inventory/Counts/Cancel/' + id, { reason: y }, 'ยกเลิกรอบนับแล้ว').then(function () { self.refresh(id); }).catch(function () { }); });
            },
            cellKey: function (ev, l) {
                if (ev.key !== 'Enter' && ev.key !== 'ArrowDown' && ev.key !== 'ArrowUp') return;
                ev.preventDefault();
                var ins = Array.prototype.slice.call(this.$refs.body.querySelectorAll('input[data-cnt]:not([disabled])')), i = ins.indexOf(ev.target);
                var nx = ins[i + (ev.key === 'ArrowUp' ? -1 : 1)]; if (nx) { nx.focus(); nx.select(); }
            },
        }));
    };

    // ---------------- Putaway (real: InventoryPutawayController) ----------------
    var PST = { Waiting: ['รอเก็บ', 'warn'], Done: ['เก็บแล้ว', 'ok'] };
    var RULE = { same: 'รวมกับ SKU เดิม', empty: 'ช่องว่าง', mixed: 'ช่องรวมสินค้า', none: 'ไม่มีช่องว่างที่รับได้', mix: 'LPN หลาย SKU · ดูในแผง', ok: 'ตามช่องแนะนำ', over: 'ไม่ตรงช่องแนะนำ' };
    window.putawayPage = function (cfg) {
        return P.realPage({ fullKey: 'wms.pa.full', base: '/Inventory/Putaway', getUrl: '/Inventory/Putaway/Get/', histUrl: '', histTab: -1 }, Object.assign({}, common, {
            cfg: cfg, stage: 'wait', pick: '', scan: '', qty: '', busy: false,
            init: function () {
                var self = this; keys([['Space', 'เลือกแถว'], ['Ctrl+Enter', 'ยืนยันเก็บเข้าช่อง']]);
                P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.lpn || self.rec.head.sku } : null; }; self.load();
            },
            tabs: function () { return this.done() ? ['ของที่เก็บแล้ว'] : ['ของที่ต้องเก็บ', 'ช่องที่จะเก็บ']; },
            fromServer: function (j) { return j; }, payload: function () { return {}; }, add: function () { },
            afterOpen: function () { this.entReset(); if (this.done()) this.tab = 0; this.pick = this.rec && this.rec.head.to || ''; this.scan = ''; this.qty = this.rec && this.rec.head.loose ? this.rec.head.qty : ''; },
            done: function () { return this.rec && this.rec.head.status === 'Done'; },
            psText: function (s) { return (PST[s] || [s])[0]; }, psChip: function (s) { return (PST[s] || ['', 'mute'])[1]; },
            ruleText: function (r) { return RULE[r] || r || '—'; },
            ago: function (m) { if (m == null) return '—'; if (m < 60) return m + ' นาที'; var h = Math.floor(m / 60); return h < 24 ? h + ' ชม. ' + (m % 60) + ' น.' : Math.floor(h / 24) + ' วัน ' + (h % 24) + ' ชม.'; },
            ageStyle: function (m, late) { late = late || 240; return m > late ? { color: 'var(--error)', fontWeight: 600 } : m > late / 2 ? { color: 'var(--warn, #b45309)' } : {}; },
            tm: function (d) { if (!d) return '—'; var x = new Date(d); return ('0' + x.getHours()).slice(-2) + ':' + ('0' + x.getMinutes()).slice(-2); },
            target: function () { return String(this.scan || this.pick || '').trim().toUpperCase(); },
            off: function () { var t = this.target(), s = this.rec && this.rec.head.to; return !!(t && s && t !== s); },
            choose: function (loc) { if (this.done()) return; this.pick = loc; this.scan = ''; },
            confirm: function () {
                var self = this, h = self.rec && self.rec.head, to = self.target();
                if (!h || self.done() || self.busy) return;
                if (!to) { oms.toast('เลือกหรือสแกนช่องที่จะเก็บ'); if (self.$refs.scan) self.$refs.scan.focus(); return; }
                var q = h.loose ? Number(String(self.qty).replace(/,/g, '')) : null;
                if (h.loose && (!(q > 0) || q > h.max)) { oms.toast('จำนวนต้องมากกว่า 0 และไม่เกิน ' + n(h.max) + ' ' + h.uom); if (self.$refs.qty) { self.$refs.qty.focus(); self.$refs.qty.select(); } return; }
                var send = function (reason) {
                    self.busy = true;
                    P.postJson('/Inventory/Putaway/Do', { id: self.rec.id, to: to, qty: q, reason: reason || null })
                        .then(function (j) { oms.toast('เก็บ ' + (h.lpn || (h.kits ? 'ชุด ' + h.sku + ' x ' + n(h.kits) : h.sku)) + ' เข้า ' + j.to + ' แล้ว'); self.afterDone(); })
                        .catch(function (e) { oms.toast(e.message); }).finally(function () { self.busy = false; });
                };
                if (!self.off()) { send(); return; }
                if (h.reason === false) { oms.ask({ title: 'เก็บเข้า ' + to + ' ไม่ตรงช่องแนะนำ?', message: 'ระบบแนะนำ ' + h.to, ok: 'ยืนยันเก็บ', cancel: 'กลับไปเลือก' }).then(function (y) { if (y) send(); }); return; }
                oms.ask({ title: 'เก็บเข้า ' + to + ' ไม่ตรงช่องแนะนำ?', message: 'ระบบแนะนำ ' + h.to + ' · เหตุผลจะบันทึกไว้ในความเคลื่อนไหว', ok: 'ยืนยันเก็บ', cancel: 'กลับไปเลือก', input: { label: 'เหตุผล', min: 3, placeholder: 'เช่น ช่องแนะนำมีของขวาง / ของไม่พอดีช่อง' } })
                    .then(function (y) { if (y) send(y); });
            },
            // after a putaway: the row leaves the queue -> open the next waiting row if any, else close
            afterDone: function () {
                var self = this, i = self.selIdx;
                self.load().then(function () {
                    if (self.rows.length && self.stage !== 'done' && self.stage !== 'over') self.openRow(Math.min(i, self.rows.length - 1)); else self.close();
                });
            },
            bulk: function () {
                var self = this, ids = self.sel.slice();
                oms.ask({ title: 'เก็บ ' + ids.length + ' รายการตามช่องแนะนำ?', message: 'แต่ละรายการไปช่องที่ดีที่สุด ณ ตอนนั้น (รายการที่ไม่มีช่องว่างจะข้ามไว้)', ok: 'ยืนยันเก็บ', cancel: 'ยกเลิก' }).then(function (y) {
                    if (!y) return;
                    self.busy = true;
                    P.postJson('/Inventory/Putaway/Bulk', { ids: ids }).then(function (j) {
                        oms.toast('เก็บแล้ว ' + j.done + ' รายการ' + (j.skipped.length ? ' · ข้าม ' + j.skipped.length + ': ' + j.skipped.slice(0, 3).join(', ') : ''));
                        self.clearSel(); self.load();
                    }).catch(function (e) { oms.toast(e.message); }).finally(function () { self.busy = false; });
                });
            },
            paKey: function (e) {
                if (this.open && e.key === 'Enter' && (e.ctrlKey || e.metaKey)) { e.preventDefault(); this.confirm(); return; }
                this.listKey(e);
            },
        }));
    };
})();
