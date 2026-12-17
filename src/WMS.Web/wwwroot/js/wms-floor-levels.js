// Multi-storey warehouses (/Site/Floor + Control Room): one layout per building floor (G, 2, 3 ...).
// Each floor has its own size, height (floor to floor) and elements; zones and rack rows belong to one floor.
// Lifts, truck ramps and stairs connect floors: the same lift sits at the same X/Y on every floor it serves.
// Mockup: the ground floor is the saved layout; upper floors and the lifts/ramps are kept in the browser (localStorage)
// until the server side (master.WarehouseFloors + FloorId on layout rows) is approved.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var LINKS = ['Lift', 'Ramp', 'Stair'];
    P.levelKey = function (wh) { return 'wms.floor.levels.' + (wh || ''); };
    P.levelsLoad = function (wh) { try { var s = localStorage.getItem(P.levelKey(wh)); if (s) return JSON.parse(s); } catch (e) { } return null; };
    P.floorLevels = function (page) {
        return {
            LINKS: LINKS,
            levels: [], cur: 'G', gStash: null, lvNew: { open: false, name: '', code: '', h: 6, copyLinks: true, err: '' },
            lvInit: function () {
                var st = P.levelsLoad(this.cfg.wh);
                this.levels = st && st.length ? st : [{ code: 'G', name: 'ชั้น G', h: 10, els: [] }];
                var g = this.levels[0];
                // lifts / ramps of the ground floor live with the mockup store
                var self = this; (g.els || []).forEach(function (e) { self.els.push(e); });
                this.orig = this.snapshot();
            },
            lvStore: function () {
                var self = this; this.lvKeep();
                try { localStorage.setItem(P.levelKey(this.cfg.wh), JSON.stringify(this.levels)); } catch (e) { }
            },
            lvOf: function (c) { return this.levels.filter(function (f) { return f.code === c; })[0]; },
            lvIdx: function (c) { return this.levels.indexOf(this.lvOf(c)); },
            lvElev: function (c) { var e = 0; for (var i = 0; i < this.levels.length && this.levels[i].code !== c; i++) e += +this.levels[i].h || 0; return e; },
            // copy what is on screen back into the floor it belongs to
            lvKeep: function () {
                var f = this.lvOf(this.cur); if (!f) return;
                if (this.cur === 'G') f.els = this.els.filter(function (e) { return LINKS.indexOf(e.kind) >= 0; });
                else { f.w = +this.w; f.l = +this.l; f.els = this.els.slice(); f.zones = this.zones.filter(function (z) { return z.draft; }); }
            },
            lvGo: function (c) {
                if (c === this.cur) return;
                this.lvKeep(); this.sel = null;
                if (this.cur === 'G') this.gStash = { w: this.w, l: this.l, els: this.els, zones: this.zones, runs: this.runs, orig: this.orig };
                var f = this.lvOf(c);
                if (c === 'G') { var g = this.gStash; this.w = g.w; this.l = g.l; this.els = g.els.filter(function (e) { return LINKS.indexOf(e.kind) < 0; }).concat(f.els || []); this.zones = g.zones; this.runs = g.runs; }
                else { this.w = f.w; this.l = f.l; this.els = (f.els || []).slice(); this.zones = (f.zones || []).slice(); this.runs = []; }
                this.cur = c; this.lvStore();
            },
            lvUpper: function () { return this.cur !== 'G'; },
            lvYard: function () { return this.cur === 'G' ? 'ลานจอดรถบรรทุก · ด้าน Dock (Y = 0)' : this.lvOf(this.cur).name + ' · พื้นสูงจากระดับดิน ' + this.lvElev(this.cur) + ' ม. · ด้าน Dock (Y = 0)'; },
            lvEls: function (c) { return c === this.cur ? this.els : (this.lvOf(c) || {}).els || []; },
            // floors a lift / ramp / stair reaches (same kind + label on each floor)
            lvLinkText: function (e) { var self = this; return self.levels.filter(function (f) { return self.lvEls(f.code).some(function (x) { return x.kind === e.kind && x.label === e.label; }); }).map(function (f) { return f.code; }).join(' · '); },
            lvAddOpen: function () { var n = this.levels.length + 1; this.lvNew = { open: true, name: 'ชั้น ' + n, code: String(n), h: 6, copyLinks: true, err: '' }; },
            lvAdd: function () {
                var v = this.lvNew, self = this;
                if (!String(v.code).trim()) { v.err = 'ใส่รหัสชั้น'; return; }
                if (this.lvOf(String(v.code).trim())) { v.err = 'รหัสชั้นนี้มีแล้ว'; return; }
                if (!(+v.h >= 2.5 && +v.h <= 30)) { v.err = 'ความสูงชั้นต้องอยู่ระหว่าง 2.5–30 ม.'; return; }
                this.lvKeep();
                var top = this.levels[this.levels.length - 1], g = this.cur === 'G' ? this : this.gStash;
                var els = v.copyLinks ? this.lvEls(top.code).filter(function (e) { return LINKS.indexOf(e.kind) >= 0; }).map(function (e) { return Object.assign({}, e, { id: null }); }) : [];
                this.levels.push({ code: String(v.code).trim(), name: String(v.name).trim() || 'ชั้น ' + v.code, h: +v.h, w: +g.w, l: +g.l, els: els, zones: [] });
                v.open = false; this.lvStore(); this.lvGo(String(v.code).trim());
                oms.toast('เพิ่ม ' + this.lvOf(this.cur).name + ' แล้ว' + (els.length ? ' · ลิฟต์/ทางลาด ' + els.length + ' จุดต่อขึ้นมาด้วย' : ''));
            },
            lvRemove: function () {
                var self = this, f = this.lvOf(this.cur); if (!f || f.code === 'G') return;
                oms.ask({ title: 'ลบ ' + f.name + '?', message: 'ของที่วางบนชั้นนี้จะถูกลบด้วย', ok: 'ลบชั้น', cancel: 'ไม่ลบ', danger: true }).then(function (y) {
                    if (!y) return; self.lvGo('G'); self.levels = self.levels.filter(function (x) { return x !== f; }); self.lvStore();
                });
            },
        };
    };
})();
