// Pick jobs page (MOCKUP 2026-12-16): list -> pane like every WMS list page.
// Data: OutboundPicksController (mock). Nothing is saved yet.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var fmt = function (n) { return n == null || n === '' ? '' : Number(n).toLocaleString('en-US', { maximumFractionDigits: 4 }); };
    var utc = function (d) { return new Date(/Z$|[+-]\d\d:\d\d$/.test(d) ? d : d + 'Z'); };
    var dd = function (d) { if (!d) return ''; var x = utc(d); return ('0' + x.getDate()).slice(-2) + '/' + ('0' + (x.getMonth() + 1)).slice(-2); };
    var hm = function (d) { return d ? utc(d).toLocaleTimeString('th-TH', { hour: '2-digit', minute: '2-digit' }) : ''; };
    var ST = { Pending: ['รอหยิบ', 'mute'], InProgress: ['กำลังหยิบ', 'info'], PartiallyPicked: ['หยิบไม่ครบ', 'warn'], Picked: ['หยิบครบ', 'ok'], Cancelled: ['ยกเลิก', 'mute'] };
    var LN = { Pending: ['รอหยิบ', 'mute'], Picked: ['หยิบแล้ว', 'ok'], Short: ['ขาด', 'warn'], Skipped: ['ข้าม', 'error'] };
    var TY = { single: ['ใบเดียว', 'ti-file'], batch: ['รวมออเดอร์', 'ti-stack-2'], zone: ['แยกโซน', 'ti-layout-grid'] };

    window.pickPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.pick.full', dataUrl: '/Outbound/Picks/Data', getUrl: '/Outbound/Picks/Get/', histUrl: '', saveUrl: '', histTab: -1 });
        return Object.assign(base, {
            cfg: cfg, stage: 'open', other: '', type: '', picker: '', zone: '', counts: {}, pickers: cfg.pickers || [], lf: 'all', lineIdx: -1,
            FILTERS: ['q', 'type', 'picker', 'zone'],
            gen: { open: false, c: {}, p: null, slow: false },
            strategies: [['STD-BATCH', 'มาตรฐาน รวมออเดอร์', 'batch', 12, 60, true], ['FLASH-SALE', 'แฟลชเซล Shopee', 'batch', 20, 80, true], ['B2B-SINGLE', 'B2B ใบเดียว', 'single', 1, 0, false]],
            applyStrategy: function () { var c = this.gen.c, s = this.strategies.filter(function (x) { return x[0] === c.strategy; })[0] || this.strategies[0]; c.method = s[2]; c.maxOrders = s[3]; c.maxQty = s[4]; c.byCarrier = s[5]; this.preview(); },
            printSheet: function (mode) { window.open('/Outbound/Picks/Print/' + this.rec.head.id + '?mode=' + mode, '_blank'); },
            init: function () {
                var self = this;
                P.keys = [['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิดงาน'], ['N', 'สร้างงานหยิบ']]], ['แผง', [['F11', 'เต็มจอ ↔ แผงข้าง'], ['Alt+↑ / Alt+↓', 'งานก่อนหน้า / ถัดไป'], ['Ctrl+1..4', 'ไปส่วนที่ 1..4'], ['Esc', 'ปิด']]]];
                P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.no } : null; };
                var u = new URLSearchParams(location.search), id = u.get('id');
                self.load().then(function () { if (id) self.fetchRec(id); if (u.get('gen')) self.openGen(); });
            },
            params: function () { var p = { tab: this.stage, page: this.page, size: this.size }; if (this.q) p.q = this.q; if (this.type) p.type = this.type; if (this.picker) p.picker = this.picker; if (this.zone) p.zone = this.zone; return p; },
            kpi: function (k) { var c = this.counts; if (k === 'open') return (c.Pending || 0) + (c.InProgress || 0) + (c.PartiallyPicked || 0); return c[{ wait: 'Pending', run: 'InProgress', short: 'PartiallyPicked', done: 'Picked', cancel: 'Cancelled' }[k]] || 0; },
            setTab: function (k) { this.stage = k; if (k !== 'cancel') this.other = ''; this.search(); },
            fmt: fmt, dd: dd, hm: hm,
            utcY: function (d) { return d ? utc(d).getFullYear() : ''; },
            ago: function (d) { var m = Math.round((new Date() - utc(d)) / 60000); return m < 60 ? m + ' นาทีก่อน' : Math.floor(m / 60) + ' ชม. ' + (m % 60) + ' น. ก่อน'; },
            pct: function (a, b) { return b > 0 ? Math.min(100, Math.round(a / b * 100)) : 0; },
            sum: function (k) { return this.rows.reduce(function (a, r) { return a + (Number(r[k]) || 0); }, 0); },
            dueCls: function (d) { if (!d) return ''; var h = (utc(d) - new Date()) / 36e5; return h < 0 ? 'late' : h < 24 ? 'soon' : ''; },
            dueText: function (d) {
                if (!d) return '—'; var h = (utc(d) - new Date()) / 36e5;
                if (h < 0) return 'เลย ' + (h > -24 ? Math.ceil(-h) + ' ชม.' : Math.ceil(-h / 24) + ' วัน');
                if (h < 24) return 'อีก ' + Math.max(1, Math.floor(h)) + ' ชม.';
                return dd(d) + ' ' + hm(d);
            },
            stLabel: function (s) { return (ST[s] || [s])[0]; }, stChip: function (s) { return (ST[s] || ['', 'mute'])[1]; },
            lnLabel: function (s) { return (LN[s] || [s])[0]; }, lnChip: function (s) { return (LN[s] || ['', 'mute'])[1]; },
            typeLabel: function (t) { return (TY[t] || [t])[0]; }, typeIco: function (t) { return (TY[t] || ['', 'ti-file'])[1]; },
            badge: function (code, name) { return window.shipBadge ? shipBadge.channel(code, name, 'icon') : ''; },
            carrierBadge: function (c) { return !c ? '—' : window.shipBadge ? shipBadge.carrier(c) : c; },
            fromServer: function (j) { j.id = j.id || j.head.id; j.head.picker = j.head.picker || ''; return j; },
            payload: function () { return this.rec ? { picker: this.rec.head.picker } : {}; },
            loadHistory: function () { }, afterOpen: function () { this.lineIdx = -1; this.lf = 'all'; }, validate: function () { return true; },
            save: function () { if (this.dirty()) { oms.toast('มอบหมาย ' + this.rec.head.no + ' ให้ ' + (this.rec.head.picker || 'คิวกลาง') + ' (ตัวอย่าง ไม่บันทึกจริง)'); this.orig = JSON.stringify(this.payload()); } },
            add: function () { this.openGen(); },
            tabs: function () { return ['งานหยิบ', 'รายการหยิบ', 'ออเดอร์ในงาน', 'ประวัติ']; },
            canEdit: function () { return this.rec && /Pending|InProgress/.test(this.rec.head.status); },
            subText: function () { var h = this.rec && this.rec.head; return h ? this.typeLabel(h.type) + ' · ' + h.orders + ' ออเดอร์ · ' + h.locs + ' ตำแหน่ง · คลัง ' + (cfg.wh || '') : ''; },
            viewLines: function () { var f = this.lf; return this.rec ? this.rec.lines.filter(function (l) { return f === 'all' || (f === 'todo' && l.status === 'Pending') || (f === 'short' && /Short|Skipped/.test(l.status)); }) : []; },
            lineCnt: function (s) { return this.rec ? this.rec.lines.filter(function (l) { return l.status === s; }).length : 0; },
            mock: function (m) { oms.toast(m); },
            assignAsk: function () { var n = this.sel.length; oms.toast('มอบหมาย ' + n + ' งานให้คนหยิบ (ตัวอย่าง: จะมีช่องเลือกชื่อ)'); },
            cancelAsk: function (what) {
                oms.ask({ title: 'ยกเลิก ' + what + '?', message: 'ออเดอร์ในงานจะกลับเป็น "จัดสรรแล้ว" พร้อมสร้างงานหยิบใหม่ ของที่หยิบไปแล้วต้องเก็บคืนช่อง', ok: 'ยกเลิกงาน', cancel: 'ไม่ใช่ตอนนี้', danger: true })
                    .then(function (y) { if (y) oms.toast('ยกเลิก ' + what + ' (ตัวอย่าง ไม่บันทึกจริง)'); });
            },
            openGen: function () {
                this.gen.open = true;
                this.gen.c = { strategy: '', channel: '', carrier: '', until: '', kind: '', method: 'batch', maxOrders: 12, maxQty: 60, byCarrier: true, byZone: false, picker: '' };
                this.preview();
            },
            preview: function () {
                var self = this, c = self.gen.c;
                var p = P.getJson('/Outbound/Picks/Preview?' + new URLSearchParams({ method: c.method, maxOrders: c.maxOrders || 1, maxQty: c.maxQty || 1, byCarrier: !!c.byCarrier, byZone: !!c.byZone }).toString());
                P.slow(p, function (v) { self.gen.slow = v; });
                p.then(function (j) { var st = c.strategy || (c.method === 'single' ? 'B2B-SINGLE' : 'STD-BATCH'); j.rows.forEach(function (r) { r.strategy = st; }); self.gen.p = j; }).catch(function (e) { oms.toast(e.message); });
            },
            create: function () { var n = this.gen.p.jobs; this.gen.open = false; oms.toast('สร้าง ' + n + ' งานหยิบแล้ว (ตัวอย่าง ไม่บันทึกจริง)'); }
        });
    };
})();
