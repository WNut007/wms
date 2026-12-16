// Control Room 3D (ADR-021): read-only warehouse view. Data: ControlRoomController (Scene / Search / Bin).
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var nf = new Intl.NumberFormat('th-TH', { maximumFractionDigits: 2 });
    function when3d(fn) { if (window.wms3d) fn(); else window.addEventListener('wms3d:ready', fn, { once: true }); }
    window.ctrlRoom = function (cfg) {
        var view = null; // kept outside Alpine's proxy: Three.js objects must stay raw
        return {
            cfg: cfg, q: '', owner: '', band: 'all', counts: {}, locs: [], mid: 50, high: 90,
            sugg: [], sel: 0, found: '', foundIds: null, tip: null, bin: null, binBusy: false,
            busy: false, loaded: false, err: '',
            LEGEND: [['empty', 'ว่าง'], ['low', 'มีของบางส่วน'], ['mid', 'ใกล้เต็ม'], ['high', 'เต็ม'], ['over', 'เกินความจุ'], ['blocked', 'งดใช้ / ซ่อม'], ['unknown', 'ไม่ทราบความจุ']],
            get view() { return view; },
            init: function () {
                var self = this;
                P.keys = [['Control Room', [['/', 'ไปช่องค้นหา'], ['↑ / ↓ + Enter', 'เลือกผลค้นหา'], ['R', 'มุมมองเริ่มต้น'], ['F', 'เต็มจอ'], ['Esc', 'ปิดแผง / ล้างการค้นหา']]],
                          ['เมาส์', [['ลากซ้าย', 'หมุนมุมมอง'], ['ลากขวา', 'เลื่อน'], ['ลูกกลิ้ง', 'ซูม'], ['คลิกช่อง', 'ดูสินค้าในช่อง']]]];
                when3d(function () {
                    view = window.wms3d.create(self.$refs.view, {
                        onPick: function (L) { if (L) { view.flyTo([L.id], self.cover()); self.openBin(L); } },
                        onHover: function (L, x, y) { self.tip = L ? Object.assign({ x: x, y: y }, L) : null; },
                    });
                    self.loadScene(false);
                });
            },
            color: function (k) { return window.wms3d ? window.wms3d.FILL[k] : '#ccc'; },
            key: function (L) { return window.wms3d.fillKey(L, this.mid, this.high); },
            band5: function (k) { return k === 'over' ? 'high' : k === 'unknown' ? 'low' : k; },
            fmt: function (v) { return v == null ? '—' : nf.format(v); },
            fillText: function (f) { return f == null ? 'ไม่ทราบความจุ' : nf.format(Math.round(f)) + '%'; },
            caption: function (k) {
                return { all: 'ช่องที่มีพิกัด X / Y / Z', empty: 'ไม่มีสินค้า', low: 'ต่ำกว่า ' + this.mid + '%', mid: this.mid + '–' + (this.high - 1) + '%', high: this.high + '% ขึ้นไป', blocked: 'สถานะโลเคชันไม่ใช่ใช้งาน' }[k];
            },
            hint: function () {
                if (!this.loaded) return '';
                var n = this.locs.length, q = this.locs.reduce(function (s, l) { return s + (+l.q || 0); }, 0);
                return nf.format(n) + ' ช่อง · ' + nf.format(q) + ' ชิ้นในคลัง ' + (this.cfg.wh || '');
            },
            tipText: function (t) {
                var k = this.key(t);
                return (t.k ? t.k + ' SKU · ' + this.fmt(t.q) : 'ว่าง') + (k === 'blocked' ? ' · งดใช้' : t.f != null && +t.q > 0 ? ' · ' + Math.round(t.f) + '%' : '');
            },
            loadScene: function (keepView) {
                var self = this; self.err = '';
                var url = '/ControlRoom/Scene' + (self.owner ? '?owner=' + self.owner : '');
                P.slow(P.getJson(url).then(function (d) {
                    self.mid = d.layout.mid; self.high = d.layout.high;
                    self.locs = d.locs; self.loaded = true;
                    var c = { all: d.locs.length, empty: 0, low: 0, mid: 0, high: 0, blocked: 0 };
                    d.locs.forEach(function (L) { c[self.band5(self.key(L))]++; });
                    self.counts = c;
                    view.setScene(d, function (L) { return self.color(self.key(L)); });
                    if (!keepView) view.reset(true);
                    self.applyHighlight();
                    if (self.bin) self.openBin({ id: self.bin.id }, true);
                }).catch(function (e) { self.err = e.message; self.loaded = true; }), function (b) { self.busy = b; });
            },
            setBand: function (k) { this.band = k; this.found = ''; this.foundIds = null; this.applyHighlight(true); },
            applyHighlight: function (fly) {
                var self = this, ids = null;
                if (self.foundIds) ids = self.foundIds;
                else if (self.band !== 'all') ids = self.locs.filter(function (L) { return self.band5(self.key(L)) === self.band; }).map(function (L) { return L.id; });
                view.highlight(ids && ids.length ? ids : (self.band !== 'all' && !self.foundIds ? ['none'] : null));
                if (fly && ids && ids.length) view.flyTo(ids); else if (fly) view.reset();
            },
            suggest: function () {
                var self = this, q = (self.q || '').trim();
                if (q.length < 2) { self.sugg = []; return; }
                P.getJson('/ControlRoom/Search?q=' + encodeURIComponent(q) + (self.owner ? '&owner=' + self.owner : '')).then(function (r) { self.sugg = r; self.sel = 0; });
            },
            move: function (d) { if (this.sugg.length) this.sel = (this.sel + d + this.sugg.length) % this.sugg.length; },
            choose: function (i) {
                var h = this.sugg[i]; if (!h) { this.suggest(); return; }
                this.sugg = []; this.band = 'all';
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
            // share of the 3D viewer hidden under the 720px side pane
            cover: function () { var r = this.$refs.view.getBoundingClientRect(), hid = r.right - Math.max(0, window.innerWidth - 720); return hid > 0 ? Math.min(0.8, hid / r.width) : 0; },
            fullscreen: function () { var el = this.$refs.view; if (document.fullscreenElement) document.exitFullscreen(); else if (el.requestFullscreen) el.requestFullscreen(); },
            keys: function (e) {
                var tag = (e.target.tagName || '').toLowerCase(), typing = tag === 'input' || tag === 'select' || tag === 'textarea';
                if (e.key === 'Escape') { if (this.bin) { this.bin = null; return; } if (this.found) { this.clearFind(); return; } }
                if (typing || e.ctrlKey || e.metaKey || e.altKey) return;
                if (e.key === '/') { e.preventDefault(); this.$refs.q.focus(); }
                else if (e.key === 'r' || e.key === 'R') view && view.reset();
                else if (e.key === 'f' || e.key === 'F') this.fullscreen();
            },
        };
    };
})();
