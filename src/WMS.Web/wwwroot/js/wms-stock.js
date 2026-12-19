// Stock screens. Counts is real (InventoryCountsController, P.realPage from wms-site.js); balance, adjust, putaway are still
// mockups on InventoryStockMockController sample data.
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

    // ---------------- Adjust ----------------
    var REASONS = [['Damaged', 'เสียหาย'], ['Expired', 'หมดอายุ'], ['Lost', 'สูญหาย / หาไม่เจอ'], ['Found', 'พบของเกิน'], ['ReturnToSupplier', 'คืนผู้ขาย'], ['Sample', 'เบิกเป็นตัวอย่าง'], ['Other', 'อื่น ๆ (ระบุ)']];
    var ADJST = { Draft: ['ร่าง', 'mute'], Pending: ['รออนุมัติ', 'warn'], Approved: ['ปรับแล้ว', 'ok'], Rejected: ['ไม่อนุมัติ', 'error'] };
    window.adjustPage = function (cfg) {
        return page({ fullKey: 'wms.adj.full', dataUrl: '/Inventory/Adjust/Data', getUrl: '/Inventory/Adjust/Get/', stage: 'all' }, {
            cfg: cfg, REASONS: REASONS, pk: { open: false, q: '', rows: [], sel: {} },
            init: function () { var self = this; keys([['N', 'ใบปรับยอดใหม่']]); P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.no } : null; }; self.load(); },
            rsText: function (r) { var x = REASONS.filter(function (o) { return o[0] === r; })[0]; return x ? x[1] : r; },
            aText: function (s) { return (ADJST[s] || [s])[0]; }, aChip: function (s) { return (ADJST[s] || ['', 'mute'])[1]; },
            tabs: function () { return ['ใบปรับยอด', 'รายการ', 'อนุมัติ']; },
            editable: function () { return this.rec && /^(Draft)$/.test(this.rec.head.status) || this.isNew; },
            lineAfter: function (l) { return Number(l.onHand) + Number(l.delta || 0); },
            tot: function (sign) { return (this.rec ? this.rec.lines : []).reduce(function (a, l) { var d = Number(l.delta) || 0; return a + (sign > 0 ? Math.max(0, d) : Math.min(0, d)); }, 0); },
            add: function () { this.startNew({ id: null, head: { no: '', status: 'Draft', reason: 'Damaged', owner: 'SAMPLE', refDoc: '', note: '', photos: 0, by: 'คุณ', needLevel: 'lead' }, lines: [] }); this.goTab(0); },
            openPicker: function () { var self = this; self.pk = { open: true, q: '', rows: [], sel: {} }; self.pkLoad(); },
            pkLoad: function () { var self = this; P.getJson('/Inventory/Adjust/Stock?q=' + encodeURIComponent(self.pk.q)).then(function (j) { self.pk.rows = j; }); },
            pkTake: function () {
                var self = this, take = self.pk.rows.filter(function (r) { return self.pk.sel[r.id]; });
                take.forEach(function (s) { self.rec.lines.push({ id: 'n' + s.id + Date.now(), loc: s.loc, sku: s.sku, name: s.name, uom: s.uom, lot: s.lot, exp: s.exp, lpn: s.lpn, onHand: s.onHand, delta: self.rec.head.reason === 'Found' ? 1 : -1, note: '' }); });
                self.pk.open = false; self.goTab(1);
            },
            act: function (kind) {
                var t = { submit: 'ส่งขออนุมัติแล้ว · หัวหน้าคลังได้รับแจ้ง', approve: 'อนุมัติแล้ว · ปรับยอดสต็อก + บันทึกความเคลื่อนไหว', reject: 'ไม่อนุมัติ · ส่งกลับให้ผู้ขอแก้' }[kind];
                var self = this;
                oms.ask({ title: { submit: 'ส่งขออนุมัติ?', approve: 'อนุมัติและปรับยอด ' + (self.rec.head.no || '') + '?', reject: 'ไม่อนุมัติ?' }[kind], message: kind === 'approve' ? 'สต็อกจะถูกปรับทันทีตามรายการ ย้อนกลับได้ด้วยใบปรับยอดใหม่เท่านั้น' : '', ok: 'ตกลง', cancel: 'ยกเลิก', danger: kind === 'reject', input: kind === 'reject' ? { label: 'เหตุผล', min: 3 } : null })
                    .then(function (y) { if (y) self.mock(t); });
            },
        });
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

    // ---------------- Putaway ----------------
    window.putawayPage = function (cfg) {
        return page({ fullKey: 'wms.pa.full', dataUrl: '/Inventory/Putaway/Data', getUrl: '/Inventory/Putaway/Get/', stage: 'wait' }, {
            cfg: cfg, pick: '', scan: '',
            init: function () { var self = this; keys([['Space', 'เลือกแถว']]); P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.lpn } : null; }; self.load(); },
            afterOpen: function () { this.pick = this.rec ? this.rec.head.to : ''; this.scan = ''; },
            tabs: function () { return ['ของที่ต้องเก็บ', 'ช่องที่แนะนำ']; },
            ageCls: function (m) { return m > 240 ? 'late' : m > 120 ? 'soon' : ''; },
            ruleText: function (r) { return { same: 'รวมกับ SKU เดิม', empty: 'ช่องว่างใกล้สุด' }[r] || r; },
            psText: function (s) { return { Waiting: 'รอเก็บ', Assigned: 'มอบหมายแล้ว', Done: 'เก็บแล้ว' }[s] || s; },
            psChip: function (s) { return { Waiting: 'warn', Assigned: 'info', Done: 'ok' }[s] || 'mute'; },
            confirm: function () { var to = (this.scan || this.pick || '').toUpperCase(); this.mock('ยืนยันเก็บ ' + this.rec.head.lpn + ' เข้า ' + to + (to !== this.rec.head.to ? ' (ไม่ตรงช่องแนะนำ · บันทึกเหตุผล)' : '')); },
        });
    };
})();
