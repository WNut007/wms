// MOCKUP (waiting for OK): stock screens - balance, adjust, counts, putaway. Data: InventoryStockMockController (sample only).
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
        STOCKST: { Available: ['พร้อมใช้', 'ok'], Hold: ['กัก (QC)', 'warn'], Damaged: ['เสียหาย', 'error'] },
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

    // ---------------- Balance ----------------
    window.balancePage = function (cfg) {
        return page({ fullKey: 'wms.bal.full', dataUrl: '/Inventory/Balance/Data', getUrl: '/Inventory/Balance/Get?id=', stage: 'all' }, {
            cfg: cfg, view: 'sku', owner: '',
            init: function () { var self = this; keys([['V', 'สลับมุมมอง SKU / ตำแหน่ง / ล็อต']]); P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.sku } : null; }; self.load(); },
            params: function () { var p = { tab: this.stage, view: this.view }; if (this.q) p.q = this.q; if (this.owner) p.owner = this.owner; return p; },
            setView: function (v) { this.rows = []; this.view = v; this.search(); },
            tabs: function () { return ['ตำแหน่ง / ล็อต', 'จองให้ออเดอร์', 'ความเคลื่อนไหว']; },
            pct: function () { var h = this.rec.head; return h.onHand ? Math.round(h.avail / h.onHand * 100) : 0; },
        });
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

    // ---------------- Counts ----------------
    var CCST = { Planned: ['วางแผน', 'mute'], Counting: ['กำลังนับ', 'info'], Review: ['รอตรวจผลต่าง', 'warn'], Closed: ['ปิดแล้ว', 'ok'], Cancelled: ['ยกเลิก', 'mute'] };
    var CCTYPE = [['loc', 'ตามตำแหน่ง (โซน / ทางเดิน / ชั้น)'], ['sku', 'ตาม SKU'], ['abc', 'ตามกลุ่ม ABC (รอบอัตโนมัติ)'], ['random', 'สุ่มตำแหน่ง'], ['empty', 'ตรวจช่องว่าง']];
    window.countPage = function (cfg) {
        return page({ fullKey: 'wms.cc.full', dataUrl: '/Inventory/Counts/Data', getUrl: '/Inventory/Counts/Get/', stage: 'all' }, {
            cfg: cfg, CCTYPE: CCTYPE, showSys: false,
            init: function () { var self = this; keys([['N', 'รอบนับใหม่']]); P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.no } : null; }; self.load(); },
            cText: function (s) { return (CCST[s] || [s])[0]; }, cChip: function (s) { return (CCST[s] || ['', 'mute'])[1]; },
            tText: function (t) { var x = CCTYPE.filter(function (o) { return o[0] === t; })[0]; return x ? x[1].split(' (')[0] : t; },
            tabs: function () { return ['แผนการนับ', 'รายการนับ', 'ผลต่าง + อนุมัติ']; },
            pct: function (r) { return r.total ? Math.round(r.counted / r.total * 100) : 0; },
            hideSys: function () { return this.rec.head.blind && this.rec.head.status === 'Counting' && !this.showSys; },
            vlines: function () { return this.rec.lines.filter(function (l) { return l.diff != null && l.diff !== 0; }); },
            add: function () { this.startNew({ id: null, head: { no: '', status: 'Planned', type: 'loc', scope: '', zone: 'A', aisleFrom: '01', aisleTo: '02', levels: 'ทุกชั้น', blind: true, freeze: true, recountPct: 2, counters: '', due: new Date().toISOString(), total: 0, counted: 0, variance: 0, net: 0, value: 0 }, lines: [] }); },
            act: function (kind) {
                var self = this, t = { start: 'เริ่มนับแล้ว · ส่งงานไปแอปสแกนมือถือ · ล็อกตำแหน่งไม่ให้หยิบ/เก็บระหว่างนับ', print: 'เปิดใบนับ (ไม่แสดงยอดในระบบ)', recount: 'สั่งนับซ้ำ ' + self.vlines().length + ' รายการ ให้คนนับคนอื่น', approve: 'อนุมัติผลต่าง · สร้างใบปรับยอด ADJ-2612-0013 (อนุมัติแล้ว) + ปลดล็อกตำแหน่ง' }[kind];
                if (kind === 'approve') oms.ask({ title: 'อนุมัติผลต่าง ' + self.rec.head.no + '?', message: 'ระบบสร้างใบปรับยอดจากผลต่าง ' + self.vlines().length + ' รายการ (สุทธิ ' + sg(self.rec.head.net) + ') แล้วปรับสต็อกทันที', ok: 'อนุมัติ', cancel: 'ยกเลิก' }).then(function (y) { if (y) self.mock(t); });
                else self.mock(t);
            },
        });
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
