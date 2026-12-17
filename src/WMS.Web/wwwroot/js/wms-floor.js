// Floor plan editor (/Site/Floor): top view in metres. Drag to move, drag the corner handle to resize, arrow keys nudge
// 0.1 m (Shift = 1 m), Delete removes (in-app confirm). Zones are edited here too (their floor rectangle). Rack runs and
// equipment are shown read-only with links to their own pages. One Save posts building size + zones + elements.
// Equipment from the master (any type: packing stations, conveyors, printers, cameras...) is placed here by footprint; Save posts
// the moved ones to /Master/Equipment/Place (centre X/Y + rotation), which the 3D Control Room draws with the type's model.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var KINDS = [['Dock', 'ประตู Dock', 'ti-truck-loading', 2.2, 1.2], ['Staging', 'พื้นที่ Staging', 'ti-layout-grid', 6, 4], ['Office', 'ออฟฟิศ / ห้อง', 'ti-building', 8, 6],
        ['Wall', 'ผนังกั้น', 'ti-wall', 6, 0.25], ['Column', 'เสาอาคาร', 'ti-square', 0.5, 0.5], ['Charger', 'จุดชาร์จ', 'ti-bolt', 5, 3], ['Walkway', 'ทางเดินคน', 'ti-walk', 10, 1.2], ['Label', 'ป้าย / ข้อความ', 'ti-tag', 4, 1],
        ['Lift', 'ลิฟต์ขนของ', 'ti-elevator', 3, 3], ['Ramp', 'ทางลาดรถขึ้นชั้น', 'ti-trending-up', 7, 24], ['Stair', 'บันได / ทางหนีไฟ', 'ti-stairs', 3, 6]];
    var BASE = ['Dock', 'Staging', 'Office', 'Wall', 'Column', 'Charger', 'Walkway', 'Label'];  // kinds the server stores today
    var COLORS = { Dock: '#35d07f', Staging: '#2bb3c0', Office: '#9fc4e8', Wall: '#6b7385', Column: '#55627c', Charger: '#f2c230', Walkway: '#35d07f', Label: '#ffffff', Lift: '#f29a2e', Ramp: '#8d6be8', Stair: '#7a8599' };
    var NONE = { kind: '', label: '', x: 0, y: 0, w: 0, l: 0, rotation: 0, dockId: '', color: '', code: '', name: '', type: '' };
    var EQT = function (t) { return window.WMS_EQ ? window.WMS_EQ.of(t) : { name: t, icon: 'ti-box', w: 1, d: 1, kind: 'fixed' }; };
    var r1 = function (v) { return Math.round(v * 10) / 10; };
    window.floorPage = function (cfg) {
        var page = {
            cfg: cfg, KINDS: KINDS, w: 60, l: 40, zones: [], els: [], runs: [], docks: [], equip: [], eqs: [], eqOrig: '', ptab: 'z', sel: null, orig: '', loading: true, saving: false, err: '',
            zoom: 1, panX: 0, panY: 0, drag: null, snap: 0.1, tool: 'sel', grid: true, mx: null, my: null,
            get S() { return this.sel || NONE; },   // property grid binds here so closing a selection never reads null
            init: function () {
                var self = this;
                P.keys = [['ผังคลัง', [['ลาก', 'ย้าย'], ['ลากมุมขวาล่าง', 'ปรับขนาด'], ['← → ↑ ↓', 'ขยับตาม snap (Shift = 1 ม.)'], ['R', 'หมุน 90°'], ['Ctrl+D', 'ทำสำเนา'], ['Delete', 'ลบ'], ['Ctrl+S', 'บันทึก'], ['Esc', 'ยกเลิกเลือก']]],
                    ['มุมมอง', [['V / H', 'เครื่องมือเลือก / เลื่อน'], ['+ / -', 'ซูมเข้า / ออก'], ['ลูกกลิ้ง', 'ซูมตรงจุดเมาส์'], ['ปุ่มกลางเมาส์ลาก', 'เลื่อนมุมมอง'], ['Ctrl+0', 'พอดีจอ'], ['F', 'ซูมไปที่ของที่เลือก'], ['G', 'เปิด/ปิดกริด'], ['Ctrl+I', 'นำเข้าแบบ']]]];
                P.slow(P.getJson('/Site/Floor/Data').then(function (d) {
                    self.w = +d.layout.width; self.l = +d.layout.length;
                    self.zones = (d.zones || []).map(function (z) { return { id: z.id, code: z.code, name: z.name, x: z.x, y: z.y, w: z.w, l: z.l, color: z.color || '#8f88d6' }; });
                    self.els = (d.elements || []).map(function (e) { return { id: e.id, kind: e.kind, label: e.label || '', x: +e.x, y: +e.y, w: +e.w, l: +e.l, rotation: e.rotation || 0, dockId: e.dockId || '', color: e.color || '' }; });
                    self.runs = d.runs || []; self.docks = d.docks || [];
                    if (self.lvInit) self.lvInit();
                    self.orig = self.snapshot(); self.loading = false; if (self.bgInit) self.bgInit();
                    return P.getJson('/Master/Equipment/Data');
                }).then(function (r) { self.eqLoad(r.items || []); })
                  .catch(function (e) { self.err = e.message; self.loading = false; }), function () { });
                window.addEventListener('beforeunload', function (e) { if (self.dirty()) { e.preventDefault(); e.returnValue = ''; } });
            },
            snapshot: function () { return JSON.stringify([this.w, this.l, this.zones, this.els]); },
            eqSnap: function () { return JSON.stringify(this.eqs.map(function (q) { return [q.eqId, q.x, q.y, q.rotation]; })); },
            dirty: function () { return !this.loading && (this.snapshot() !== this.orig || (this.eqOrig && this.eqSnap() !== this.eqOrig)); },
            base: function () { var m = 4; return [-m, -m, this.w + m * 2, this.l + m * 2 + 6]; },
            vb: function () { var b = this.base(), vw = b[2] / this.zoom, vh = b[3] / this.zoom, cx = b[0] + b[2] / 2 + this.panX, cy = b[1] + b[3] / 2 + this.panY;
                return r1(cx - vw / 2) + ' ' + r1(cy - vh / 2) + ' ' + vw + ' ' + vh; },
            // ---------- view: zoom / pan (Visual Studio style toolbar + wheel + middle-drag) ----------
            zoomTo: function (z, at) {
                var b = this.base(), z0 = this.zoom, z1 = Math.min(20, Math.max(0.2, z)); if (!at) { this.zoom = z1; return; }
                var cx = b[0] + b[2] / 2 + this.panX, cy = b[1] + b[3] / 2 + this.panY;   // keep the point under the mouse still
                this.panX = at.x + (cx - at.x) * z0 / z1 - (b[0] + b[2] / 2); this.panY = at.y + (cy - at.y) * z0 / z1 - (b[1] + b[3] / 2); this.zoom = z1;
            },
            zoomBy: function (f, at) { this.zoomTo(this.zoom * f, at); },
            fit: function () { this.zoom = 1; this.panX = 0; this.panY = 0; },
            zoomSel: function () { var o = this.sel; if (!o || o.w == null) return; var b = this.base(); this.zoom = Math.min(8, Math.max(1, Math.min(b[2] / (o.w * 3 + 4), b[3] / (o.l * 3 + 4))));
                this.panX = +o.x + o.w / 2 - (b[0] + b[2] / 2); this.panY = this.Y(+o.y, +o.l) + o.l / 2 - (b[1] + b[3] / 2); },
            wheel: function (ev) { this.zoomBy(ev.deltaY < 0 ? 1.15 : 1 / 1.15, this.pt(ev)); },
            hover: function (ev) { var p = this.pt(ev); this.mx = Math.max(0, p.x); this.my = Math.max(0, this.l - p.y); },
            dup: function () { var s = this.sel; if (!s || this.isZone(s) || s.kind === 'Equip') return; var e = Object.assign({}, s, { id: null, dockId: '', label: s.kind === 'Dock' ? '' : s.label }); e.x = +e.x + 1; e.y = +e.y + 1; this.clamp(e); this.els.push(e); this.sel = e; },
            Y: function (y, l) { return this.l - y - (l || 0); },  // warehouse Y (into building) -> svg y (dock wall at the bottom)
            kindText: function (k) { if (k === 'Equip') return 'อุปกรณ์'; var x = KINDS.filter(function (o) { return o[0] === k; })[0]; return x ? x[1] : k === 'Zone' ? 'โซน' : k; },
            kindIcon: function (k) { if (k === 'Equip') return this.sel ? EQT(this.sel.type).icon : 'ti-box'; var x = KINDS.filter(function (o) { return o[0] === k; })[0]; return x ? x[2] : 'ti-square'; },
            fill: function (e) { return e.kind === 'Dock' ? this.dockColor(e) : (e.color || COLORS[e.kind] || '#999'); },
            dockOf: function (e) { var self = this; return self.docks.filter(function (d) { return d.id === e.dockId; })[0]; },
            dockColor: function (e) { var d = this.dockOf(e); return d ? ({ Free: '#35d07f', Waiting: '#ffb020', Loading: '#3cc8ff', Ready: '#b48cff', Blocked: '#ff5a5f' }[d.state] || '#35d07f') : '#9aa3b2'; },
            freeDocks: function () { var used = {}; this.els.forEach(function (e) { if (e.dockId) used[e.dockId] = 1; }); var s = this.sel; return this.docks.filter(function (d) { return !used[d.id] || (s && s.dockId === d.id); }); },
            runLine: function (r) { var a = (90 - r.dir) * Math.PI / 180; return { x1: +r.x, y1: this.l - r.y, x2: +r.x + Math.cos(a) * r.len, y2: this.l - (+r.y + Math.sin(a) * r.len), nx: -Math.sin(a) * r.depth / 2, ny: -Math.cos(a) * r.depth / 2 }; },
            runPoly: function (r) { var k = this.runLine(r), d = r.depth, a = (90 - r.dir) * Math.PI / 180, px = Math.sin(a) * d, py = Math.cos(a) * d;
                return [[k.x1, k.y1], [k.x2, k.y2], [k.x2 - px, k.y2 + py * -1], [k.x1 - px, k.y1 + py * -1]].map(function (p) { return r1(p[0]) + ',' + r1(p[1]); }).join(' '); },
            eqXY: function (q) { return { x: +(q.lastX != null ? q.lastX : q.x), y: this.l - (q.lastY != null ? q.lastY : q.y) }; },
            eqGlyph: function (q) { return { Camera: '📹', TempSensor: '🌡', HumiditySensor: '💧', Forklift: '🚜', ReachTruck: '🚜', PalletJack: '🛒', Tag: '🪪' }[q.type] || '•'; },
            // SVG layers as markup (x-for can't run inside <svg>): zones, rack runs, elements, equipment. data-k/data-i drive hit().
            layers: function () {
                var self = this, o = [], esc = function (t) { return String(t == null ? '' : t).replace(/[&<>"]/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]; }); };
                var fk = Math.max(1, Math.max(self.w, self.l) / 75);  // labels grow with big buildings so they stay readable
                var hd = function (k, i, x, y, s) { return '<rect class="hd" data-k="' + k + '" data-i="' + i + '" data-hd="1" x="' + (x - s / 2) + '" y="' + (y - s / 2) + '" width="' + s + '" height="' + s + '"/>'; };
                self.zones.forEach(function (z, i) {
                    if (z.w == null) return; var c = esc(z.color), y = self.Y(z.y, z.l);
                    o.push('<g class="el' + (self.sel === z ? ' sel' : '') + '" data-k="z" data-i="' + i + '"><rect x="' + z.x + '" y="' + y + '" width="' + z.w + '" height="' + z.l + '" fill="' + c + '" fill-opacity=".14" stroke="' + c + '" stroke-width=".12" stroke-dasharray=".5 .3" rx=".2"/>' +
                        '<text x="' + (+z.x + .5 * fk) + '" y="' + (y + 1.3 * fk) + '" font-size="' + (1.1 * fk) + '" font-weight="700" fill="' + c + '">โซน ' + esc(z.code) + (z.draft ? ' (ใหม่)' : '') + '</text>' + (self.sel === z ? hd('z', i, +z.x + +z.w, y + +z.l, 1) : '') + '</g>');
                });
                self.runs.forEach(function (r) {
                    var k = self.runLine(r);
                    o.push('<polygon points="' + self.runPoly(r) + '" fill="' + (r.generated ? '#5b6b86' : r.draft ? '#9a92dd' : '#b9c2d3') + '" fill-opacity=".85" stroke="' + (r.draft ? '#5b52b8' : '#2b3345') + '" stroke-width=".05"' + (r.draft ? ' stroke-dasharray=".4 .25"' : '') + '/>' +
                        '<text x="' + (k.x1 + .15) + '" y="' + (k.y1 - .3) + '" font-size="' + Math.min(.75 * fk, 1.4) + '" font-weight="700" fill="#fff" font-family="JetBrains Mono" transform="rotate(' + (-(90 - r.dir)) + ' ' + k.x1 + ' ' + k.y1 + ')"><title>' + r.racks + ' ช่อง × ' + r.levels + ' ชั้น</title>' + esc(r.aisle) + '</text>');
                });
                self.els.forEach(function (e, i) {
                    var y = self.Y(e.y, e.l), f = self.fill(e), solid = e.kind === 'Wall' || e.kind === 'Column' || e.kind === 'Dock', d = self.dockOf(e);
                    var txt = e.kind === 'Dock' ? (d ? d.code : '?') : (e.label || self.kindText(e.kind));
                    var link = e.kind === 'Lift' || e.kind === 'Ramp' || e.kind === 'Stair';
                    if (link && self.lvLinkText) txt = e.label + ' · ชั้น ' + self.lvLinkText(e);
                    if (e.kind === 'Lift') o.push('<path pointer-events="none" d="M' + e.x + ' ' + y + 'l' + e.w + ' ' + e.l + 'M' + (+e.x + +e.w) + ' ' + y + 'l' + (-e.w) + ' ' + e.l + '" stroke="#f29a2e" stroke-width=".12" opacity=".7"/>');
                    if (e.kind === 'Ramp') { var vert = +e.l >= +e.w, n = Math.max(2, Math.floor((vert ? e.l : e.w) / 2)), ch = [];
                        for (var j = 1; j < n; j++) ch.push(vert ? 'M' + e.x + ' ' + (y + e.l * j / n) + 'h' + e.w : 'M' + (+e.x + e.w * j / n) + ' ' + y + 'v' + e.l);
                        o.push('<path pointer-events="none" d="' + ch.join('') + '" stroke="#8d6be8" stroke-width=".08" opacity=".6"/>'); }
                    if (e.kind === 'Stair') { var m = Math.max(3, Math.floor(e.l / 0.6)), st = []; for (var q = 1; q < m; q++) st.push('M' + e.x + ' ' + (y + e.l * q / m) + 'h' + e.w);
                        o.push('<path pointer-events="none" d="' + st.join('') + '" stroke="#7a8599" stroke-width=".06"/>'); }
                    o.push('<g class="el' + (self.sel === e ? ' sel' : '') + '" data-k="e" data-i="' + i + '"><rect x="' + e.x + '" y="' + y + '" width="' + e.w + '" height="' + e.l + '" rx=".1" fill="' +
                        (e.kind === 'Column' ? 'url(#hatch)' : e.kind === 'Label' ? 'transparent' : f) + '" fill-opacity="' + (solid ? 1 : .28) + '" stroke="' + (e.kind === 'Label' ? '#9aa3b2' : f) + '"' +
                        (e.kind === 'Label' || e.kind === 'Walkway' ? ' stroke-dasharray=".3 .2"' : '') + ' stroke-width=".1"/>' +
                        (e.kind === 'Column' || e.kind === 'Wall' ? '' : '<text x="' + (+e.x + e.w / 2) + '" y="' + (y + e.l / 2 + .35) + '" text-anchor="middle" font-size="' + (e.kind === 'Dock' ? Math.min(.75 * fk, e.w / (String(txt).length * .55)) : Math.max(.45, Math.min(fk, e.w / (String(txt).length * .58)))) + '" font-weight="' + (e.kind === 'Dock' ? 700 : 600) + '" fill="' + (e.kind === 'Dock' ? '#fff' : '#2b3345') + '">' + esc(txt) + '</text>') +
                        (self.sel === e ? hd('e', i, +e.x + +e.w, y + +e.l, .8) : '') + '</g>');
                });
                if (!self.cur || self.cur === 'G') self.eqs.forEach(function (q, i) {  // equipment sits on the ground floor until it carries a floor
                    if (q.x == null) return;
                    var t = EQT(q.type), y = self.Y(+q.y, +q.l), st = q.state === 'error' ? '#ff5a5f' : q.state === 'warn' ? '#ffb020' : q.state === 'offline' ? '#9aa3b2' : '#35d07f',
                        c = t.kind === 'fixed' ? '#534AB7' : t.kind === 'mobile' ? '#f29a2e' : '#0a7cc4', fs = Math.max(.25, Math.min(.42 * fk, q.w / (String(q.code).length * .62)));
                    o.push('<g class="el eq' + (self.sel === q ? ' sel' : '') + '" data-k="q" data-i="' + i + '"><rect x="' + q.x + '" y="' + y + '" width="' + q.w + '" height="' + q.l + '" fill="' + c + '" fill-opacity=".16" stroke="' + c + '" stroke-width=".08"/>' +
                        (t.kind === 'fixed' ? '' : '<circle cx="' + (+q.x + q.w / 2) + '" cy="' + (y + q.l / 2) + '" r="' + Math.min(q.w, q.l) * .32 + '" fill="none" stroke="' + c + '" stroke-width=".06"/>') +
                        '<circle cx="' + (+q.x + q.w - .18) + '" cy="' + (y + .18) + '" r=".12" fill="' + st + '"/>' +
                        '<text x="' + (+q.x + q.w / 2) + '" y="' + (y + q.l / 2 + fs * .35) + '" text-anchor="middle" font-size="' + fs + '" font-weight="700" fill="' + c + '">' + esc(q.code) + '</text>' +
                        (self.sel === q ? '<rect x="' + q.x + '" y="' + y + '" width="' + q.w + '" height="' + q.l + '" fill="none" stroke="#0a7cc4" stroke-width=".14"/>' : '') + '</g>');
                });
                return o.join('');
            },
            hit: function (ev) {
                if (ev.button === 1 || (ev.button === 0 && this.tool === 'pan')) {   // pan
                    ev.preventDefault(); var svg = this.$refs.svg, b = this.base(), k = Math.max(b[2] / this.zoom / svg.clientWidth, b[3] / this.zoom / svg.clientHeight);
                    this.drag = { pan: true, cx: ev.clientX, cy: ev.clientY, px: this.panX, py: this.panY, k: k }; return;
                }
                var t = ev.target.closest && ev.target.closest('[data-k]');
                if (!t) { this.sel = null; return; }
                var o = t.dataset.k === 'z' ? this.zones[+t.dataset.i] : t.dataset.k === 'q' ? this.eqs[+t.dataset.i] : this.els[+t.dataset.i];
                if (o) this.down(ev, o, t.dataset.hd ? 'size' : 'move');
            },
            // ---------- edit ----------
            add: function (k) {
                var d = KINDS.filter(function (o) { return o[0] === k; })[0];
                var e = { id: null, kind: k, label: k === 'Label' ? 'ป้าย' : '', x: r1(this.w / 2 - d[3] / 2), y: k === 'Dock' ? 0 : r1(this.l / 2 - d[4] / 2), w: d[3], l: d[4], rotation: 0, dockId: '', color: '' };
                if (k === 'Lift' || k === 'Ramp' || k === 'Stair') { var pre = { Lift: 'L', Ramp: 'R', Stair: 'S' }[k], n = 1, all = this.els; while (all.some(function (x) { return x.kind === k && x.label === pre + n; })) n++; e.label = pre + n; }
                if (k === 'Dock') { var f = this.freeDocks()[0]; if (f) { e.dockId = f.id; e.label = f.code; } }
                this.els.push(e); this.sel = e;
            },
            selZone: function (z) { this.sel = z; },
            isZone: function (o) { return o && o.kind == null; },
            remove: function () {
                var self = this, s = self.sel; if (!s || self.isZone(s)) return;
                if (s.kind === 'Equip') {   // equipment stays in the master; only its position is taken off the plan
                    oms.ask({ title: 'เอา ' + s.code + ' ออกจากผัง?', message: 'อุปกรณ์ยังอยู่ในทะเบียนอุปกรณ์ แค่ไม่มีตำแหน่งบนผังและไม่แสดงใน 3D', cancel: 'ไม่เอาออก', ok: 'เอาออกจากผัง' }).then(function (yes) { if (yes) { s.x = s.y = null; self.sel = null; } });
                    return;
                }
                oms.ask({ title: 'ลบ ' + self.kindText(s.kind) + (s.label ? ' ' + s.label : '') + ' ออกจากผัง?', message: 'ลบเฉพาะบนผัง ยังไม่บันทึกจนกว่าจะกดบันทึก', cancel: 'ไม่ลบ', ok: 'ลบ', danger: true }).then(function (yes) {
                    if (!yes) return; self.els = self.els.filter(function (e) { return e !== s; }); self.sel = null;
                });
            },
            rotate: function () { var s = this.sel; if (!s || s.x == null) return; var t = s.w; s.w = s.l; s.l = t; if (!this.isZone(s)) s.rotation = ((s.rotation || 0) + 90) % 360; this.clamp(s); },
            clamp: function (o) { o.w = Math.max(0.1, r1(o.w)); o.l = Math.max(0.1, r1(o.l)); o.x = r1(Math.min(Math.max(0, o.x), this.w - o.w)); o.y = r1(Math.min(Math.max(0, o.y), this.l - o.l)); },
            pt: function (ev) { var svg = this.$refs.svg, p = svg.createSVGPoint(); p.x = ev.clientX; p.y = ev.clientY; return p.matrixTransform(svg.getScreenCTM().inverse()); },
            down: function (ev, o, mode) {
                if (ev.button !== 0) return; ev.stopPropagation(); this.sel = o;
                var p = this.pt(ev); this.drag = { o: o, mode: mode, sx: p.x, sy: p.y, x: +o.x, y: +o.y, w: +o.w, l: +o.l };
                try { ev.target.setPointerCapture(ev.pointerId); } catch (x) { }
            },
            moveDrag: function (ev) {
                var d = this.drag; if (!d) return;
                if (d.pan) { this.panX = d.px - (ev.clientX - d.cx) * d.k; this.panY = d.py - (ev.clientY - d.cy) * d.k; return; }
                var p = this.pt(ev), dx = p.x - d.sx, dy = p.y - d.sy, o = d.o, s = ev.shiftKey ? 1 : +this.snap || 0.1;
                var sn = function (v) { return Math.round(v / s) * s; };
                if (d.mode === 'move') { o.x = sn(d.x + dx); o.y = sn(d.y - dy); }
                else { o.w = Math.max(0.1, sn(d.w + dx)); var nl = Math.max(0.1, sn(d.l + dy)); o.y = sn(d.y + d.l - nl); o.l = nl; }
                this.clamp(o);
            },
            up: function () { this.drag = null; },
            keys: function (e) {
                var tag = (e.target.tagName || '').toLowerCase();
                if ((e.ctrlKey || e.metaKey) && e.key === 's') { e.preventDefault(); this.save(); return; }
                if (tag === 'input' || tag === 'select' || tag === 'textarea') return;
                if ((this.imp && this.imp.open) || (this.lvNew && this.lvNew.open)) return;
                var c = e.ctrlKey || e.metaKey;
                if (c && e.key === '0') { e.preventDefault(); this.fit(); return; }
                if (c && (e.key === 'i' || e.key === 'I')) { e.preventDefault(); this.openImport(); return; }
                if (c && (e.key === 'd' || e.key === 'D')) { e.preventDefault(); this.dup(); return; }
                if (!c && !e.altKey) {
                    if (e.key === '+' || e.key === '=') { this.zoomBy(1.25); return; }
                    if (e.key === '-' || e.key === '_') { this.zoomBy(1 / 1.25); return; }
                    if (e.key === 'v' || e.key === 'V') { this.tool = 'sel'; return; }
                    if (e.key === 'h' || e.key === 'H') { this.tool = 'pan'; return; }
                    if (e.key === 'g' || e.key === 'G') { this.grid = !this.grid; return; }
                    if ((e.key === 'f' || e.key === 'F') && this.sel) { this.zoomSel(); return; }
                }
                if (!this.sel) return;
                var s = this.sel, st = e.shiftKey ? 1 : +this.snap || 0.1;
                if (e.key === 'Escape') this.sel = null;
                else if (e.key === 'Delete' || e.key === 'Backspace') { e.preventDefault(); this.remove(); }
                else if (e.key === 'r' || e.key === 'R') this.rotate();
                else if (e.key.indexOf('Arrow') === 0) {
                    e.preventDefault();
                    if (e.key === 'ArrowLeft') s.x -= st; if (e.key === 'ArrowRight') s.x += st; if (e.key === 'ArrowUp') s.y += st; if (e.key === 'ArrowDown') s.y -= st;
                    this.clamp(s);
                }
            },
            setDock: function (id) { var s = this.sel; s.dockId = id; var d = this.docks.filter(function (x) { return x.id === id; })[0]; if (d && !s.label) s.label = d.code; },
            save: function () {
                var self = this; if (self.saving) return;
                var unplaced = self.els.filter(function (e) { return e.kind === 'Dock' && !e.dockId; });
                if (unplaced.length) { self.err = 'ประตู Dock ต้องเลือกว่าเป็นช่องโหลดไหน'; self.sel = unplaced[0]; return; }
                if (self.lvStore) { self.lvStore(); if (self.cur !== 'G') { self.orig = self.snapshot(); oms.toast('บันทึก ' + self.lvOf(self.cur).name + ' แล้ว'); return; } }
                self.err = ''; self.saving = true;
                var body = { width: +self.w, length: +self.l,
                    zones: self.zones.filter(function (z) { return z.id; }).map(function (z) { return { id: z.id, x: z.x === '' ? null : z.x, y: z.y === '' ? null : z.y, w: z.w === '' ? null : z.w, l: z.l === '' ? null : z.l, color: z.color }; }),
                    elements: self.els.filter(function (e) { return BASE.indexOf(e.kind) >= 0; }).map(function (e) { return { id: e.id || '00000000-0000-0000-0000-000000000000', kind: e.kind, label: e.label, x: +e.x, y: +e.y, w: +e.w, l: +e.l, rotation: +e.rotation || 0, dockId: e.dockId || null, color: e.color || null }; }) };
                P.postJson('/Site/Floor/Save', body).then(function () { return self.eqSave(); }).then(function () {
                    self.saving = false; self.orig = self.snapshot(); oms.toast('บันทึกผังคลังแล้ว', { href: '/ControlRoom', link: 'ดูใน Control Room' });
                }).catch(function (e) { self.saving = false; self.err = e.message; });
            },
            // ---------- equipment from the master ----------
            eqLoad: function (items) {
                this.eqs = items.filter(function (e) { return e.status !== 'Retired'; }).map(function (e) {
                    var t = EQT(e.type), r = ((+e.rot || 0) % 360 + 360) % 360, sw = r === 90 || r === 270, w = sw ? t.d : t.w, l = sw ? t.w : t.d;
                    return { kind: 'Equip', eqId: e.id, type: e.type, code: e.code, name: e.name, label: e.code, color: '', state: e.state, rotation: r, w: w, l: l,
                        x: e.x == null ? null : r1(+e.x - w / 2), y: e.y == null ? null : r1(+e.y - l / 2) };
                });
                this.eqOrig = this.eqSnap();
            },
            eqPlaced: function () { return this.eqs.filter(function (q) { return q.x != null; }).length; },
            placeEq: function (q) {
                if (q.x == null) { if (this.cur && this.cur !== 'G') this.lvGo('G'); q.x = r1(this.w / 2 - q.w / 2); q.y = r1(this.l / 2 - q.l / 2); }
                this.sel = q; this.ptab = 'q'; if (this.zoom > 1.5) this.zoomSel();
            },
            eqSave: function () {
                var self = this, was = JSON.parse(self.eqOrig || '[]'), by = {}; was.forEach(function (r) { by[r[0]] = r; });
                var ch = self.eqs.filter(function (q) { var o = by[q.eqId]; return !o || o[1] !== q.x || o[2] !== q.y || o[3] !== q.rotation; })
                    .map(function (q) { return { id: q.eqId, x: q.x == null ? null : r1(+q.x + q.w / 2), y: q.y == null ? null : r1(+q.y + q.l / 2), rot: +q.rotation || 0 }; });
                if (!ch.length) return Promise.resolve();
                return P.postJson('/Master/Equipment/Place', { items: ch }).then(function () { self.eqOrig = self.eqSnap(); });
            },
            placeZone: function (z) { if (z.w == null) { z.x = 1; z.y = 1; z.w = 8; z.l = 6; } this.sel = z; },
        };
        if (P.floorImport) Object.assign(page, P.floorImport(page));
        if (P.floorLevels) Object.assign(page, P.floorLevels(page));
        return page;
    };
})();
