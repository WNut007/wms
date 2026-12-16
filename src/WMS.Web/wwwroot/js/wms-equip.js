// Equipment registry (master.Equipment): forklifts, IP cameras, temperature / humidity sensors, scanners, printers,
// scales, tracking cards. Data + save: MasterEquipmentController. Floor plan for the position preview: /Site/Floor/Data.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var nf = new Intl.NumberFormat('th-TH', { maximumFractionDigits: 2 });
    var TYPES = [['Forklift', 'โฟล์คลิฟท์', 'ti-forklift'], ['ReachTruck', 'รถรีชทรัค', 'ti-forklift'], ['PalletJack', 'แฮนด์ลิฟท์ / Pallet jack', 'ti-shopping-cart'],
        ['Camera', 'กล้อง IP', 'ti-device-cctv'], ['TempSensor', 'เซนเซอร์อุณหภูมิ', 'ti-temperature'], ['HumiditySensor', 'เซนเซอร์ความชื้น', 'ti-droplet'],
        ['Scanner', 'เครื่องสแกน', 'ti-scan'], ['Printer', 'เครื่องพิมพ์ฉลาก', 'ti-printer'], ['Scale', 'ตาชั่ง', 'ti-scale'], ['Tag', 'การ์ด / แท็กติดตาม (คน)', 'ti-id-badge-2'], ['Other', 'อื่น ๆ', 'ti-box']];
    var STS = [['Active', 'ใช้งาน'], ['Maintenance', 'ซ่อมบำรุง'], ['Retired', 'เลิกใช้']];
    var STATE = { ok: ['ปกติ', 'ok'], warn: ['เฝ้าระวัง', 'warn'], error: ['เกินเกณฑ์', 'error'], offline: ['ขาดการติดต่อ', 'mute'], maint: ['ซ่อมบำรุง', 'warn'] };
    var pick = function (a, v, k) { var x = a.filter(function (o) { return o[0] === v; })[0]; return x ? x[k || 1] : v; };
    function utc(s) { return s ? new Date(/Z$|[+-]\d\d:?\d\d$/.test(s) ? s : s + 'Z') : null; }
    function ago(s) {
        var d = utc(s); if (!d) return 'ยังไม่เคยส่งข้อมูล';
        var m = Math.round((Date.now() - d) / 60000);
        return m < 1 ? 'เมื่อสักครู่' : m < 60 ? m + ' นาทีที่แล้ว' : m < 1440 ? Math.round(m / 60) + ' ชม.ที่แล้ว' : Math.round(m / 1440) + ' วันที่แล้ว';
    }
    window.equipPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.equip.full', dataUrl: '/Master/Equipment/Data', getUrl: '/Master/Equipment/Get/', histUrl: '', saveUrl: '/Master/Equipment/Save', histTab: -1 });
        return Object.assign(base, {
            cfg: cfg, stage: 'all', type: '', counts: {}, FILTERS: ['q', 'type'], TYPES: TYPES, STS: STS, plan: null,
            init: function () {
                var self = this;
                P.keys = [['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิด'], ['N', 'เพิ่มอุปกรณ์']]], ['แผง', [['F11', 'เต็มจอ ↔ แผงข้าง'], ['Alt+↑ / Alt+↓', 'ก่อนหน้า / ถัดไป'], ['Ctrl+S', 'บันทึก'], ['Esc', 'ปิด']]]];
                P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.code } : null; };
                P.getJson('/Site/Floor/Data').then(function (d) { self.plan = d; }).catch(function () { });
                self.load().then(function () { var id = new URLSearchParams(location.search).get('id'); if (id) self.fetchRec(id); });
            },
            params: function () { var p = { tab: this.stage }; if (this.q) p.q = this.q; if (this.type) p.type = this.type; return p; },
            setTab: function (k) { this.stage = k; this.search(); },
            typeText: function (t) { return pick(TYPES, t); }, typeIcon: function (t) { return pick(TYPES, t, 2); },
            stText: function (s) { return pick(STS, s); },
            stateText: function (s) { return (STATE[s] || [s])[0]; }, stateChip: function (s) { return (STATE[s] || ['', 'mute'])[1]; },
            ago: ago, fmt: function (v) { return v == null || v === '' ? '—' : nf.format(v); },
            reading: function (r) {
                if (r.sensor) return r.value == null ? '—' : nf.format(r.value) + ' ' + (r.unit || '');
                if (r.moving) return r.lastX == null ? (r.tag ? 'ยังไม่มีตำแหน่ง' : 'ยังไม่ผูกการ์ด') : 'X ' + nf.format(r.lastX) + ' · Y ' + nf.format(r.lastY);
                if (r.type === 'Camera') return r.nvr ? 'NVR ช่อง ' + r.nvr : (r.ip || '—');
                return r.ip || '—';
            },
            fromServer: function (j) { return j; },
            payload: function () {
                var h = this.rec ? this.rec.head : {}, n = function (v) { return v === '' || v == null ? null : Number(v); };
                return { type: h.type, code: h.code, name: h.name, zoneId: h.zoneId || null, x: n(h.x), y: n(h.y), z: n(h.z), rot: Number(h.rot) || 0,
                    brand: h.brand, model: h.model, serial: h.serial, ip: h.ip, stream: h.stream, nvr: h.nvr, tag: h.tag, unit: h.unit,
                    min: n(h.min), max: n(h.max), warn: n(h.warn), status: h.status, maintDue: h.maintDue || null, notes: h.notes };
            },
            loadHistory: function () { }, afterOpen: function () { },
            tabs: function () {
                var h = this.rec ? this.rec.head : {}, t = ['อุปกรณ์', 'ตำแหน่งบนผัง', 'การเชื่อมต่อ'];
                if (h.type === 'TempSensor' || h.type === 'HumiditySensor') t.push('ค่าที่วัด + เกณฑ์');
                else if (h.tag || ['Forklift', 'ReachTruck', 'PalletJack', 'Tag'].indexOf(h.type) >= 0) t.push('เส้นทางล่าสุด');
                return t;
            },
            isSensor: function () { var t = this.rec && this.rec.head.type; return t === 'TempSensor' || t === 'HumiditySensor'; },
            setType: function (t) {
                var h = this.rec.head; h.type = t;
                if (t === 'TempSensor' && !h.unit) { h.unit = '°C'; } if (t === 'HumiditySensor' && !h.unit) { h.unit = '%RH'; }
            },
            validate: function () {
                var e = {}, h = this.rec.head;
                if (!(h.code || '').trim()) e.code = 1; if (!(h.name || '').trim()) e.name = 1; if (h.type === 'Camera' && !h.zoneId) e.zoneId = 1;
                this.errs = e; return !Object.keys(e).length;
            },
            firstBadTab: function () { return 0; },
            save: function () {
                var self = this;
                if (!this.validate()) { this.err = this.errs.zoneId ? 'กล้องต้องเลือกโซน (โซน → รหัสกล้อง)' : 'ใส่รหัสและชื่ออุปกรณ์'; this.goTab(0); return; }
                if (this.saving) return;
                var b = this.payload(); b.id = this.rec.id || null;
                this.err = ''; this.saving = true;
                P.postJson('/Master/Equipment/Save', b).then(function (r) {
                    self.saving = false; oms.toast('บันทึก ' + (self.rec.head.code || '').toUpperCase() + ' แล้ว');
                    self.isNew = false; self.orig = JSON.stringify(self.payload());
                    self.load().then(function () { self.fetchRec(r.id); });
                }).catch(function (e) { self.saving = false; self.err = e.message; });
            },
            add: function () {
                this.startNew({ id: null, head: { type: 'Forklift', code: '', name: '', zoneId: '', x: null, y: null, z: null, rot: 0, brand: '', model: '', serial: '', ip: '', stream: '', nvr: '', tag: '', unit: '', min: null, max: null, warn: null, status: 'Active', maintDue: null, notes: '', state: 'ok' }, readings: [] });
            },
            // ---- small top-view plan (SVG) with this device + the trail ----
            planView: function () {
                var p = this.plan; if (!p) return { w: 60, l: 40, zones: [], els: [], runs: [] };
                return { w: +p.layout.width, l: +p.layout.length, zones: (p.zones || []).filter(function (z) { return z.w != null; }), els: p.elements || [], runs: p.runs || [] };
            },
            runRect: function (r) { var a = (90 - r.dir) * Math.PI / 180; var dx = Math.cos(a), dy = Math.sin(a); return { x1: +r.x, y1: +r.y, x2: +r.x + dx * r.len, y2: +r.y + dy * r.len, d: +r.depth }; },
            trail: function () {
                var r = this.rec; if (!r || !r.readings) return '';
                return r.readings.filter(function (x) { return x.x != null; }).slice().reverse().map(function (x) { return x.x + ',' + x.y; }).join(' ');
            },
            here: function () {
                var h = this.rec && this.rec.head; if (!h) return null;
                if (h.lastX != null) return { x: +h.lastX, y: +h.lastY, live: true };
                if (h.x != null && h.y != null && h.x !== '' && h.y !== '') return { x: +h.x, y: +h.y, live: false };
                return null;
            },
            pickXY: function (ev) {
                var svg = ev.currentTarget, pt = svg.createSVGPoint(); pt.x = ev.clientX; pt.y = ev.clientY;
                var q = pt.matrixTransform(svg.getScreenCTM().inverse()), v = this.planView();
                this.rec.head.x = Math.round(q.x * 10) / 10; this.rec.head.y = Math.round((v.l - q.y) * 10) / 10;
            },
            // ---- sensor chart: last 24 h, min / max bands ----
            chart: function () {
                var r = this.rec, h = r ? r.head : null; if (!r || !h) return null;
                var pts = (r.readings || []).filter(function (x) { return x.v != null; }).slice().reverse();
                if (!pts.length) return null;
                var t0 = utc(pts[0].at).getTime(), t1 = utc(pts[pts.length - 1].at).getTime() || t0 + 1;
                var vals = pts.map(function (x) { return +x.v; }); if (h.min != null) vals.push(+h.min); if (h.max != null) vals.push(+h.max);
                var lo = Math.min.apply(null, vals) - 1, hi = Math.max.apply(null, vals) + 1, W = 640, H = 180;
                var X = function (t) { return 40 + (t - t0) / Math.max(1, t1 - t0) * (W - 50); }, Y = function (v) { return 10 + (hi - v) / (hi - lo) * (H - 30); };
                return { W: W, H: H, line: pts.map(function (x) { return X(utc(x.at).getTime()).toFixed(1) + ',' + Y(+x.v).toFixed(1); }).join(' '),
                    min: h.min != null ? Y(+h.min) : null, max: h.max != null ? Y(+h.max) : null, lo: lo, hi: hi,
                    ticks: [lo + 1, (lo + hi) / 2, hi - 1].map(function (v) { return { y: Y(v), t: nf.format(Math.round(v * 10) / 10) }; }),
                    from: utc(pts[0].at), to: utc(pts[pts.length - 1].at) };
            },
            // SVG markup is built as a string: <template> inside <svg> is parsed as an SVG element, so x-for / x-if can't run there
            planSvg: function () {
                var v = this.planView(), L = v.l, self = this, o = [], esc = function (t) { return String(t == null ? '' : t).replace(/[&<>"]/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]; }); };
                o.push('<rect x="0" y="0" width="' + v.w + '" height="' + L + '" fill="#fff" stroke="#9aa3b2" stroke-width=".25"/>');
                v.zones.forEach(function (z) { var c = esc(z.color || '#8f88d6'); o.push('<rect x="' + z.x + '" y="' + (L - z.y - z.l) + '" width="' + z.w + '" height="' + z.l + '" fill="' + c + '" fill-opacity=".12" stroke="' + c + '" stroke-width=".15"/><text x="' + (+z.x + .5) + '" y="' + (L - z.y - z.l + 1.6) + '" font-size="1.3" fill="' + c + '" font-weight="700">' + esc(z.code) + '</text>'); });
                v.runs.forEach(function (r) { var k = self.runRect(r); o.push('<line x1="' + k.x1 + '" y1="' + (L - k.y1) + '" x2="' + k.x2 + '" y2="' + (L - k.y2) + '" stroke="#2f6fd0" stroke-width="' + k.d + '" stroke-opacity=".55"/>'); });
                v.els.forEach(function (e) { var f = e.kind === 'Dock' ? '#35d07f' : e.kind === 'Office' ? '#9fc4e8' : e.kind === 'Column' ? '#6b7385' : 'none';
                    o.push('<rect x="' + e.x + '" y="' + (L - e.y - e.l) + '" width="' + e.w + '" height="' + e.l + '" fill="' + f + '" stroke="' + (e.kind === 'Staging' ? esc(e.color || '#2bb3c0') : 'none') + '" stroke-width=".15" fill-opacity=".7"/>'); });
                var t = this.trail(); if (t) o.push('<polyline points="' + t.split(' ').map(function (p) { var a = p.split(','); return a[0] + ',' + (L - a[1]); }).join(' ') + '" fill="none" stroke="#0a7cc4" stroke-width=".25" stroke-dasharray=".6 .4"/>');
                var h = this.here(); if (h) o.push('<circle cx="' + h.x + '" cy="' + (L - h.y) + '" r="1.2" fill="#0a7cc4" fill-opacity=".2"/><circle cx="' + h.x + '" cy="' + (L - h.y) + '" r=".55" fill="#0a7cc4"/>');
                return o.join('');
            },
            chartSvg: function () {
                var c = this.chart(), self = this; if (!c) return ''; var o = [];
                c.ticks.forEach(function (t) { o.push('<line x1="40" x2="' + (c.W - 10) + '" y1="' + t.y + '" y2="' + t.y + '" stroke="#e3e7ee"/><text x="34" y="' + (t.y + 4) + '" text-anchor="end" font-size="11" fill="#6b7385">' + t.t + '</text>'); });
                [c.max, c.min].forEach(function (y) { if (y != null) o.push('<line x1="40" x2="' + (c.W - 10) + '" y1="' + y + '" y2="' + y + '" stroke="#e5484d" stroke-dasharray="4 3"/>'); });
                o.push('<polyline points="' + c.line + '" fill="none" stroke="#0a7cc4" stroke-width="2"/>');
                o.push('<text x="40" y="' + (c.H - 4) + '" font-size="11" fill="#6b7385">' + self.hm(c.from) + '</text><text x="' + (c.W - 10) + '" y="' + (c.H - 4) + '" text-anchor="end" font-size="11" fill="#6b7385">' + self.hm(c.to) + '</text>');
                return o.join('');
            },
            hm: function (d) { return d ? d.toLocaleTimeString('th-TH', { hour: '2-digit', minute: '2-digit' }) : ''; },
            hmS: function (s) { return this.hm(utc(s)); },
        });
    };
})();
