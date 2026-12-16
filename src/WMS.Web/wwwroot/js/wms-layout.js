// Warehouse layout (ADR-021): rack runs -> auto-create locations + XYZ. Data + save: SiteLayoutController.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var nf = new Intl.NumberFormat('th-TH', { maximumFractionDigits: 2 });
    var DIRS = [[0, '↑ ไปทางเหนือ (Y เพิ่ม)'], [90, '→ ไปทางตะวันออก (X เพิ่ม)'], [180, '↓ ไปทางใต้ (Y ลด)'], [270, '← ไปทางตะวันตก (X ลด)']];
    function when3d(fn) { if (window.wms3d) fn(); else window.addEventListener('wms3d:ready', fn, { once: true }); }
    window.layoutPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.layout.full', dataUrl: '/Site/Layout/Data', getUrl: '/Site/Layout/Get/', histUrl: '', saveUrl: '/Site/Layout/Save', histTab: -1 });
        var mini = null, miniEl = null, scene = null, pvSeq = 0; // Three.js state stays outside Alpine's proxy
        return Object.assign(base, {
            cfg: cfg, stage: 'all', counts: {}, FILTERS: ['q'], DIRS: DIRS,
            pv: { total: 0, first: '', last: '', sample: [], error: '' }, gen: null, genBusy: false, set: null, setBusy: false, setErr: '',
            init: function () {
                var self = this;
                P.keys = [['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิด'], ['N', 'เพิ่มแถวชั้นวาง']]], ['แผง', [['F11', 'เต็มจอ ↔ แผงข้าง'], ['Ctrl+S', 'บันทึก'], ['Esc', 'ปิด'], ['Alt+↑ / ↓', 'แถวก่อนหน้า / ถัดไป']]]];
                P.ctx = function () { return self.open && self.rec ? { rec: 'แถว ' + (self.rec.head.aisle || 'ใหม่') } : null; };
                var u = new URLSearchParams(location.search);
                self.load().then(function () { if (u.get('id')) self.fetchRec(u.get('id')); else if (u.get('new')) self.add(); });
                P.getJson('/ControlRoom/Scene').then(function (d) { scene = d; }).catch(function () { scene = null; });
            },
            params: function () { var p = { tab: this.stage }; if (this.q) p.q = this.q; return p; },
            setTab: function (k) { this.stage = k; this.search(); },
            fmt: function (v) { return v == null ? '—' : nf.format(v); },
            when: function (d) { if (!d) return ''; var t = new Date(d); return t.toLocaleDateString('th-TH', { day: '2-digit', month: 'short' }) + ' ' + t.toTimeString().substring(0, 5); },
            dirArrow: function (d) { return { 0: '↑', 90: '→', 180: '↓', 270: '←' }[d] || ''; },
            rackText: function (r) { return r.rackFrom + '–' + r.rackTo + (r.rackStep === 2 ? ' (ข้าม)' : ''); },
            slotsTotal: function () { return this.rows.reduce(function (s, r) { return s + (r.locations || 0); }, 0); },
            fromServer: function (j) { return { id: j.id, head: j.head, locs: j.locs || [] }; },
            payload: function () {
                var h = this.rec ? this.rec.head : {};
                return { id: this.rec && this.rec.id || null, zoneId: h.zoneId || null, aisle: (h.aisle || '').trim(), name: h.name || '', startX: +h.startX || 0, startY: +h.startY || 0,
                    direction: +h.direction || 0, rackFrom: +h.rackFrom || 1, rackStep: +h.rackStep || 1, rackCount: +h.rackCount || 0, rackWidth: +h.rackWidth || 0,
                    depth: +h.depth || 0, levels: +h.levels || 0, levelHeight: +h.levelHeight || 0, baseZ: +h.baseZ || 0, positions: +h.positions || 0,
                    pattern: (h.pattern || '').trim() || null, active: h.active !== false };
            },
            loadHistory: function () { },
            tabs: function () { var t = ['แถวชั้นวาง', 'ตัวอย่าง 3D']; if (!this.isNew) t.push('โลเคชันที่สร้าง'); return t; },
            sumHead: function () { var h = this.rec.head, z = this.cfg.zones.find(function (x) { return x.id === h.zoneId; }); return [z && 'โซน ' + z.code, (h.rackCount || 0) + ' ตู้', (h.levels || 0) + ' ชั้น', (h.positions || 0) + ' ช่อง/ชั้น'].filter(Boolean).join(' · '); },
            sumPos: function () { var h = this.rec.head; return '(' + this.fmt(h.startX) + ', ' + this.fmt(h.startY) + ') ' + this.dirArrow(+h.direction) + ' · ตู้ ' + this.fmt(h.rackWidth) + ' × ' + this.fmt(h.depth) + ' ม.'; },
            sbarText: function () {
                var h = this.rec.head;
                if (this.isNew) return 'แถวชั้นวางใหม่ · บันทึกแล้วจึงกดสร้างโลเคชัน';
                return h.locations + ' / ' + h.slots + ' โลเคชัน' + (h.withStock ? ' · มีของ ' + h.withStock + ' ช่อง' : '') + (h.generatedAt ? ' · สร้างล่าสุด ' + this.when(h.generatedAt) : '');
            },
            validate: function () { var h = this.rec.head, e = {}; if (!(h.aisle || '').trim()) e.aisle = 1; if (!h.zoneId) e.zoneId = 1; if (!(+h.rackCount > 0)) e.rackCount = 1; this.errs = e; return !Object.keys(e).length; },
            firstBadTab: function () { return 0; },
            afterOpen: function () {
                var self = this;
                self.pv = { total: 0, first: '', last: '', sample: [], error: '' };
                self.$nextTick(function () { self.ensureMini(); self.preview(); });
            },
            ensureMini: function () {
                var el = this.$refs.mini; if (!el) return;
                if (miniEl === el && mini) return;
                if (mini) { try { mini.dispose(); } catch (e) { } }
                miniEl = el; mini = null;
                when3d(function () {
                    mini = window.wms3d.create(el, { keepView: true });
                    var d = scene || { layout: cfg.layout, zones: cfg.zones, locs: [] };
                    mini.setScene({ layout: d.layout, zones: d.zones, locs: d.locs }, function (L) { return window.wms3d.fillColor(L, d.layout.mid || 50, d.layout.high || 90); });
                    mini.reset(true);
                });
            },
            preview: function () {
                var self = this; if (!self.rec) return;
                var seq = ++pvSeq, b = self.payload();
                if (!b.zoneId) b.zoneId = '00000000-0000-0000-0000-000000000000';
                P.postJson('/Site/Layout/Preview', b).then(function (r) {
                    if (seq !== pvSeq) return;
                    if (r.errors && r.errors.length) { self.pv = { total: 0, first: '', last: '', sample: [], error: r.errors[0] }; if (mini) mini.ghost([]); return; }
                    self.pv = { total: r.total, first: r.first, last: r.last, sample: (r.sample || []).filter(function (c) { return c !== r.first && c !== r.last; }), error: '' };
                    self.ensureMini();
                    when3d(function () { if (mini) mini.ghost(r.slots); });
                }).catch(function () { });
            },
            save: function () {
                var self = this;
                if (!this.validate()) { this.err = 'กรอกช่องที่มีกรอบแดงให้ครบ'; this.goTab(0); return; }
                if (this.saving) return;
                this.err = ''; this.saving = true;
                P.postJson('/Site/Layout/Save', this.payload()).then(function (r) {
                    self.saving = false; oms.toast('บันทึกแถว ' + self.rec.head.aisle + ' แล้ว' + (self.isNew ? ' · กดสร้างโลเคชันได้เลย' : ''));
                    self.isNew = false; self.orig = JSON.stringify(self.payload());
                    self.load(r.id).then(function () { self.fetchRec(r.id); });
                }).catch(function (e) { self.saving = false; self.err = e.message; });
            },
            add: function () {
                var self = this, last = self.rows[0], z = self.cfg.zones.find(function (x) { return x.type === 'Storage'; }) || self.cfg.zones[0];
                var next = self.rows.reduce(function (m, r) { var n = parseInt(r.aisle, 10); return isNaN(n) ? m : Math.max(m, n); }, 0) + 1;
                self.guard().then(function (y) {
                    if (!y) return;
                    self.startNew({ id: null, head: {
                        zoneId: z ? z.id : '', aisle: String(next).padStart(2, '0'), name: '', startX: last ? +last.startX + 3.5 : 2, startY: last ? +last.startY : 2, direction: 0,
                        rackFrom: 1, rackStep: 1, rackCount: 10, rackWidth: 2.7, depth: 1.1, levels: 4, levelHeight: 1.6, baseZ: 0, positions: 2, pattern: '', active: true,
                        locations: 0, slots: 0, withStock: 0, generatedAt: null }, locs: [] });
                });
            },
            g: function () { return this.gen || { total: 0, new: 0, update: 0, conflict: 0, orphan: 0, orphanWithStock: 0, conflictCodes: [] }; },
            askGenerate: function () {
                var self = this; if (self.genBusy) return;
                self.genBusy = true;
                P.postJson('/Site/Layout/Preview?counts=true', self.payload()).then(function (r) {
                    self.genBusy = false;
                    if (r.errors && r.errors.length) { self.err = r.errors[0]; return; }
                    self.gen = r.preview;
                }).catch(function (e) { self.genBusy = false; self.err = e.message; });
            },
            generate: function () {
                var self = this; self.genBusy = true; self.gen = null;
                P.postJson('/Site/Layout/Generate/' + self.rec.id, {}).then(function (r) {
                    self.genBusy = false;
                    oms.toast('สร้างโลเคชันแถว ' + self.rec.head.aisle + ': ใหม่ ' + r.inserted + ' · อัปเดต ' + r.updated + (r.deactivated ? ' · ปิด ' + r.deactivated : ''), { href: '/ControlRoom', link: 'ดู 3D' });
                    P.getJson('/ControlRoom/Scene').then(function (d) { scene = d; if (mini) { miniEl = null; self.ensureMini(); } }).catch(function () { });
                    self.load(self.rec.id).then(function () { self.fetchRec(self.rec.id); });
                }).catch(function (e) { self.genBusy = false; self.err = e.message; });
            },
            openSettings: function () {
                var l = this.cfg.layout;
                this.setErr = '';
                this.set = { width: l.width, length: l.length, height: l.height, pattern: l.pattern, mid: l.mid, high: l.high,
                    zones: this.cfg.zones.map(function (z) { return { id: z.id, code: z.code, name: z.name, x: z.x, y: z.y, w: z.w, l: z.l, color: z.color || '#8f88d6' }; }) };
            },
            saveSettings: function () {
                var self = this, s = self.set; self.setBusy = true; self.setErr = '';
                var n = function (v) { return v === '' || v == null ? null : +v; };
                var body = { width: +s.width, length: +s.length, height: +s.height, pattern: s.pattern, fillMid: +s.mid, fillHigh: +s.high,
                    zones: s.zones.map(function (z) { return { id: z.id, x: n(z.x), y: n(z.y), w: n(z.w), l: n(z.l), color: z.color }; }) };
                P.postJson('/Site/Layout/Settings', body).then(function () {
                    self.setBusy = false; self.set = null;
                    Object.assign(self.cfg.layout, { width: body.width, length: body.length, height: body.height, pattern: body.pattern, mid: body.fillMid, high: body.fillHigh, saved: true });
                    body.zones.forEach(function (b) { var z = self.cfg.zones.find(function (x) { return x.id === b.id; }); if (z) Object.assign(z, { x: b.x, y: b.y, w: b.w, l: b.l, color: b.color }); });
                    oms.toast('บันทึกผังคลังแล้ว');
                    P.getJson('/ControlRoom/Scene').then(function (d) { scene = d; }).catch(function () { });
                }).catch(function (e) { self.setBusy = false; self.setErr = e.message; });
            },
        });
    };
})();
