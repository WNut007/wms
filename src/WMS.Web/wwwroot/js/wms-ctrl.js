// Control Room (ADR-021 v2): dark control-room page. Data: ControlRoomController (Scene / Live / Search / Bin).
// Left: space utilisation + fill bands + docks now + alerts. Centre: 3D. Right: zones / dock board / equipment.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var nf = new Intl.NumberFormat('th-TH', { maximumFractionDigits: 1 });
    function when3d(fn) { if (window.wms3d) fn(); else window.addEventListener('wms3d:ready', fn, { once: true }); }
    function utc(s) { return s ? new Date(/Z$|[+-]\d\d:?\d\d$/.test(s) ? s : s + 'Z') : null; }
    var EQ = { Camera: ['กล้อง', 'ti-device-cctv'], TempSensor: ['อุณหภูมิ', 'ti-temperature'], HumiditySensor: ['ความชื้น', 'ti-droplet'], Forklift: ['โฟล์คลิฟท์', 'ti-forklift'], Tag: ['การ์ด', 'ti-id-badge-2'] };
    var ST = { ok: ['ปกติ', 'var(--ok)'], warn: ['เฝ้าระวัง', 'var(--warn)'], error: ['เกินเกณฑ์', 'var(--bad)'], offline: ['ขาดการติดต่อ', 'var(--mute)'], maint: ['ซ่อมบำรุง', 'var(--warn)'] };
    window.ctrlRoom = function (cfg) {
        var view = null; // Three.js objects stay outside Alpine's proxy
        return {
            cfg: cfg, tab: 'wh', theme: 'dark', clock: '',
            q: '', owner: '', band: 'all', zone: '', counts: {}, locs: [], zones: [], docks: [], equip: [], mid: 50, high: 90,
            sugg: [], sel: 0, found: '', foundIds: null, tip: null, bin: null, binBusy: false, pop: null, spinning: false,
            busy: false, loaded: false, err: '', lvls: [], lv: 'all',
            drag: 'rotate', speed: +(localStorage.getItem('wms.cr.speed') || 1), labels: localStorage.getItem('wms.cr.lbl') !== '0',
            showL: localStorage.getItem('wms.cr.l') !== '0', showR: localStorage.getItem('wms.cr.r') !== '0',
            BANDS: [['empty', 'ว่าง'], ['low', 'มีของบางส่วน'], ['mid', 'ใกล้เต็ม'], ['high', 'เต็ม / เกิน'], ['blocked', 'งดใช้ / ซ่อม']],
            get view() { return view; },
            init: function () {
                var self = this;
                self.theme = self.appDark() ? 'dark' : 'light';
                // follow the app theme picker (profile menu): <html data-theme> changes -> recolour panels (CSS vars) + the 3D scene
                new MutationObserver(function () { self.setTheme(self.appDark() ? 'dark' : 'light'); }).observe(document.documentElement, { attributes: true, attributeFilter: ['data-theme'] });
                self.$watch('tab', function (t) { if (!view || !self.loaded) return; if (t === 'docks') view.docksView(); else view.reset(); });
                P.keys = [['Control Room', [['/', 'ไปช่องค้นหา'], ['↑ / ↓ + Enter', 'เลือกผลค้นหา'], ['1 / 2 / 3', 'คลัง 3D / Dock / อุปกรณ์'], ['R', 'มุมมองเริ่มต้น'], ['T', 'มุมบน'], ['O', 'หมุนรอบ / หยุด'], ['V / H', 'ลาก = หมุน / เลื่อน'], [', / .', 'ช้าลง / เร็วขึ้น'], ['L', 'ป้ายชื่อ เปิด/ปิด'], ['F', 'เต็มจอ'], ['[ / ]', 'ซ่อน / เปิดแผงซ้าย / ขวา'], ['\\', 'โชว์ 3D เต็มพื้นที่'], ['Esc', 'ปิดแผง / ล้างการค้นหา']]],
                          ['เมาส์', [['ลากซ้าย', 'หมุนมุมมอง'], ['ลากขวา', 'เลื่อน'], ['ลูกกลิ้ง', 'ซูม'], ['คลิกช่อง / รถ / กล้อง', 'ดูรายละเอียด']]]];
                var tickClock = function () { self.clock = new Date().toLocaleTimeString('th-TH', { hour: '2-digit', minute: '2-digit', second: '2-digit' }); };
                tickClock(); setInterval(tickClock, 1000);
                when3d(function () {
                    view = window.wms3d.create(self.$refs.view, {
                        theme: self.theme, palette: self.palette(),
                        onPick: function (L) { if (L) { self.pop = null; view.flyTo([L.id], self.cover()); self.openBin(L); } },
                        onHover: function (L, x, y, d, e) {
                            self.tip = L ? { x: x, y: y, t: L.c, s: self.tipText(L) } : d ? { x: x, y: y, t: d.code, s: self.dockText(d) } : e ? { x: x, y: y, t: e.code, s: self.eqText(e) } : null;
                        },
                        onDock: function (d) { self.tab = 'docks'; self.pop = { kind: 'dock', d: self.docks.filter(function (x) { return x.id === d.id; })[0] || d }; },
                        onEquip: function (e) { self.showEquip(e); },
                    });
                    view.setSpeed(self.speed); view.setLabels(self.labels);
                    self.loadScene(false);
                });
                setInterval(function () { self.live(); }, 30000);
            },
            // ---------- formatting ----------
            color: function (k) { return window.wms3d ? window.wms3d.FILL[k] : '#ccc'; },
            key: function (L) { return window.wms3d.fillKey(L, this.mid, this.high); },
            band5: function (k) { return k === 'over' ? 'high' : k === 'unknown' ? 'low' : k; },
            fmt: function (v) { return v == null ? '—' : nf.format(v); },
            pct: function (a, b) { return b ? Math.round(a * 1000 / b) / 10 : 0; },
            fillText: function (f) { return f == null ? 'ไม่ทราบความจุ' : nf.format(Math.round(f)) + '%'; },
            tipText: function (t) { var k = this.key(t); return (t.k ? t.k + ' SKU · ' + this.fmt(t.q) : 'ว่าง') + (k === 'blocked' ? ' · งดใช้' : t.f != null && +t.q > 0 ? ' · ' + Math.round(t.f) + '%' : ''); },
            dockColor: function (s) { return window.wms3d ? window.wms3d.DOCK[s] : '#888'; },
            dockTh: function (s) { return window.wms3d ? window.wms3d.DOCK_TH[s] : s; },
            dockText: function (d) { return this.dockTh(d.state) + (d.carrier ? ' · ' + d.carrier : '') + (d.plate ? ' · ' + d.plate : ''); },
            eqIcon: function (e) { return EQ[e.type] ? EQ[e.type][1] : window.WMS_EQ ? window.WMS_EQ.of(e.type).icon : 'ti-box'; },
            eqKind: function (e) { return EQ[e.type] ? EQ[e.type][0] : window.WMS_EQ ? window.WMS_EQ.of(e.type).name.split(' (')[0] : e.type; },
            // right panel groups by what the type is (wms-eqtypes.js), so any new type from the master lands in a group
            EQG: [['กล้อง IP', 'camera'], ['เซนเซอร์', 'sensor'], ['รถ · คน · การ์ดติดตาม', 'mobile'], ['สถานี · เครื่องจักร', 'fixed']],
            eqIn: function (k) { return this.equip.filter(function (e) { return (window.WMS_EQ ? window.WMS_EQ.of(e.type).kind : 'fixed') === k; }); },
            stText: function (s) { return (ST[s] || [s])[0]; }, stColor: function (s) { return (ST[s] || ['', 'var(--mute)'])[1]; },
            eqText: function (e) {
                if (e.type === 'TempSensor' || e.type === 'HumiditySensor') return (e.value == null ? '—' : this.fmt(e.value) + ' ' + (e.unit || '')) + ' · ' + this.stText(e.state);
                return this.eqKind(e) + ' · ' + this.stText(e.state);
            },
            ago: function (s) { var d = utc(s); if (!d) return 'ยังไม่เคยส่งข้อมูล'; var m = Math.round((Date.now() - d) / 60000); return m < 1 ? 'เมื่อสักครู่' : m < 60 ? m + ' นาทีที่แล้ว' : Math.round(m / 60) + ' ชม.ที่แล้ว'; },
            hm: function (s) { var d = utc(s); return d ? d.toLocaleTimeString('th-TH', { hour: '2-digit', minute: '2-digit' }) : '—'; },
            cutText: function (s) {
                var d = utc(s); if (!d) return '';
                var m = Math.round((d - Date.now()) / 60000);
                return m < 0 ? 'เลย cut-off ' + (-m) + ' นาที' : 'cut-off อีก ' + (m >= 60 ? Math.floor(m / 60) + ' ชม. ' : '') + (m % 60) + ' นาที';
            },
            // ---------- KPIs ----------
            used: function () { return this.locs.filter(function (L) { return +L.q > 0; }).length; },
            avgFill: function () {
                var a = this.locs.filter(function (L) { return +L.q > 0 && L.f != null; });
                return a.length ? Math.round(a.reduce(function (s, L) { return s + Math.min(100, +L.f); }, 0) / a.length) : null;
            },
            docksBusy: function () { return this.docks.filter(function (d) { return d.state !== 'Free' && d.state !== 'Blocked'; }).length; },
            docksBy: function (s) { return this.docks.filter(function (d) { return d.state === s; }).length; },
            alerts: function () { return this.equip.filter(function (e) { return e.state === 'error' || e.state === 'warn' || e.state === 'offline'; }).sort(function (a, b) { return (a.state === 'error' ? 0 : a.state === 'warn' ? 1 : 2) - (b.state === 'error' ? 0 : b.state === 'warn' ? 1 : 2); }); },
            eqOf: function (kinds) { return this.equip.filter(function (e) { return kinds.indexOf(e.type) >= 0; }); },
            zoneRows: function () {
                var self = this;
                return self.zones.map(function (z) {
                    var ls = self.locs.filter(function (L) { return L.z === z.id; }), u = ls.filter(function (L) { return +L.q > 0; }).length;
                    return { id: z.id, code: z.code, name: z.name, color: z.color || '#8f88d6', n: ls.length, used: u, free: ls.length - u, pct: self.pct(u, ls.length) };
                }).filter(function (z) { return z.n > 0; }).sort(function (a, b) { return b.pct - a.pct; });
            },
            // ---------- data ----------
            loadScene: function (keepView) {
                var self = this; self.err = '';
                var url = '/ControlRoom/Scene' + (self.owner ? '?owner=' + self.owner : '');
                P.slow(P.getJson(url).then(function (d) {
                    self.mid = d.layout.mid; self.high = d.layout.high;
                    self.locs = d.locs; self.zones = d.zones || []; self.docks = d.docks || []; self.equip = d.equipment || []; self.loaded = true;
                    var c = { all: d.locs.length, empty: 0, low: 0, mid: 0, high: 0, blocked: 0 };
                    d.locs.forEach(function (L) { c[self.band5(self.key(L))]++; });
                    self.counts = c;
                    view.setScene(d, function (L) { return self.color(self.key(L)); });
                    var lv = P.levelsLoad ? P.levelsLoad(self.cfg.wh) : null; self.lvls = lv && lv.length > 1 ? lv : [];
                    view.setLevels(self.lvls, self.lv);
                    if (!keepView) view.reset(true);
                    self.applyHighlight();
                    if (self.bin) self.openBin({ id: self.bin.id }, true);
                    var eq = new URLSearchParams(location.search).get('equip');
                    if (eq && !keepView) { var e = self.equip.filter(function (x) { return x.id === eq; })[0]; if (e) { self.tab = 'equip'; self.showEquip(e); } }
                }).catch(function (e) { self.err = e.message; self.loaded = true; }), function (b) { self.busy = b; });
            },
            goLevel: function (c) { this.lv = c; this.pop = null; if (view) view.viewLevel(c); },
            live: function () {
                var self = this; if (!view || !self.loaded) return;
                P.getJson('/ControlRoom/Live').then(function (d) {
                    self.docks = d.docks; self.equip = d.equipment; view.setDocks(d.docks); view.setEquipment(d.equipment);
                    if (self.pop && self.pop.kind === 'dock') self.pop.d = d.docks.filter(function (x) { return x.id === self.pop.d.id; })[0] || self.pop.d;
                }).catch(function () { });
            },
            appDark: function () { return getComputedStyle(document.documentElement).colorScheme === 'dark'; },
            palette: function () {   // 3D colours derived from the app theme's CSS variables
                var cs = getComputedStyle(document.documentElement), v = function (n) { return cs.getPropertyValue(n).trim(); }, dark = this.appDark();
                var mix = function (a, b, t) { var A = parseInt(a.slice(1), 16), B = parseInt(b.slice(1), 16), c = function (sh) { return Math.round(((A >> sh) & 255) * (1 - t) + ((B >> sh) & 255) * t); };
                    return (c(16) << 16) | (c(8) << 8) | c(0); };
                var surf = v('--surface-3') || '#e9edf2', bg = v('--bg') || '#eef1f4', acc = v('--accent') || '#0a7cc4', tx = v('--text') || '#1c2530';
                return { floor: mix(surf, tx, dark ? 0.06 : 0.08), yard: mix(bg, tx, dark ? 0.02 : 0.2), line: mix(surf, tx, 0.18), dim: mix(surf, tx, 0.1),
                    roofEdge: parseInt(acc.slice(1), 16), edge: parseInt(acc.slice(1), 16), text: tx, textBg: dark ? 'rgba(14,17,22,.88)' : 'rgba(255,255,255,.92)' };
            },
            setTheme: function (t) { this.theme = t; if (view) view.setTheme(t, this.palette()); },
            setBand: function (k) { this.band = this.band === k ? 'all' : k; this.zone = ''; this.found = ''; this.foundIds = null; this.applyHighlight(true); },
            setZone: function (id) { this.zone = this.zone === id ? '' : id; this.band = 'all'; this.found = ''; this.foundIds = null; this.applyHighlight(true); },
            applyHighlight: function (fly) {
                var self = this, ids = null;
                if (self.foundIds) ids = self.foundIds;
                else if (self.zone) ids = self.locs.filter(function (L) { return L.z === self.zone; }).map(function (L) { return L.id; });
                else if (self.band !== 'all') ids = self.locs.filter(function (L) { return self.band5(self.key(L)) === self.band; }).map(function (L) { return L.id; });
                view.highlight(ids && ids.length ? ids : (ids ? ['none'] : null));
                if (fly && ids && ids.length) view.flyTo(ids); else if (fly) view.reset();
            },
            focusDock: function (d) { this.pop = { kind: 'dock', d: d }; },
            showEquip: function (e) {
                this.pop = { kind: 'eq', e: e };
                if (e.x != null) view.flyToPoint(e.x, e.y, e.type === 'Camera' ? (e.z || 6) * 0.5 : 1);
            },
            // ---------- search ----------
            suggest: function () {
                var self = this, q = (self.q || '').trim();
                if (q.length < 2) { self.sugg = []; return; }
                P.getJson('/ControlRoom/Search?q=' + encodeURIComponent(q) + (self.owner ? '&owner=' + self.owner : '')).then(function (r) { self.sugg = r; self.sel = 0; });
            },
            move: function (d) { if (this.sugg.length) this.sel = (this.sel + d + this.sugg.length) % this.sugg.length; },
            choose: function (i) {
                var h = this.sugg[i]; if (!h) { this.suggest(); return; }
                this.sugg = []; this.band = 'all'; this.zone = ''; this.tab = 'wh';
                var known = {}; this.locs.forEach(function (L) { known[L.id] = 1; });
                var ids = h.locationIds.filter(function (id) { return known[id]; });
                if (!ids.length) { oms.toast(h.code + ' ยังไม่มีพิกัด 3D' + (h.kind === 'sku' ? ' หรือไม่มีสต็อก' : '')); return; }
                this.foundIds = ids;
                this.found = (h.kind === 'loc' ? 'โลเคชัน ' : 'SKU ') + h.code + (ids.length > 1 ? ' · ' + ids.length + ' ช่อง' : '');
                this.applyHighlight(ids.length > 1);
                if (ids.length === 1) { view.flyTo(ids, this.cover()); this.openBin({ id: ids[0] }); }
            },
            clearFind: function () { this.found = ''; this.foundIds = null; this.q = ''; this.applyHighlight(true); },
            openBin: function (L, quiet) {
                var self = this; if (!quiet) self.binBusy = true;
                P.getJson('/ControlRoom/Bin/' + L.id + (self.owner ? '?owner=' + self.owner : '')).then(function (b) { self.bin = b; self.binBusy = false; })
                    .catch(function (e) { self.binBusy = false; oms.toast(e.message); });
            },
            binKey: function () { var b = this.bin; return this.key({ st: b.status, q: b.rows.reduce(function (s, r) { return s + r.onHand; }, 0), f: b.fill }); },
            closeBin: function () { this.bin = null; },
            cover: function () { var r = this.$refs.view.getBoundingClientRect(), hid = r.right - Math.max(0, window.innerWidth - 720); return hid > 0 ? Math.min(0.8, hid / r.width) : 0; },
            // side panels collapse to a slim rail so the 3D gets the room; the canvas follows via its ResizeObserver
            toggleL: function () { this.showL = !this.showL; localStorage.setItem('wms.cr.l', this.showL ? '1' : '0'); this.refit(); },
            toggleR: function () { this.showR = !this.showR; localStorage.setItem('wms.cr.r', this.showR ? '1' : '0'); this.refit(); },
            focusView: function () { var on = !(this.showL || this.showR); this.showL = this.showR = on; localStorage.setItem('wms.cr.l', on ? '1' : '0'); localStorage.setItem('wms.cr.r', on ? '1' : '0'); this.refit(); },
            refit: function () { var self = this; if (!view || self.pop || self.bin || self.found) return; setTimeout(function () { if (self.tab === 'docks') view.docksView(); else view.reset(); }, 230); },
            // ---------- view control bar: drag mode, orbit play/pause + speed knob, labels ----------
            setDrag: function (m) { this.drag = m; if (view) view.setDragMode(m); },
            setSpeed: function (v) { this.speed = Math.round(Math.min(10, Math.max(0.5, v)) * 10) / 10; localStorage.setItem('wms.cr.speed', this.speed); if (view) view.setSpeed(this.speed); },
            setLabelsOn: function (on) { this.labels = on; localStorage.setItem('wms.cr.lbl', on ? '1' : '0'); if (view) view.setLabels(on); },
            knobT: function () { return Math.log(this.speed / 0.5) / Math.log(20); },          // 0.5x..10x on a log dial
            knobPt: function (t, r) { var a = (225 - t * 270) * Math.PI / 180; return [18 + Math.cos(a) * r, 18 - Math.sin(a) * r]; },
            knobArc: function () { var t = this.knobT(), p = this.knobPt(t, 13); return 'M9.5 28.5 A13 13 0 ' + (t > 2 / 3 ? 1 : 0) + ' 1 ' + p[0].toFixed(2) + ' ' + p[1].toFixed(2); },
            knobTip: function () { return this.knobPt(this.knobT(), 6.5); },
            knobDown: function (ev) {
                var self = this, y0 = ev.clientY, s0 = self.speed; ev.preventDefault();
                var mv = function (e) { self.setSpeed(s0 * Math.pow(20, (y0 - e.clientY) / 160)); };
                var up = function () { window.removeEventListener('pointermove', mv); window.removeEventListener('pointerup', up); };
                window.addEventListener('pointermove', mv); window.addEventListener('pointerup', up);
            },
            spin: function () { this.spinning = !this.spinning; view.spin(this.spinning); },
            fullscreen: function () { var el = this.$refs.root; if (document.fullscreenElement) document.exitFullscreen(); else if (el.requestFullscreen) el.requestFullscreen(); },
            keys: function (e) {
                var tag = (e.target.tagName || '').toLowerCase(), typing = tag === 'input' || tag === 'select' || tag === 'textarea';
                if (e.key === 'Escape') { if (this.bin) { this.bin = null; return; } if (this.pop) { this.pop = null; return; } if (this.found) { this.clearFind(); return; } }
                if (typing || e.ctrlKey || e.metaKey || e.altKey || !view) return;
                if (e.key === '/') { e.preventDefault(); this.$refs.q.focus(); }
                else if (e.key === 'r' || e.key === 'R') view.reset();
                else if (e.key === 't' || e.key === 'T') view.top();
                else if (e.key === 'o' || e.key === 'O') this.spin();
                else if (e.key === 'v' || e.key === 'V') this.setDrag('rotate'); else if (e.key === 'h' || e.key === 'H') this.setDrag('pan');
                else if (e.key === 'l' || e.key === 'L') this.setLabelsOn(!this.labels);
                else if (e.key === ',') this.setSpeed(this.speed * 0.8); else if (e.key === '.') this.setSpeed(this.speed * 1.25);
                else if (e.key === 'f' || e.key === 'F') this.fullscreen();
                else if (e.key === '[') this.toggleL(); else if (e.key === ']') this.toggleR(); else if (e.key === '\\') this.focusView();
                else if (e.key === '1') this.tab = 'wh'; else if (e.key === '2') this.tab = 'docks'; else if (e.key === '3') this.tab = 'equip';
            },
        };
    };
})();
