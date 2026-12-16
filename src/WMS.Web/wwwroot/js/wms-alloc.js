// MOCKUP 2026-12-16: allocation rounds (background batch runs) + per-Storer auto allocation rules.
// Both use listPane from wms-master.js. Data comes from mock endpoints in OutboundOrdersController.Rounds.cs.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var fmt = function (n) { return n == null || n === '' ? '' : Number(n).toLocaleString('en-US', { maximumFractionDigits: 4 }); };
    var utc = function (d) { return new Date(/Z$|[+-]\d\d:\d\d$/.test(d) ? d : d + 'Z'); };
    var dd = function (d) { if (!d) return ''; var x = utc(d); return ('0' + x.getDate()).slice(-2) + '/' + ('0' + (x.getMonth() + 1)).slice(-2); };
    var hm = function (d) { return d ? utc(d).toLocaleTimeString('th-TH', { hour: '2-digit', minute: '2-digit' }) : ''; };
    var ago = function (d) {
        if (!d) return ''; var m = Math.round((new Date() - utc(d)) / 60000);
        if (m < 1) return 'เมื่อสักครู่'; if (m < 60) return m + ' นาทีที่แล้ว'; if (m < 1440) return Math.floor(m / 60) + ' ชม. ' + (m % 60) + ' นาทีที่แล้ว'; return dd(d) + ' ' + hm(d);
    };
    var inMin = function (d) { if (!d) return ''; var m = Math.round((utc(d) - new Date()) / 60000); return m <= 0 ? 'กำลังเริ่ม' : m < 60 ? 'อีก ' + m + ' นาที' : 'อีก ' + Math.floor(m / 60) + ' ชม. ' + (m % 60) + ' นาที'; };
    var dur = function (s) { return s == null ? '' : s < 60 ? s + ' วินาที' : Math.floor(s / 60) + ' นาที ' + (s % 60) + ' วินาที'; };
    var ORDER = { shipby: 'ส่งก่อนได้ก่อน (ใกล้ cut-off)', priority: 'ลูกค้าสำคัญก่อน', fifo: 'สั่งก่อนได้ก่อน (FIFO)', small: 'ออเดอร์เล็กก่อน' };
    var RST = { Running: ['กำลังรัน', 'info'], Queued: ['รอคิว', 'mute'], Done: ['เสร็จ', 'ok'], Stopped: ['หยุดกลางทาง', 'warn'], Failed: ['ผิดพลาด', 'error'] };
    var RES = { ok: ['จัดสรรครบ', 'ok', 'ti-check'], part: ['ได้บางส่วน', 'warn', 'ti-progress'], fail: ['ไม่สำเร็จ', 'error', 'ti-x'], now: ['กำลังจัดสรร…', 'info', 'ti-loader-2'], queued: ['รอคิว', 'mute', 'ti-clock'], skip: ['ไม่ได้ทำ', 'mute', 'ti-player-skip-forward'] };
    var MODE = { instant: ['ทันทีที่ออเดอร์เข้า', 'info', 'ti-bolt'], schedule: ['ตามรอบเวลา', 'ok', 'ti-clock-play'], manual: ['คลังกดเอง', 'mute', 'ti-hand-click'] };
    var common = {
        fmt: fmt, dd: dd, hm: hm, ago: ago, inMin: inMin, dur: dur,
        orderText: function (k) { return ORDER[k] || k; },
        pct: function (a, b) { return b > 0 ? Math.min(100, Math.round(a / b * 100)) : 0; },
        seg: function (r) { var t = Math.max(1, r.total); return { ok: r.ok * 100 / t, part: r.part * 100 / t, fail: r.fail * 100 / t }; },
        badge: function (code, name) { return window.shipBadge ? shipBadge.channel(code, name, 'icon') : ''; }
    };

    window.roundPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.alr.full', dataUrl: '/Outbound/Orders/Rounds/Data', getUrl: '/Outbound/Orders/Rounds/Get/', histUrl: '', saveUrl: '', histTab: -1 });
        return Object.assign(base, common, {
            cfg: cfg, stage: 'all', counts: {}, src: '', rf: 'all', FILTERS: ['q', 'src'],
            init: function () {
                var self = this;
                P.keys = [['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิดรอบ'], ['1..5', 'สลับการ์ดด้านบน']]], ['แผง', [['F11', 'เต็มจอ ↔ แผงข้าง'], ['Alt+↑ / Alt+↓', 'รอบก่อนหน้า / ถัดไป'], ['Esc', 'ปิด']]]];
                P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.no } : null; };
                var id = new URLSearchParams(location.search).get('id');
                self.load().then(function () { if (id) self.fetchRec(id); });
            },
            params: function () { var p = { status: this.stage }; if (this.src) p.src = this.src; return p; },
            cnt: function (s) { return this.counts[s] || 0; },
            kpi: function (k) { var c = this.counts; if (k === 'all') return Object.keys(c).reduce(function (a, s) { return a + c[s]; }, 0); if (k === 'live') return (c.Running || 0) + (c.Queued || 0); return c[k] || 0; },
            setTab: function (k) { this.stage = k; this.search(); },
            stLabel: function (s) { return (RST[s] || [s])[0]; }, stChip: function (s) { return (RST[s] || ['', 'mute'])[1]; },
            resLabel: function (s) { return (RES[s] || [s])[0]; }, resChip: function (s) { return (RES[s] || ['', 'mute'])[1]; }, resIco: function (s) { return (RES[s] || ['', '', ''])[2]; },
            fromServer: function (j) { j.id = j.head.id; return j; },
            payload: function () { return {}; }, loadHistory: function () { }, validate: function () { return true; }, save: function () { }, add: function () { },
            tabs: function () { return ['สรุปรอบ', 'ผลรายออเดอร์']; },
            subText: function () { var h = this.rec && this.rec.head; return h ? (h.source === 'rule' ? 'รอบอัตโนมัติ · ' + h.ruleName : 'สั่งเอง · ' + h.by) + ' · Storer ' + h.owner + ' · คลัง ' + (cfg.wh || '') : ''; },
            viewLines: function () { var f = this.rf; return this.rec ? this.rec.lines.filter(function (l) { return f === 'all' || l.result === f || (f === 'todo' && /queued|now|skip/.test(l.result)); }) : []; },
            lineCnt: function (k) { return this.rec ? this.rec.lines.filter(function (l) { return l.result === k; }).length : 0; },
            left: function (h) { if (h.status !== 'Running' || !h.done) return ''; var s = Math.round(h.sec / h.done * (h.total - h.done)); return 'เหลืออีกราว ' + (s < 60 ? s + ' วินาที' : Math.ceil(s / 60) + ' นาที'); },
            mock: function (what) { oms.toast('ตัวอย่างหน้าจอ: ' + what + ' (ยังไม่ได้สร้างจริง)'); }
        });
    };

    window.rulePage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.alrule.full', dataUrl: '/Outbound/Orders/Rules/Data', getUrl: '/Outbound/Orders/Rules/Get/', histUrl: '', saveUrl: '', histTab: -1 });
        return Object.assign(base, common, {
            cfg: cfg, stage: 'all', counts: {}, FILTERS: ['q'], newTime: '',
            init: function () {
                var self = this;
                P.keys = [['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิดรอบอัตโนมัติ'], ['N', 'สร้างรอบอัตโนมัติ']]], ['แผง', [['F11', 'เต็มจอ ↔ แผงข้าง'], ['Ctrl+Enter', 'บันทึก'], ['Esc', 'ปิด']]]];
                P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.name } : null; };
                self.load();
            },
            params: function () { return { mode: this.stage }; },
            kpi: function (k) { var c = this.counts; if (k === 'all') return Object.keys(c).reduce(function (a, s) { return a + c[s]; }, 0); return c[k] || 0; },
            setTab: function (k) { this.stage = k; this.search(); },
            modeLabel: function (m) { return (MODE[m] || [m])[0]; }, modeChip: function (m) { return (MODE[m] || ['', 'mute'])[1]; }, modeIco: function (m) { return (MODE[m] || ['', '', ''])[2]; },
            schedText: function (r) {
                if (r.mode === 'instant') return 'ทุกออเดอร์ที่เข้าคลัง ภายใน 1 นาที';
                if (r.mode === 'manual') return '—';
                if (r.scheduleType === 'every') return 'ทุก ' + r.every + ' นาที · ' + r.from + '–' + r.to;
                if (r.scheduleType === 'times') return 'เวลา ' + r.times.join(', ');
                if (r.scheduleType === 'cutoff') return 'ก่อนเวลาตัดรอบขนส่ง ' + r.beforeMin + ' นาที';
                return '';
            },
            fromServer: function (j) { j.id = j.head.id; return j; },
            payload: function () { return {}; }, loadHistory: function () { }, validate: function () { return true; },
            save: function () { oms.toast('ตัวอย่างหน้าจอ: บันทึกรอบอัตโนมัติ (ยังไม่ได้สร้างจริง)'); },
            add: function () { oms.toast('ตัวอย่างหน้าจอ: สร้างรอบอัตโนมัติใหม่ (ยังไม่ได้สร้างจริง)'); },
            tabs: function () { return ['ทั่วไป', 'ตารางเวลา', 'เงื่อนไขเลือกออเดอร์', 'ลำดับ + สต็อกไม่พอ', 'ประวัติรอบ']; },
            subText: function () { var h = this.rec && this.rec.head; return h ? 'Storer ' + h.ownerCode + ' · ' + h.ownerName + ' · คลัง ' + (cfg.wh || '') : ''; },
            nextRuns: function () {
                var h = this.rec && this.rec.head; if (!h || h.mode !== 'schedule') return [];
                if (h.scheduleType === 'times') return h.times.slice(0, 5);
                if (h.scheduleType === 'every') { var out = [], d = new Date(); d.setMinutes(Math.ceil(d.getMinutes() / h.every) * h.every, 0, 0); for (var i = 0; i < 5; i++) { out.push(('0' + d.getHours()).slice(-2) + ':' + ('0' + d.getMinutes()).slice(-2)); d = new Date(d.getTime() + h.every * 60000); } return out; }
                return ['ตามรอบขนส่ง 10:00 → เริ่ม 09:00', 'ตามรอบขนส่ง 15:00 → เริ่ม 14:00', 'ตามรอบขนส่ง 17:30 → เริ่ม 16:30'];
            },
            addTime: function () { var t = this.newTime; if (/^\d\d:\d\d$/.test(t) && this.rec.head.times.indexOf(t) < 0) { this.rec.head.times.push(t); this.rec.head.times.sort(); } this.newTime = ''; },
            delTime: function (t) { this.rec.head.times = this.rec.head.times.filter(function (x) { return x !== t; }); },
            mock: function (what) { oms.toast('ตัวอย่างหน้าจอ: ' + what + ' (ยังไม่ได้สร้างจริง)'); }
        });
    };
})();
