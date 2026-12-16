// Outbound orders (new WMS shell): KPI strip by work stage, sortable list with row checkboxes +
// bulk bar, right pane / full form, batch allocation by criteria with a stock preview.
// Uses listPane from wms-master.js.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var fmt = function (n) { return n == null || n === '' ? '' : Number(n).toLocaleString('en-US', { maximumFractionDigits: 4 }); };
    var utc = function (d) { return new Date(/Z$|[+-]\d\d:\d\d$/.test(d) ? d : d + 'Z'); };
    var dt = function (d) { if (!d) return ''; var s = String(d).slice(0, 10); return s.slice(8, 10) + '/' + s.slice(5, 7) + '/' + s.slice(0, 4); };
    var when = function (d) { return d ? utc(d).toLocaleString('th-TH', { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' }) : ''; };
    var hm = function (d) { return d ? utc(d).toLocaleTimeString('th-TH', { hour: '2-digit', minute: '2-digit' }) : ''; };
    var dloc = function (d) { return d ? utc(d).toLocaleDateString('en-GB') : ''; };
    var typing = function (e) { var t = e.target; return t && (t.isContentEditable || /^(INPUT|SELECT|TEXTAREA)$/.test(t.tagName)); };

    var STATUS = {
        Draft: ['ร่าง', 'mute'], Open: ['รอจัดสรร', 'warn'], Allocating: ['จัดสรรไม่ครบ', 'warn'], Allocated: ['พร้อมหยิบ', 'info'],
        Picking: ['กำลังหยิบ', 'info'], Picked: ['รอแพ็ก', 'info'], PartiallyPicked: ['หยิบขาด · รอแพ็ก', 'warn'],
        Packed: ['รอส่ง', 'ok'], Shipped: ['ส่งแล้ว', 'ok'], Cancelled: ['ยกเลิก', 'mute']
    };
    var STAGES = { all: ['Open', 'Allocating', 'Allocated', 'Picking', 'Picked', 'PartiallyPicked', 'Packed'], alloc: ['Open', 'Allocating'], ready: ['Allocated'], pick: ['Picking'], pack: ['Picked', 'PartiallyPicked'], ship: ['Packed'] };
    var KEYS = [
        ['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิดออเดอร์'], ['Space', 'ติ๊กเลือกแถวนี้'], ['B', 'จัดสรรแบบกลุ่ม'], ['1..6', 'สลับขั้นงาน (การ์ดด้านบน)']]],
        ['แผง', [['Ctrl+1..4', 'ไปที่กล่อง'], ['F11', 'เต็มจอ ↔ แผงข้าง'], ['Alt+←', 'ฟอร์มเต็ม: ปิดกลับไปหน้ารายการ'], ['Alt+↑ / Alt+↓', 'ออเดอร์ก่อนหน้า / ถัดไป'], ['Ctrl+Enter', 'ขั้นถัดไป (จัดสรร / สร้างใบหยิบ)'], ['Esc', 'ปิด']]],
        ['จัดสรรแบบกลุ่ม', [['Ctrl+Enter', 'จัดสรรตามพรีวิว'], ['Esc', 'ปิด']]]
    ];

    window.soPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.so.full', dataUrl: '/Outbound/Orders/Data', getUrl: '/Outbound/Orders/Get/', histUrl: '', saveUrl: '', histTab: -1 });
        var baseKey = base.listKey;
        return Object.assign(base, {
            cfg: cfg, stage: 'all', other: '', owner: '', channel: '', carrier: '', due: '', counts: {}, lq: '', lineIdx: -1,
            FILTERS: ['q', 'owner', 'channel', 'carrier', 'due', 'other'],
            bt: { open: false, c: {}, p: null, slow: false, busy: false, t: 0, run: null },
            init: function () {
                var self = this, u = new URLSearchParams(location.search);
                self.q = u.get('q') || ''; self.stage = u.get('stage') || 'all';
                P.keys = KEYS;
                P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.soNumber + ' (' + self.statusLabel(self.rec.head.status) + ')' } : null; };
                self.load().then(function () { if (u.get('id')) self.fetchRec(u.get('id')); if (u.get('batch')) self.openBatch(); });
            },
            params: function () {
                var p = { page: this.page, size: this.size, tab: this.stage };
                ['q', 'owner', 'channel', 'carrier', 'due'].forEach(function (k) { if (this[k]) p[k] = this[k]; }, this);
                return p;
            },
            // counts per DB status -> KPI card numbers
            cnt: function (s) { return this.counts[s] || 0; },
            kpi: function (k) { var self = this; return (STAGES[k] || []).reduce(function (a, s) { return a + self.cnt(s); }, 0); },
            setTab: function (k) { this.stage = k; this.other = STAGES[k] ? '' : k; this.clearSel(); this.search(); },
            clearAll: function () { this.stage = 'all'; this.clearFilters(); },
            statusLabel: function (s) { return (STATUS[s] || [s])[0]; },
            statusChip: function (s) { return (STATUS[s] || ['', 'mute'])[1]; },
            fmt: fmt, dt: function (d) { return /T/.test(String(d)) ? dloc(d) : dt(d); }, when: when, hm: hm,
            pct: function (a, b) { return b > 0 ? Math.min(100, Math.round(a / b * 100)) : 0; },
            sum: function (k) { return this.rows.reduce(function (a, r) { return a + (Number(r[k]) || 0); }, 0); },
            closed: function (r) { return /Shipped|Cancelled/.test(r.status || ''); },
            dueCls: function (r) {
                if (!r.shipByDeadline || this.closed(r)) return '';
                var h = (utc(r.shipByDeadline) - new Date()) / 36e5;
                return h < 0 ? 'late' : h < 24 ? 'soon' : '';
            },
            dueText: function (r) {
                if (!r.shipByDeadline) return '—';
                if (this.closed(r)) return dloc(r.shipByDeadline);
                var h = (utc(r.shipByDeadline) - new Date()) / 36e5;
                if (h < 0) return 'เลย ' + (h > -24 ? Math.ceil(-h) + ' ชม.' : Math.ceil(-h / 24) + ' วัน');
                if (h < 24) return 'อีก ' + Math.max(1, Math.floor(h)) + ' ชม.';
                return dloc(r.shipByDeadline) + ' ' + hm(r.shipByDeadline);
            },

            // ---------- pane ----------
            fromServer: function (j) { j.id = j.head.id; return j; },
            payload: function () { return {}; },
            afterOpen: function () { this.lq = ''; this.lineIdx = -1; },
            loadHistory: function () { },
            validate: function () { return true; },
            save: function () { },
            add: function () { },
            tabs: function () { return ['หัวออเดอร์', 'รายการสินค้า', 'การจัดสรร', 'หยิบ / แพ็ก / ส่ง']; },
            subText: function () {
                var h = this.rec && this.rec.head; if (!h) return '';
                return [h.customerName, h.channelName ? h.channelName + (h.shopName ? ' · ' + h.shopName : '') : 'คีย์ในคลัง', h.warehouseCode].filter(Boolean).join(' · ');
            },
            footText: function () { var h = this.rec.head; return h.lineCount + ' รายการ · จัดสรร ' + this.pct(h.allocated, h.ordered) + '% · หยิบ ' + this.pct(h.picked, h.ordered) + '%'; },
            baseCodes: function () { var s = {}; (this.rec ? this.rec.lines : []).forEach(function (l) { s[l.baseUomCode] = 1; }); var k = Object.keys(s); return k.length === 1 ? k[0] : 'หน่วยฐาน'; },
            viewLines: function () {
                var q = (this.lq || '').trim().toLowerCase();
                return q ? this.rec.lines.filter(function (l) { return (l.productCode + ' ' + l.productName).toLowerCase().indexOf(q) >= 0; }) : this.rec.lines;
            },
            shortLines: function () { if (this.rec.head.status === 'Open' || this.rec.head.status === 'Draft') return 0; return this.rec.lines.filter(function (l) { return l.allocated < l.ordered && l.picked < l.ordered; }).length; },
            lineLabel: function (l) {
                if (l.picked >= l.ordered) return 'หยิบครบ';
                if (l.allocated >= l.ordered) return 'จัดสรรครบ';
                if (l.free < l.ordered - l.allocated) return l.allocated > 0 ? 'ขาด ' + fmt(l.ordered - l.allocated - Math.max(0, l.free)) : 'สต็อกไม่พอ';
                return l.allocated > 0 ? 'จัดสรรบางส่วน' : 'รอจัดสรร';
            },
            lineChip: function (l) { return l.picked >= l.ordered || l.allocated >= l.ordered ? 'ok' : l.free < l.ordered - l.allocated ? 'error' : 'warn'; },
            docCount: function (k) { return this.rec.docs.filter(function (d) { return d.kind === k; }).length; },
            docKind: function (k) { return { pick: 'ใบหยิบ', pack: 'แพ็ก', ship: 'จัดส่ง' }[k] || k; },
            payText: function () { var r = this.rec; if (!r.paymentMethod) return '—'; return r.paymentMethod + (r.codAmount ? ' · COD ' + fmt(r.codAmount) + ' ฿' : ''); },
            stack: function (kind, pct, tone, extra) { return window.QmsStacks ? QmsStacks.svg(kind, Math.max(0, Math.min(100, pct)), tone, extra || 0) : ''; },
            flow: function () {
                var st = this.rec.head.status, order = ['Open', 'Allocated', 'Picking', 'Packed', 'Shipped'];
                var at = { Draft: -1, Open: 0, Allocating: 0, Allocated: 1, Picking: 2, Picked: 3, PartiallyPicked: 3, Packed: 4, Shipped: 5, Cancelled: -2 }[st];
                var steps = [
                    ['open', 'ti-file-text', 'รับออเดอร์', 'Open'], ['alloc', 'ti-stack-2', 'จัดสรรสต็อก', 'Allocate'], ['pick', 'ti-hand-grab', 'หยิบ', 'Pick'],
                    ['pack', 'ti-package', 'แพ็ก', 'Pack'], ['ship', 'ti-truck-delivery', 'ส่ง', 'Ship']];
                return steps.map(function (s, i) { return { k: s[0], icon: s[1], label: s[2], sub: s[3], state: at === -2 ? 'off' : i < at ? 'done' : i === at ? 'now' : '' }; });
                void order;
            },
            canAlloc: function () { return /^(Open|Allocating)$/.test(this.rec.head.status); },
            canPick: function () { return this.rec.head.status === 'Allocated'; },
            canCancel: function () { return /^(Draft|Open|Allocating|Allocated)$/.test(this.rec.head.status); },
            one: function (kind) {
                var self = this, id = self.rec.head.id, no = self.rec.head.soNumber;
                var o = {
                    alloc: { url: 'Allocate', title: 'จัดสรรสต็อก ' + no + '?', message: 'ล็อกสต็อกตามนโยบายของ Storer (FIFO / FEFO) ถ้าสต็อกไม่พอจะจัดสรรเท่าที่มี', ok: 'จัดสรร' },
                    pick: { url: 'GeneratePick', title: 'สร้างใบหยิบ ' + no + '?', message: 'สร้างใบหยิบจากสต็อกที่จัดสรรไว้ ออเดอร์จะเปลี่ยนเป็น "กำลังหยิบ"', ok: 'สร้างใบหยิบ' },
                    cancel: { url: 'Cancel', title: 'ยกเลิกออเดอร์ ' + no + '?', message: 'สต็อกที่จัดสรรไว้จะถูกคืนทั้งหมด ยกเลิกแล้วย้อนกลับไม่ได้', ok: 'ยกเลิกออเดอร์', danger: true }
                }[kind];
                oms.ask({ title: o.title, message: o.message, ok: o.ok, cancel: 'ไม่ใช่ตอนนี้', danger: !!o.danger }).then(function (y) {
                    if (!y) return;
                    self.bulkBusy = true;
                    P.postJson('/Outbound/Orders/' + o.url, { ids: [id] }).then(function (j) {
                        var r = (j.results || [])[0] || {};
                        oms.toast(r.ok ? no + ' · ' + r.message : r.message || 'ไม่สำเร็จ');
                        self.load(id); return self.fetchRec(id);
                    }).catch(function (e) { oms.toast(e.message); }).finally(function () { self.bulkBusy = false; });
                });
            },

            // ---------- bulk bar ----------
            bulkAllocate: function () { this.bulkRun({ url: '/Outbound/Orders/Allocate', title: 'จัดสรรสต็อก ' + this.sel.length + ' ออเดอร์?', message: 'จัดสรรทีละใบตามลำดับวันส่ง ใบที่สต็อกไม่พอจะได้เท่าที่มี ออเดอร์ที่ไม่ได้อยู่ในขั้นรอจัดสรรจะถูกข้าม', ok: 'จัดสรร', done: 'จัดสรรแล้ว' }); },
            bulkPick: function () { this.bulkRun({ url: '/Outbound/Orders/GeneratePick', title: 'สร้างใบหยิบ ' + this.sel.length + ' ออเดอร์?', message: 'สร้างใบหยิบให้ออเดอร์ที่จัดสรรครบแล้ว ใบอื่นจะแจ้งว่าข้าม', ok: 'สร้างใบหยิบ', done: 'สร้างใบหยิบแล้ว' }); },
            bulkCancel: function () { this.bulkRun({ url: '/Outbound/Orders/Cancel', title: 'ยกเลิก ' + this.sel.length + ' ออเดอร์?', message: 'สต็อกที่จัดสรรไว้จะถูกคืน ออเดอร์ที่เริ่มหยิบแล้วยกเลิกไม่ได้ ยกเลิกแล้วย้อนกลับไม่ได้', ok: 'ยกเลิกออเดอร์', danger: true, done: 'ยกเลิกแล้ว' }); },
            showFail: function () {
                oms.ask({ title: 'ไม่สำเร็จ ' + this.bulkFail.length + ' ออเดอร์', message: this.bulkFail.map(function (f) { return (f.no ? f.no + ': ' : '') + f.msg; }).join('\n'), ok: 'รับทราบ', cancel: 'ปิด' });
            },

            // ---------- batch allocation ----------
            openBatch: function () {
                var self = this;
                self.bt.c = { ownerId: self.owner, channel: self.channel, carrier: self.carrier, shipByUntil: '', orderType: '', sku: '', minPriority: '', overdueOnly: false, order: 'shipby', fullOnly: true };
                self.bt.p = null; self.bt.run = null; self.bt.open = true; self.preview();
            },
            preview: function () {
                var self = this, c = self.bt.c, t = ++self.bt.t;
                var body = {
                    ownerId: c.ownerId || null, channel: c.channel || null, carrier: c.carrier || null,
                    shipByUntil: c.shipByUntil ? new Date(c.shipByUntil).toISOString() : null, overdueOnly: !!c.overdueOnly,
                    orderType: c.orderType || null, sku: c.sku || null, minPriority: c.minPriority ? Number(c.minPriority) : null, order: c.order, fullOnly: !!c.fullOnly
                };
                var p = P.postJson('/Outbound/Orders/BatchPreview', body);
                P.slow(p, function (v) { if (t === self.bt.t) self.bt.slow = v; });
                p.then(function (j) { if (t === self.bt.t) self.bt.p = j; }).catch(function (e) { oms.toast(e.message); });
            },
            targets: function () {
                var full = this.bt.c.fullOnly;
                return (this.bt.p ? this.bt.p.rows : []).filter(function (r) { return full ? r.outcome === 'full' : r.outcome !== 'none'; });
            },
            // Batch run = one order per request so the dialog can show live progress (Nut007: progress bar of what it is doing)
            runBatch: function () {
                var self = this, list = self.targets();
                if (!list.length || self.bt.busy) return;
                var run = { total: list.length, done: 0, ok: 0, part: 0, fail: 0, cur: '', stop: false, finished: false, res: {}, t0: Date.now(), sec: 0 };
                self.bt.run = run; run = self.bt.run; self.bt.busy = true;
                var tick = setInterval(function () { run.sec = Math.round((Date.now() - run.t0) / 1000); }, 500);
                var next = function (i) {
                    if (i >= list.length || run.stop) {
                        clearInterval(tick); run.cur = ''; run.finished = true; self.bt.busy = false; self.load();
                        oms.toast((run.stop ? 'หยุดแล้ว · ' : '') + 'จัดสรรแล้ว ' + (run.ok + run.part) + ' ออเดอร์' + (run.fail ? ' · ไม่สำเร็จ ' + run.fail : ''));
                        return;
                    }
                    var r = list[i]; run.cur = r.soNumber;
                    self.$nextTick(function () { var el = document.querySelector('.bt-g tr[data-id="' + r.id + '"]'); if (el) el.scrollIntoView({ block: 'nearest' }); });
                    P.postJson('/Outbound/Orders/Allocate', { ids: [r.id], fullOnly: self.bt.c.fullOnly }).then(function (j) {
                        var x = (j.results || [])[0] || { ok: false, message: 'ไม่มีผลตอบกลับ' };
                        var full = x.ok && /ครบ/.test(x.message || '');
                        run.res[r.id] = { k: !x.ok ? 'fail' : full ? 'ok' : 'part', m: x.message };
                        if (!x.ok) run.fail++; else if (full) run.ok++; else run.part++;
                    }).catch(function (e) { run.res[r.id] = { k: 'fail', m: e.message }; run.fail++; })
                    .finally(function () { run.done++; next(i + 1); });
                };
                next(0);
            },
            runPct: function () { var r = this.bt.run; return r ? Math.round(r.done * 100 / Math.max(1, r.total)) : 0; },
            runRes: function (id) { var r = this.bt.run; return r ? r.res[id] : null; },
            runLeft: function () {
                var r = this.bt.run; if (!r || !r.done || r.finished) return '';
                var s = Math.round((Date.now() - r.t0) / r.done * (r.total - r.done) / 1000);
                return s < 60 ? 'เหลืออีกราว ' + s + ' วินาที' : 'เหลืออีกราว ' + Math.ceil(s / 60) + ' นาที';
            },
            closeBatch: function () { if (this.bt.busy) return; this.bt.open = false; this.bt.run = null; },
            batchKey: function (e) {
                if (e.key === 'Escape' && !this.bt.busy) { e.preventDefault(); e.stopPropagation(); this.closeBatch(); }
                else if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) { e.preventDefault(); e.stopPropagation(); if (!this.bt.run) this.runBatch(); }
            },
            listKey: function (e) {
                if (this.bt.open) return;
                if (this.open && e.key === 'Enter' && (e.ctrlKey || e.metaKey) && this.rec) {
                    e.preventDefault();
                    if (this.canPick()) this.one('pick'); else if (this.canAlloc()) this.one('alloc');
                    return;
                }
                if (!this.open && !typing(e) && !e.ctrlKey && !e.metaKey && !e.altKey) {
                    if (e.key === 'b' || e.key === 'B') { e.preventDefault(); this.openBatch(); return; }
                    if (e.key === ' ' && this.selIdx >= 0 && this.rows[this.selIdx]) { e.preventDefault(); var r = this.rows[this.selIdx]; this.toggleSel(r.id, !this.isSel(r.id)); return; }
                    var n = '123456'.indexOf(e.key);
                    if (n >= 0) { e.preventDefault(); this.setTab(['all', 'alloc', 'ready', 'pick', 'pack', 'ship'][n]); return; }
                }
                baseKey.call(this, e);
            }
        });
    };
})();
