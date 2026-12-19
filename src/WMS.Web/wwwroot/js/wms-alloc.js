// Allocation rounds (server batch runs, Hangfire) + auto allocation rules per Storer.
// Both use listPane from wms-master.js; endpoints in OutboundOrdersController.Rounds.cs.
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
    var RES = { ok: ['จัดสรรครบ', 'ok', 'ti-check'], part: ['ได้บางส่วน', 'warn', 'ti-progress'], fail: ['ไม่สำเร็จ', 'error', 'ti-x'], now: ['กำลังจัดสรร…', 'info', 'ti-loader-2'], queued: ['รอคิว', 'mute', 'ti-clock'], skip: ['ข้าม', 'mute', 'ti-player-skip-forward'] };
    var FULL = { config: 'ตามค่าตั้งของออเดอร์', full: 'จัดสรรเฉพาะใบที่ได้ครบ', partial: 'จัดสรรเท่าที่มี' };
    var MODE = { instant: ['ทันทีที่ออเดอร์เข้า', 'info', 'ti-bolt'], schedule: ['ตามรอบเวลา', 'ok', 'ti-clock-play'], manual: ['คลังกดเอง', 'mute', 'ti-hand-click'] };
    var common = {
        fmt: fmt, dd: dd, hm: hm, ago: ago, inMin: inMin, dur: dur,
        orderText: function (k) { return ORDER[k] || k; },
        fullText: function (k) { return FULL[k] || k; },
        pct: function (a, b) { return b > 0 ? Math.min(100, Math.round(a / b * 100)) : 0; },
        seg: function (r) { var t = Math.max(1, r.total); return { ok: r.ok * 100 / t, part: r.part * 100 / t, fail: r.fail * 100 / t, skip: (r.skip || 0) * 100 / t }; },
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
                self.tick();
            },
            // While something is queued / running: refresh the list every 3s and the open round every 1.5s.
            tick: function () {
                var self = this;
                setTimeout(function () {
                    var live = self.rows.some(function (r) { return /Running|Queued/.test(r.status); });
                    var recLive = self.open && self.rec && /Running|Queued/.test(self.rec.head.status);
                    var p = Promise.resolve();
                    if (!document.hidden && recLive) p = P.getJson('/Outbound/Orders/Rounds/Get/' + self.rec.head.id).then(function (j) { if (self.rec && self.rec.head.id === j.head.id) { self.rec.head = j.head; self.rec.lines = j.lines; } if (!/Running|Queued/.test(j.head.status)) self.load(); }).catch(function () { });
                    if (!document.hidden && live && (self._n = (self._n || 0) + 1) % 2 === 0) p = p.then(function () { return self.load(); });
                    p.finally(function () { self.tick(); });
                }, 1500);
            },
            stop: function () {
                var self = this, h = self.rec.head;
                oms.ask({ title: (h.status === 'Queued' ? 'ยกเลิกคิว ' : 'หยุดรอบ ') + h.no + '?', message: h.status === 'Queued' ? 'รอบนี้ยังไม่เริ่ม จะยกเลิกทันที' : 'หยุดหลังออเดอร์ที่กำลังทำอยู่ ออเดอร์ที่จัดสรรไปแล้วยังคงจัดสรรไว้', ok: h.status === 'Queued' ? 'ยกเลิกคิว' : 'หยุดรอบ', cancel: 'ไม่ใช่ตอนนี้' }).then(function (y) {
                    if (!y) return;
                    P.postJson('/Outbound/Orders/Rounds/Stop/' + h.id, {}).then(function (j) { oms.toast(j.message); h.stopRequested = true; return self.fetchRec(h.id); }).then(function () { self.load(); }).catch(function (e) { oms.toast(e.message); });
                });
            },
            rerun: function () {
                var self = this, h = self.rec.head;
                P.postJson('/Outbound/Orders/Rounds/Rerun/' + h.id, {}).then(function (j) {
                    if (!j.total) { oms.toast('ไม่มีออเดอร์ที่ยังรอจัดสรรในรอบนี้'); return; }
                    oms.toast(j.no + ' · ' + j.total + ' ออเดอร์ เข้าคิวแล้ว');
                    if (window.wmsRunPill) wmsRunPill.kick();
                    return self.load().then(function () { return self.fetchRec(j.id); });
                }).catch(function (e) { oms.toast(e.message); });
            },
            params: function () { var p = { status: this.stage }; if (this.src) p.src = this.src; return p; },
            cnt: function (s) { return this.counts[s] || 0; },
            kpi: function (k) { var c = this.counts; if (k === 'all') return Object.keys(c).reduce(function (a, s) { return a + c[s]; }, 0); if (k === 'live') return (c.Running || 0) + (c.Queued || 0); return c[k] || 0; },
            setTab: function (k) { this.stage = k; this.search(); },
            stLabel: function (s) { return (RST[s] || [s])[0]; }, stChip: function (s) { return (RST[s] || ['', 'mute'])[1]; },
            resLabel: function (s) { return (RES[s] || [s])[0]; }, resChip: function (s) { return (RES[s] || ['', 'mute'])[1]; }, resIco: function (s) { return (RES[s] || ['', '', ''])[2]; },
            fromServer: function (j) { j.id = j.head.id; return j; },
            payload: function () { return {}; }, loadHistory: function () { }, afterOpen: function () { }, validate: function () { return true; }, save: function () { }, add: function () { },
            tabs: function () { return ['สรุปรอบ', 'ผลรายออเดอร์']; },
            subText: function () { var h = this.rec && this.rec.head; return h ? (h.source === 'rule' ? 'รอบอัตโนมัติ · ' + h.ruleName : 'สั่งเอง · ' + h.by) + ' · ' + (h.owner ? 'Storer ' + h.owner : 'ทุก Storer') + ' · คลัง ' + (cfg.wh || '') : ''; },
            viewLines: function () { var f = this.rf; return this.rec ? this.rec.lines.filter(function (l) { return f === 'all' || l.result === f || (f === 'todo' && /queued|now/.test(l.result)); }) : []; },
            lineCnt: function (k) { return this.rec ? this.rec.lines.filter(function (l) { return l.result === k; }).length : 0; },
            left: function (h) { if (h.status !== 'Running' || !h.done || !h.sec) return ''; var s = Math.round(h.sec / h.done * (h.total - h.done)); return 'เหลืออีกราว ' + (s < 60 ? s + ' วินาที' : Math.ceil(s / 60) + ' นาที'); }
        });
    };

    window.rulePage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.alrule.full', dataUrl: '/Outbound/Orders/Rules/Data', getUrl: '/Outbound/Orders/Rules/Get/', histUrl: '', saveUrl: '/Outbound/Orders/Rules/Save', histTab: -1 });
        var hhmm = function (d) { return ('0' + d.getHours()).slice(-2) + ':' + ('0' + d.getMinutes()).slice(-2); };
        var mins = function (t) { var m = /^(\d\d):(\d\d)/.exec(t || ''); return m ? +m[1] * 60 + +m[2] : null; };
        var blankCrit = function () { return { channel: '', carrier: '', shopId: '', province: '', shipWithin: '', overdueOnly: false, orderType: '', sku: '', minPriority: '' }; };
        return Object.assign(base, common, {
            cfg: cfg, stage: 'all', counts: {}, FILTERS: ['q'], newTime: '', busy: false,
            init: function () {
                var self = this, u = new URLSearchParams(location.search);
                P.keys = [['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิดรอบอัตโนมัติ'], ['N', 'สร้างรอบอัตโนมัติ']]], ['แผง', [['F11', 'เต็มจอ ↔ แผงข้าง'], ['Ctrl+S', 'บันทึก'], ['Esc', 'ปิด']]]];
                P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.name || 'ใหม่ · ยังไม่บันทึก' } : null; };
                self.load().then(function () { if (u.get('id')) self.fetchRec(u.get('id')); else if (u.get('new')) self.add(); });
            },
            params: function () { return { mode: this.stage }; },
            kpi: function (k) { var c = this.counts; if (k === 'all') return Object.keys(c).reduce(function (a, s) { return a + c[s]; }, 0); return c[k] || 0; },
            setTab: function (k) { this.stage = k; this.search(); },
            modeLabel: function (m) { return (MODE[m] || [m])[0]; }, modeChip: function (m) { return (MODE[m] || ['', 'mute'])[1]; }, modeIco: function (m) { return (MODE[m] || ['', '', ''])[2]; },
            shopsOf: function (ch) { return (cfg.shops || []).filter(function (s) { return !ch || s.code === ch; }); },
            schedText: function (r) {
                if (r.mode === 'instant') return 'ทุกออเดอร์ที่เข้าคลัง ภายใน 1 นาที';
                if (r.mode === 'manual') return '—';
                if (r.scheduleType === 'every') return 'ทุก ' + r.every + ' นาที · ' + r.from + '–' + r.to;
                if (r.scheduleType === 'times') return 'เวลา ' + (r.times || []).join(', ');
                if (r.scheduleType === 'cutoff') return 'ทุก 10 นาที · ออเดอร์ที่ต้องส่งภายใน ' + r.beforeMin + ' นาที';
                return '';
            },
            fromServer: function (j) { j.id = j.head.id; j.head.crit = Object.assign(blankCrit(), j.head.crit || {}); j.head.times = j.head.times || []; j.head.ownerId = j.head.ownerId || ''; j.head.strategyId = j.head.strategyId || ''; this.loadStrats(); return j; },
            strats: null,
            loadStrats: function () { var self = this; if (!self.strats) P.getJson('/Outbound/Strategies/Options?kind=alloc').then(function (a) { self.strats = a; }).catch(function () { }); },
            add: function (draft) {
                var self = this, d = null;
                if (!draft) { try { d = JSON.parse(sessionStorage.getItem('wms.alloc.rule.draft') || 'null'); sessionStorage.removeItem('wms.alloc.rule.draft'); } catch (e) { d = null; } }
                var h = {
                    id: null, version: 0, name: '', ownerId: '', ownerCode: '', ownerName: '', mode: 'schedule', scheduleType: 'every', every: 30, from: '08:00', to: '20:00',
                    times: [], beforeMin: 60, order: 'fifo', fullMode: 'config', enabled: true, nextRun: null, criteria: '', crit: blankCrit(), strategyId: ''
                };
                self.loadStrats();
                if (d) {
                    h.ownerId = d.ownerId || ''; h.order = d.order || 'fifo'; h.fullMode = d.fullMode || 'config';
                    ['channel', 'carrier', 'shopId', 'province', 'orderType', 'sku'].forEach(function (k) { h.crit[k] = d[k] || ''; });
                    h.crit.overdueOnly = !!d.overdueOnly; h.crit.minPriority = d.minPriority ? String(d.minPriority) : '';
                }
                self.guard().then(function (y) { if (y) self.startNew({ id: null, head: h, rounds: [] }); });
            },
            payload: function () {
                var h = this.rec ? this.rec.head : null;
                if (!h) return {};
                var c = h.crit || {};
                return {
                    id: h.id || null, version: h.version || 0, name: h.name, ownerId: h.ownerId || null, mode: h.mode,
                    scheduleType: h.mode === 'schedule' ? h.scheduleType : null, every: Number(h.every) || null, from: h.from || null, to: h.to || null,
                    times: h.times, beforeMin: Number(h.beforeMin) || null, order: h.order, fullMode: h.fullMode, enabled: !!h.enabled, strategyId: h.strategyId || null,
                    crit: {
                        channel: c.channel || null, carrier: c.carrier || null, shopId: c.shopId || null, province: c.province || null,
                        shipWithin: c.shipWithin ? Number(c.shipWithin) : null, overdueOnly: !!c.overdueOnly, orderType: c.orderType || null,
                        sku: c.sku || null, minPriority: c.minPriority ? Number(c.minPriority) : null
                    }
                };
            },
            loadHistory: function () { }, afterOpen: function () { this.newTime = ''; },
            validate: function () {
                var h = this.rec.head, e = {};
                if (!(h.name || '').trim()) e.name = 1;
                if (h.mode !== 'schedule' && !h.ownerId) e.ownerId = 1;   // instant / manual switch the Storer's OMS auto-allocate
                if (h.mode === 'schedule' && h.scheduleType === 'times' && !h.times.length) e.times = 1;
                if (h.mode === 'schedule' && h.scheduleType === 'every' && mins(h.from) != null && mins(h.to) != null && mins(h.from) >= mins(h.to)) e.to = 1;
                this.errs = e; return !Object.keys(e).length;
            },
            firstBadTab: function () { var e = this.errs; return e.name || e.ownerId ? 0 : e.times || e.to ? 1 : -1; },
            save: function () {
                var self = this;
                if (self.saving || !self.rec) return;
                if (!self.validate()) {
                    self.err = self.errs.ownerId ? 'โหมด "ทันที" / "คลังกดเอง" ต้องเลือก Storer' : self.errs.times ? 'เพิ่มเวลาอย่างน้อย 1 เวลา' : self.errs.to ? 'เวลาเริ่มต้องก่อนเวลาสิ้นสุด' : 'กรอกช่องที่มีกรอบแดงให้ครบ';
                    var t = self.firstBadTab(); if (t >= 0) self.goTab(t); if (self.errStart) self.errStart();
                    return;
                }
                self.saving = true; self.err = '';
                P.postJson('/Outbound/Orders/Rules/Save', self.payload()).then(function (j) {
                    oms.toast('บันทึก ' + self.rec.head.name + ' แล้ว');
                    self.load(j.id); return self.fetchRec(j.id);
                }).catch(function (e) { self.err = e.message; }).finally(function () { self.saving = false; });
            },
            toggle: function (r, on) {
                var self = this;
                P.postJson('/Outbound/Orders/Rules/Enable/' + r.id, { enabled: on }).then(function () {
                    r.enabled = on; oms.toast((on ? 'เปิด ' : 'ปิด ') + r.name + ' แล้ว');
                    self.load(); if (self.open && self.rec && self.rec.id === r.id && !self.dirty()) self.fetchRec(r.id);
                }).catch(function (e) { r.enabled = !on; oms.toast(e.message); self.load(); });
            },
            critBody: function () {
                var h = this.rec.head, c = h.crit, within = h.scheduleType === 'cutoff' ? Number(h.beforeMin) : c.shipWithin ? Number(c.shipWithin) : null;
                return {
                    ownerId: h.ownerId || null, channel: c.channel || null, carrier: c.carrier || null, shopId: c.shopId || null, province: c.province || null,
                    shipByUntil: within ? new Date(Date.now() + within * 60000).toISOString() : null, overdueOnly: !!c.overdueOnly, orderType: c.orderType || null,
                    sku: c.sku || null, minPriority: c.minPriority ? Number(c.minPriority) : null, order: h.order, fullMode: h.fullMode, fullOnly: h.fullMode === 'full'
                };
            },
            preview: function () {
                var self = this;
                self.busy = true;
                P.postJson('/Outbound/Orders/BatchPreview', self.critBody()).then(function (j) {
                    oms.ask({ title: 'ถ้ารันตอนนี้: ' + j.orders.toLocaleString() + ' ออเดอร์', message: 'ได้ครบ ' + j.full + ' · ได้บางส่วน ' + j.partial + ' · สต็อกไม่พอ ' + j.none + '\nคำนวณจากสต็อกว่างตอนนี้ ยังไม่ได้จัดสรรจริง', ok: 'รับทราบ', cancel: 'ปิด' });
                }).catch(function (e) { oms.toast(e.message); }).finally(function () { self.busy = false; });
            },
            runNow: function () {
                var self = this, h = self.rec.head;
                if (self.dirty()) { oms.toast('บันทึกก่อน แล้วค่อยรัน'); return; }
                self.busy = true;
                P.postJson('/Outbound/Orders/Rules/RunNow/' + h.id, {}).then(function (j) {
                    if (window.wmsRunPill) wmsRunPill.kick();
                    oms.toast(j.no + ' · ' + j.total + ' ออเดอร์ เข้าคิวแล้ว', { href: '/Outbound/Orders/Rounds?id=' + j.id, link: 'ดูรอบนี้' });
                    return self.fetchRec(h.id);
                }).catch(function (e) { oms.toast(e.message); }).finally(function () { self.busy = false; });
            },
            tabs: function () { return ['ทั่วไป', 'ตารางเวลา', 'เงื่อนไขเลือกออเดอร์', 'ลำดับ + สต็อกไม่พอ', 'ประวัติรอบ']; },
            subText: function () {
                var h = this.rec && this.rec.head; if (!h) return '';
                var o = (cfg.owners || []).filter(function (x) { return x.id.toLowerCase() === String(h.ownerId || '').toLowerCase(); })[0];
                return (o ? 'Storer ' + o.code + ' · ' + o.name : 'ทุก Storer') + ' · คลัง ' + (cfg.wh || '');
            },
            // Same rules as the server's NextRun (Thai local time = browser time here).
            nextRuns: function () {
                var h = this.rec && this.rec.head; if (!h || h.mode !== 'schedule') return [];
                var out = [], now = new Date(), d, i;
                if (h.scheduleType === 'times') {
                    var ts = h.times.map(mins).filter(function (m) { return m != null; }).sort(function (a, b) { return a - b; });
                    for (i = 0; i < 2 && out.length < 5; i++) ts.forEach(function (m) { d = new Date(now); d.setDate(d.getDate() + i); d.setHours(Math.floor(m / 60), m % 60, 0, 0); if (d > now && out.length < 5) out.push((i ? 'พรุ่งนี้ ' : '') + hhmm(d)); });
                    return out;
                }
                var step = h.scheduleType === 'cutoff' ? 10 : Number(h.every) || 30, from = h.scheduleType === 'cutoff' ? 0 : mins(h.from) || 0, to = h.scheduleType === 'cutoff' ? 1440 : mins(h.to) || 1440;
                d = new Date(now); d.setSeconds(0, 0);
                for (i = 0; i < 3000 && out.length < 5; i++) {
                    d = new Date(d.getTime() + 60000);
                    var m = d.getHours() * 60 + d.getMinutes();
                    if (m >= from && m <= to && (m - from) % step === 0) out.push((d.getDate() !== now.getDate() ? 'พรุ่งนี้ ' : '') + hhmm(d));
                }
                return out;
            },
            addTime: function () { var t = this.newTime; if (/^\d\d:\d\d$/.test(t) && this.rec.head.times.indexOf(t) < 0) { this.rec.head.times.push(t); this.rec.head.times.sort(); } this.newTime = ''; },
            delTime: function (t) { this.rec.head.times = this.rec.head.times.filter(function (x) { return x !== t; }); }
        });
    };
})();
