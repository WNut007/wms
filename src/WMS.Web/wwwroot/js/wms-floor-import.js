// Floor plan import (/Site/Floor): bring in a plan drawn outside the app.
//  - DXF (AutoCAD / any CAD "Save as DXF"): LINE, LWPOLYLINE, POLYLINE, CIRCLE, ARC are read in the browser, units from $INSUNITS.
//    Each CAD layer is mapped to what it means here (building outline, walls, columns, dock doors, office, staging, racks, background).
//    Mapped shapes become editable floor elements; everything stays visible as a faint background drawing to trace over.
//  - SVG / PNG / JPG (scan, photo, PDF exported as image): shown as a background; the user sets the scale by clicking two points with a
//    known distance and clicks the origin (front-left corner on the dock side).
//  - Picture with dimension lines (slide / scan / CAD print): "AI reads the plan". The server sends the picture to Claude (vision) and gets
//    back JSON: building size from the dimension chain, zones (colour + label), rack rows, dock doors, rooms, fire walls, things to check.
//    The user reviews it over the picture, then it becomes floor elements + draft zones + draft rack rows. Mockup: aiRead() returns a
//    stored reading of the sample picture instead of calling the API.
// Mockup: the background is kept in the browser (localStorage) until the server side is approved.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var MAPS = [['bg', 'พื้นหลังเท่านั้น'], ['building', 'ขอบอาคาร'], ['wall', 'ผนัง'], ['column', 'เสา'], ['dock', 'ประตู Dock'], ['office', 'ออฟฟิศ / ห้อง'],
        ['staging', 'พื้นที่ Staging'], ['rack', 'ชั้นวาง (ร่างแถว)'], ['skip', 'ไม่นำเข้า']];
    var MAPCOL = { bg: '#9aa3b2', building: '#2b3345', wall: '#2b3345', column: '#c0392b', dock: '#1d9e75', office: '#2f6fd0', staging: '#d99a00', rack: '#7f77dd', skip: '#d3dae5' };
    var UNITS = { 1: ['นิ้ว', 0.0254], 2: ['ฟุต', 0.3048], 4: ['มม.', 0.001], 5: ['ซม.', 0.01], 6: ['ม.', 1] };
    var r2 = function (v) { return Math.round(v * 100) / 100; };
    var esc = function (t) { return String(t == null ? '' : t).replace(/[&<>"]/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]; }); };

    // ---------- DXF reader (ASCII DXF, any version) ----------
    function parseDxf(text) {
        var a = text.split(/\r?\n/), pairs = [];
        for (var i = 0; i + 1 < a.length; i += 2) pairs.push([parseInt(a[i], 10), a[i + 1].trim()]);
        var units = 0, shapes = [], layers = {}, sec = '', cur = null, poly = null;
        function flush() {
            if (!cur) return;
            var t = cur.t, g = cur.g, L = cur.layer || '0', sh = null;
            if (t === 'LINE') sh = { pts: [[g[10][0], g[20][0]], [g[11][0], g[21][0]]], closed: false };
            else if (t === 'LWPOLYLINE') { var xs = g[10] || [], ys = g[20] || []; sh = { pts: xs.map(function (x, k) { return [x, ys[k]]; }), closed: ((g[70] || [0])[0] & 1) === 1 }; }
            else if (t === 'CIRCLE') sh = { circle: [g[10][0], g[20][0], g[40][0]] };
            else if (t === 'ARC') {
                var cx = g[10][0], cy = g[20][0], r = g[40][0], a0 = g[50][0], a1 = g[51][0]; if (a1 < a0) a1 += 360; var n = Math.max(4, Math.round((a1 - a0) / 10)), pts = [];
                for (var k = 0; k <= n; k++) { var an = (a0 + (a1 - a0) * k / n) * Math.PI / 180; pts.push([cx + r * Math.cos(an), cy + r * Math.sin(an)]); }
                sh = { pts: pts, closed: false };
            } else if (t === 'POLYLINE') { poly = { layer: L, pts: [], closed: ((g[70] || [0])[0] & 1) === 1 }; }
            else if (t === 'VERTEX' && poly) poly.pts.push([g[10][0], g[20][0]]);
            else if (t === 'SEQEND' && poly) { sh = { pts: poly.pts, closed: poly.closed }; L = poly.layer; poly = null; }
            if (sh) { sh.layer = L; shapes.push(sh); layers[L] = (layers[L] || 0) + 1; }
            cur = null;
        }
        for (var j = 0; j < pairs.length; j++) {
            var c = pairs[j][0], v = pairs[j][1];
            if (c === 0 && v === 'SECTION') { flush(); sec = (pairs[j + 1] || [])[1]; j++; continue; }
            if (c === 0 && v === 'ENDSEC') { flush(); sec = ''; continue; }
            if (sec === 'HEADER' && c === 9 && v === '$INSUNITS') { units = parseInt((pairs[j + 1] || [])[1], 10) || 0; j++; continue; }
            if (sec !== 'ENTITIES') continue;
            if (c === 0) { flush(); cur = { t: v, g: {}, layer: '0' }; continue; }
            if (!cur) continue;
            if (c === 8) cur.layer = v; else if (c === 10 || c === 20 || c === 11 || c === 21 || c === 40 || c === 50 || c === 51 || c === 70) (cur.g[c] = cur.g[c] || []).push(parseFloat(v));
        }
        flush();
        return { units: units, shapes: shapes, layers: layers };
    }
    function guess(name) {
        var n = name.toUpperCase();
        if (/TEXT|DIM|ANNO|HATCH|GRID/.test(n)) return 'bg';
        if (/DOCK|DOOR/.test(n)) return 'dock';
        if (/COL|PILLAR|เสา/.test(n)) return 'column';
        if (/RACK|SHELF|ชั้นวาง/.test(n)) return 'rack';
        if (/OFFICE|ROOM|ห้อง/.test(n)) return 'office';
        if (/STAG|LANE/.test(n)) return 'staging';
        if (/WALL-INT|PARTITION/.test(n)) return 'wall';
        if (/WALL|ผนัง|OUTLINE|BUILD/.test(n)) return 'building';
        return 'bg';
    }
    function bbox(sh) {
        if (sh.circle) { var c = sh.circle; return [c[0] - c[2], c[1] - c[2], c[0] + c[2], c[1] + c[2]]; }
        var b = [1e18, 1e18, -1e18, -1e18]; sh.pts.forEach(function (p) { b[0] = Math.min(b[0], p[0]); b[1] = Math.min(b[1], p[1]); b[2] = Math.max(b[2], p[0]); b[3] = Math.max(b[3], p[1]); }); return b;
    }

    // ---------- AI reading of the sample picture (what the API would return). Drawing coords: x from the picture's left, y from the dock wall. ----------
    var AI_STEPS = ['อ่านตัวเลขบนเส้นบอกขนาด', 'หาขอบอาคาร ผนังกันไฟ ทางเชื่อม', 'แยกโซนจากสีและป้ายชื่อ', 'นับแถวชั้นวางในแต่ละโซน', 'หาประตู Dock ห้อง และพื้นที่พิเศษ'];
    var AI_SAMPLE = {
        px: { ox: 97, oy: 283, sx: 96 / 396, sy: 100 / 395 }, w: 290, l: 100, clear: 14, dockTop: true,
        dims: [['กว้าง', '96 + 90 + 96 ม. (3 อาคาร)'], ['ลึก', '25 × 4 = 100 ม.'], ['ความสูงใช้งาน', '14 ม.']],
        zones: [
            { code: 'FZ', name: 'ห้องแช่แข็ง', color: '#c93fd0', x: 0, y: 28, w: 24, l: 72, rows: 3, len: 68 },
            { code: 'RM', name: 'วัตถุดิบ', color: '#c8692c', x: 24, y: 20, w: 24, l: 80, rows: 4, len: 76 },
            { code: 'PM', name: 'บรรจุภัณฑ์', color: '#6a3a86', x: 48, y: 20, w: 48, l: 80, rows: 9, len: 76 },
            { code: 'FG1', name: 'สินค้าสำเร็จรูป อาคาร 2', color: '#3f8a56', x: 100, y: 20, w: 90, l: 80, rows: 15, len: 62 },
            { code: 'FG2', name: 'สินค้าสำเร็จรูป อาคาร 3', color: '#2f9b8e', x: 194, y: 20, w: 52, l: 80, rows: 11, len: 76 },
            { code: 'CPK', name: 'Co-pack', color: '#e0803e', x: 248, y: 55, w: 40, l: 45, rows: 7, len: 40 }],
        areas: [
            { kind: 'Staging', label: 'Loading FZ 12°C', x: 0, y: 0, w: 24, l: 15 }, { kind: 'Office', label: 'Ante room 0–5°C', x: 0, y: 15, w: 24, l: 13 },
            { kind: 'Staging', label: 'Dom. sorting', x: 195, y: 2, w: 29, l: 12 }, { kind: 'Office', label: 'Co-pack area', x: 248, y: 10, w: 40, l: 43 },
            { kind: 'Staging', label: 'Empty pallets', x: 77, y: 85, w: 18, l: 14.5 }, { kind: 'Staging', label: 'Empty pallets', x: 101, y: 85, w: 21, l: 14.5 },
            { kind: 'Walkway', label: 'ทางเชื่อม', x: 96.3, y: 0, w: 3.4, l: 100 }, { kind: 'Walkway', label: 'ทางเชื่อม', x: 190.3, y: 0, w: 3.4, l: 100 },
            { kind: 'Wall', x: 96, y: 0, w: 0.3, l: 100 }, { kind: 'Wall', x: 99.7, y: 0, w: 0.3, l: 100 }, { kind: 'Wall', x: 190, y: 0, w: 0.3, l: 100 }, { kind: 'Wall', x: 193.7, y: 0, w: 0.3, l: 100 }],
        docks: [8, 14.3, 39, 44.9, 51, 62.6, 68.6, 74.7, 80.7, 86.8, 92.9, 102.5, 108.6, 114.7, 121.4, 127.3, 133.3, 139.4, 145, 151, 157,
            197.6, 203.6, 209.7, 215.7, 221.8, 227.8, 233.9, 240, 246, 252, 257.7],
        warn: ['ทางเชื่อมระหว่างอาคาร 2 ช่องไม่มีตัวเลขในแบบ ประมาณจากสัดส่วนรูปได้กว้างช่องละ 4 ม.',
            'ประตู Dock นับได้ 32 บาน ตำแหน่งประมาณจากรูป คลาดได้ราว ±1 ม.',
            'ความลึกชั้นวางไม่มีในแบบ ใช้ค่ามาตรฐานแบบหลังชนหลัง 2.4 ม.',
            'แบบนี้ Dock อยู่ด้านบน ระบบหมุน 180° ให้ฝั่ง Dock อยู่ล่างตามผังของระบบ',
            'ลานจอดรถ จุด Packing และตู้สินค้าเสียหายอยู่นอกตัวอาคาร ไม่นำเข้า']
    };

    P.floorImport = function (page) {
        return {
            MAPS: MAPS, MAPCOL: MAPCOL,
            imp: { open: false, step: 1, kind: '', name: '', err: '', dxf: null, layers: [], unit: 6, rot: 0, img: null, mode: 'scale', pts: [], dist: 10, origin: null, keepOld: false, how: 'ai', ai: null, aiBusy: false, aiDone: 0, aiShow: true },
            bg: null, bgOn: true, bgOp: 0.55,
            bgKey: function () { return 'wms.floor.bg.' + (this.cfg.wh || ''); },
            bgInit: function () { try { var s = localStorage.getItem(this.bgKey()); if (s) this.bg = JSON.parse(s); } catch (e) { } },
            bgStore: function () { try { if (this.bg) localStorage.setItem(this.bgKey(), JSON.stringify(this.bg)); else localStorage.removeItem(this.bgKey()); } catch (e) { this.imp.err = 'ไฟล์ใหญ่เกินกว่าจะเก็บในเบราว์เซอร์'; } },
            openImport: function () { this.imp = Object.assign({}, this.imp, { open: true, step: 1, kind: '', name: '', err: '', dxf: null, layers: [], img: null, pts: [], origin: null, mode: 'scale', how: 'ai', ai: null, aiBusy: false, aiDone: 0 }); },
            pickFile: function (ev) {
                var self = this, f = ev.target.files && ev.target.files[0]; if (!f) return; ev.target.value = '';
                var ext = (f.name.split('.').pop() || '').toLowerCase(); self.imp.name = f.name; self.imp.err = '';
                if (f.size > 25 * 1024 * 1024) { self.imp.err = 'ไฟล์ใหญ่เกิน 25 MB'; return; }
                var rd = new FileReader();
                if (ext === 'dxf') {
                    rd.onload = function () {
                        var d = parseDxf(rd.result);
                        if (!d.shapes.length) { self.imp.err = 'ไม่พบเส้นในไฟล์ DXF นี้ (ถ้าเป็น DWG ให้ Save as DXF ก่อน)'; return; }
                        self.imp.dxf = d; self.imp.kind = 'dxf'; self.imp.unit = UNITS[d.units] ? d.units : 4;
                        self.imp.layers = Object.keys(d.layers).sort().map(function (n) { return { name: n, count: d.layers[n], map: guess(n) }; });
                        self.imp.step = 2;
                    };
                    rd.readAsText(f);
                } else if (['png', 'jpg', 'jpeg', 'svg', 'webp'].indexOf(ext) >= 0) {
                    rd.onload = function () {
                        var im = new Image(); im.onload = function () { self.imp.img = { src: rd.result, w: im.naturalWidth || 1000, h: im.naturalHeight || 700 }; self.imp.kind = 'img'; self.imp.step = 2; self.imp.mode = 'scale'; if (self.imp.how === 'ai') self.aiRead(); };
                        im.src = rd.result;
                    };
                    rd.readAsDataURL(f);
                } else if (ext === 'dwg') self.imp.err = 'DWG เปิดตรงไม่ได้ ให้ใช้ AutoCAD / DWG TrueView: Save as → DXF แล้วนำเข้าไฟล์ DXF';
                else if (ext === 'pdf') self.imp.err = 'PDF: ให้ export หน้าแบบเป็น PNG / JPG แล้วนำเข้า (หรือ DXF ถ้ามีไฟล์ CAD)';
                else self.imp.err = 'รองรับ DXF, SVG, PNG, JPG';
            },
            // ---------- DXF: geometry in metres, origin at the drawing's lower-left, optional 90° turns ----------
            dxfGeo: function () {
                var d = this.imp.dxf; if (!d) return null;
                var k = (UNITS[this.imp.unit] || UNITS[4])[1], rot = this.imp.rot, maps = {};
                this.imp.layers.forEach(function (l) { maps[l.name] = l.map; });
                var tr = function (p) { var x = p[0] * k, y = p[1] * k; for (var i = 0; i < rot; i += 90) { var t = x; x = y; y = -t; } return [x, y]; };
                var shapes = d.shapes.filter(function (s) { return maps[s.layer] !== 'skip'; }).map(function (s) {
                    var o = { layer: s.layer, map: maps[s.layer], closed: s.closed };
                    if (s.circle) { var c = tr([s.circle[0], s.circle[1]]); o.circle = [c[0], c[1], s.circle[2] * k]; } else o.pts = s.pts.map(tr);
                    return o;
                });
                var b = [1e18, 1e18, -1e18, -1e18], bb = null;
                shapes.forEach(function (s) { var q = bbox(s); s.bb = q; b = [Math.min(b[0], q[0]), Math.min(b[1], q[1]), Math.max(b[2], q[2]), Math.max(b[3], q[3])]; if (s.map === 'building') bb = bb ? [Math.min(bb[0], q[0]), Math.min(bb[1], q[1]), Math.max(bb[2], q[2]), Math.max(bb[3], q[3])] : q; });
                var ref = bb || b, ox = ref[0], oy = ref[1];
                shapes.forEach(function (s) {
                    if (s.circle) { s.circle[0] -= ox; s.circle[1] -= oy; } else s.pts = s.pts.map(function (p) { return [p[0] - ox, p[1] - oy]; });
                    s.bb = [s.bb[0] - ox, s.bb[1] - oy, s.bb[2] - ox, s.bb[3] - oy];
                });
                return { shapes: shapes, w: r2(ref[2] - ref[0]), l: r2(ref[3] - ref[1]), all: [b[0] - ox, b[1] - oy, b[2] - ox, b[3] - oy] };
            },
            // what the mapping will create
            dxfPlan: function () {
                var g = this.dxfGeo(); if (!g) return null;
                var els = [], racks = 0, walls = 0, skipped = 0;
                g.shapes.forEach(function (s) {
                    var q = s.bb, w = r2(q[2] - q[0]), l = r2(q[3] - q[1]);
                    if (s.map === 'column') els.push({ kind: 'Column', x: r2(q[0]), y: r2(q[1]), w: Math.max(0.2, w), l: Math.max(0.2, l) });
                    else if (s.map === 'dock' && s.closed) els.push({ kind: 'Dock', x: r2(q[0]), y: Math.max(0, r2(q[1])), w: w, l: Math.max(0.6, Math.min(1.5, l)) });
                    else if ((s.map === 'office' || s.map === 'staging') && s.closed) els.push({ kind: s.map === 'office' ? 'Office' : 'Staging', x: r2(q[0]), y: r2(q[1]), w: w, l: l });
                    else if (s.map === 'rack' && s.closed) racks++;
                    else if (s.map === 'wall' && s.pts) {
                        for (var i = 0; i + 1 < s.pts.length + (s.closed ? 1 : 0); i++) {
                            var a = s.pts[i], b = s.pts[(i + 1) % s.pts.length], dx = Math.abs(a[0] - b[0]), dy = Math.abs(a[1] - b[1]);
                            if (dx < 0.05 && dy > 0.2) { els.push({ kind: 'Wall', x: r2(a[0] - 0.12), y: r2(Math.min(a[1], b[1])), w: 0.25, l: r2(dy) }); walls++; }
                            else if (dy < 0.05 && dx > 0.2) { els.push({ kind: 'Wall', x: r2(Math.min(a[0], b[0])), y: r2(a[1] - 0.12), w: r2(dx), l: 0.25 }); walls++; }
                            else skipped++;
                        }
                    }
                });
                var count = function (k) { return els.filter(function (e) { return e.kind === k; }).length; };
                return { geo: g, els: els, racks: racks, skipped: skipped, n: { Wall: walls, Column: count('Column'), Dock: count('Dock'), Office: count('Office'), Staging: count('Staging') } };
            },
            dxfPreviewSvg: function () {
                var g = this.dxfGeo(); if (!g) return '';
                return this.shapesSvg(g.shapes, g.l, 1, true);
            },
            dxfViewBox: function () { var g = this.dxfGeo(); if (!g) return '0 0 10 10'; var a = g.all, m = 2; return (a[0] - m) + ' ' + (g.l - a[3] - m) + ' ' + (a[2] - a[0] + m * 2) + ' ' + (a[3] - a[1] + m * 2); },
            shapesSvg: function (shapes, L, op, color) {
                var o = [];
                shapes.forEach(function (s) {
                    var c = color ? MAPCOL[s.map] : '#5b6b86', sw = s.map === 'building' || s.map === 'wall' ? 0.12 : 0.06;
                    if (s.circle) o.push('<circle cx="' + r2(s.circle[0]) + '" cy="' + r2(L - s.circle[1]) + '" r="' + r2(s.circle[2]) + '" fill="none" stroke="' + c + '" stroke-width="' + sw + '"/>');
                    else o.push('<poly' + (s.closed ? 'gon' : 'line') + ' points="' + s.pts.map(function (p) { return r2(p[0]) + ',' + r2(L - p[1]); }).join(' ') + '" fill="' + (color && s.closed && s.map !== 'building' && s.map !== 'bg' ? c : 'none') + '" fill-opacity=".18" stroke="' + c + '" stroke-width="' + sw + '"/>');
                });
                return o.join('');
            },
            // ---------- image: scale by two points, then origin ----------
            imgClick: function (ev) {
                var im = this.imp.img, box = ev.currentTarget.getBoundingClientRect(), x = (ev.clientX - box.left) / box.width * im.w, y = (ev.clientY - box.top) / box.height * im.h;
                if (this.imp.mode === 'scale') { if (this.imp.pts.length >= 2) this.imp.pts = []; this.imp.pts.push([x, y]); if (this.imp.pts.length === 2) this.imp.mode = 'origin'; }
                else this.imp.origin = [x, y];
            },
            mark: function (p) { var im = this.imp.img; return 'left:' + (p[0] / im.w * 100) + '%;top:' + (p[1] / im.h * 100) + '%'; },
            imgScale: function () { var p = this.imp.pts; if (p.length < 2 || !(+this.imp.dist > 0)) return 0; var d = Math.hypot(p[0][0] - p[1][0], p[0][1] - p[1][1]); return d > 0 ? +this.imp.dist / d : 0; },
            imgSize: function () { var s = this.imgScale(), o = this.imp.origin, im = this.imp.img; if (!s || !o) return null; return { w: r2((im.w - o[0]) * s), l: r2(o[1] * s) }; },
            canImport: function () { if (this.imp.kind === 'img' && this.imp.how === 'ai') return !!this.imp.ai && !this.imp.aiBusy; return this.imp.kind === 'dxf' ? !!this.imp.dxf : (this.imgScale() > 0 && !!this.imp.origin); },
            // ---------- AI: read the picture (mockup: stored reading of the sample, ~3 s of progress) ----------
            AI_STEPS: AI_STEPS,
            aiRead: function () {
                var self = this; self.imp.how = 'ai'; if (self.imp.ai || self.imp.aiBusy) return;
                self.imp.aiBusy = true; self.imp.aiDone = 0;
                var t = setInterval(function () {
                    self.imp.aiDone++;
                    if (self.imp.aiDone >= AI_STEPS.length) {
                        clearInterval(t); var a = JSON.parse(JSON.stringify(AI_SAMPLE));
                        a.zones.forEach(function (z) { z.on = true; }); self.imp.ai = a; self.imp.aiBusy = false;
                    }
                }, 650);
            },
            aiCount: function () {
                var a = this.imp.ai; if (!a) return null; var n = function (k) { return a.areas.filter(function (x) { return x.kind === k; }).length; };
                var zs = a.zones.filter(function (z) { return z.on; });
                return { zones: zs.length, rows: zs.reduce(function (t, z) { return t + z.rows; }, 0), docks: a.docks.length, rooms: n('Office') + n('Staging'), walls: n('Wall'), walks: n('Walkway'),
                    link: Math.min(a.docks.length, this.docks.length), add: Math.max(0, a.docks.length - this.docks.length) };
            },
            // what the AI saw, drawn over the picture (picture pixels)
            aiOverlay: function () {
                var a = this.imp.ai; if (!a || !this.imp.aiShow) return ''; var q = a.px, o = [];
                var box = function (x, y, w, l, c, op, dash, txt) {
                    var X = q.ox + x / q.sx, Y = q.oy + y / q.sy, W = w / q.sx, H = l / q.sy;
                    o.push('<rect x="' + r2(X) + '" y="' + r2(Y) + '" width="' + r2(W) + '" height="' + r2(H) + '" fill="' + c + '" fill-opacity="' + op + '" stroke="' + c + '" stroke-width="2"' + (dash ? ' stroke-dasharray="6 4"' : '') + '/>');
                    if (txt) o.push('<text x="' + r2(X + 4) + '" y="' + r2(Y + 14) + '" font-size="13" font-weight="700" fill="' + c + '" paint-order="stroke" stroke="#fff" stroke-width="3">' + esc(txt) + '</text>');
                };
                a.zones.forEach(function (z) {
                    if (!z.on) return; box(z.x, z.y, z.w, z.l, z.color, 0.12, true, z.code + ' · ' + z.rows + ' แถว');
                    for (var i = 0; i < z.rows; i++) { var cx = z.x + (i + 0.5) * z.w / z.rows; box(cx - 1.2, z.y + (z.l - z.len) / 2, 2.4, z.len, z.color, 0.45, false, ''); }
                });
                a.areas.forEach(function (e) { var c = e.kind === 'Wall' ? '#c0392b' : e.kind === 'Walkway' ? '#1d9e75' : e.kind === 'Office' ? '#2f6fd0' : '#d99a00'; box(e.x, e.y, e.w, e.l, c, e.kind === 'Wall' ? 1 : 0.15, e.kind === 'Walkway', e.kind === 'Wall' || e.kind === 'Walkway' ? '' : e.label); });
                a.docks.forEach(function (x) { box(x - 1.6, -3.2, 3.2, 3.2, '#1d9e75', 0.55, false, ''); });
                return o.join('');
            },
            // ---------- apply ----------
            doImport: function () {
                var self = this; if (!self.canImport()) return;
                if (self.imp.kind === 'img' && self.imp.how === 'ai') return self.aiApply();
                if (self.imp.kind === 'img') {
                    var s = self.imgScale(), o = self.imp.origin, sz = self.imgSize(), im = self.imp.img;
                    self.bg = { kind: 'img', name: self.imp.name, src: im.src, w: im.w, h: im.h, s: s, ox: o[0], oy: o[1] };
                    if (sz && sz.w > 1 && sz.l > 1) { self.w = sz.w; self.l = sz.l; }
                    self.bgStore(); self.imp.open = false; self.bgOn = true;
                    oms.toast('วางแบบเป็นพื้นหลังแล้ว ลากวางผนัง Dock เสา ทับแบบได้เลย');
                    return;
                }
                var pl = self.dxfPlan(), g = pl.geo;
                self.bg = { kind: 'dxf', name: self.imp.name, shapes: g.shapes.map(function (x) { return { map: x.map, closed: x.closed, pts: x.pts, circle: x.circle }; }) };
                self.w = Math.max(5, Math.ceil(g.w)); self.l = Math.max(5, Math.ceil(g.l));
                if (!self.imp.keepOld) self.els = self.els.filter(function (e) { return e.kind === 'Label' || e.kind === 'Walkway' || e.kind === 'Charger' || e.kind === 'Lift' || e.kind === 'Ramp' || e.kind === 'Stair'; });
                var docks = self.docks.slice().sort(function (a, b) { return a.code < b.code ? -1 : 1; }), used = {};
                self.els.forEach(function (e) { if (e.dockId) used[e.dockId] = 1; });
                pl.els.slice().sort(function (a, b) { return a.x - b.x; }).forEach(function (e) {
                    var n = { id: null, kind: e.kind, label: '', x: e.x, y: e.y, w: e.w, l: e.l, rotation: 0, dockId: '', color: '' };
                    if (e.kind === 'Dock') { var d = docks.filter(function (k) { return !used[k.id]; })[0]; if (d) { n.dockId = d.id; n.label = d.code; used[d.id] = 1; } }
                    self.clamp(n); self.els.push(n);
                });
                self.bgStore(); self.imp.open = false; self.bgOn = true;
                var unlinked = self.els.filter(function (e) { return e.kind === 'Dock' && !e.dockId; }).length;
                oms.toast('นำเข้าแล้ว: ผนัง ' + pl.n.Wall + ' · เสา ' + pl.n.Column + ' · Dock ' + pl.n.Dock + ' · ห้อง ' + (pl.n.Office + pl.n.Staging) + (unlinked ? ' · Dock ' + unlinked + ' ประตูยังไม่ได้ผูกช่องโหลด' : '') + ' · กดบันทึกเพื่อเก็บ');
            },
            // AI reading -> layout. The plan is turned so the dock wall is at y = 0 (picture with docks on top -> 180°: X = W - x).
            aiApply: function () {
                var self = this, a = self.imp.ai, W = +a.w, L = +a.l, flip = a.dockTop;
                var X = function (x, w) { return r2(flip ? W - x - (w || 0) : x); };
                self.w = W; self.l = L; self.sel = null;
                if (!self.imp.keepOld) {
                    self.els = self.els.filter(function (e) { return e.kind === 'Label' || e.kind === 'Charger' || e.kind === 'Lift' || e.kind === 'Ramp' || e.kind === 'Stair'; });
                    self.zones.forEach(function (z) { if (z.id) { z.x = null; z.y = null; z.w = null; z.l = null; } });
                    self.runs = [];
                }
                self.zones = self.zones.filter(function (z) { return z.id; });
                a.zones.forEach(function (z) {
                    if (!z.on) return;
                    self.zones.push({ id: null, draft: true, code: z.code, name: z.name, x: X(z.x, z.w), y: z.y, w: z.w, l: z.l, color: z.color });
                    for (var i = 0; i < z.rows; i++) {
                        var cx = z.x + (i + 0.5) * z.w / z.rows;
                        self.runs.push({ draft: true, code: z.code + '-' + String(i + 1).padStart(2, '0'), aisle: String(i + 1).padStart(2, '0'), x: r2((flip ? W - cx : cx) + 1.2), y: r2(z.y + (z.l - z.len) / 2), dir: 0, len: z.len, depth: 2.4, racks: Math.floor(z.len / 2.7), levels: 6, generated: false });
                    }
                });
                a.areas.forEach(function (e) { var n = { id: null, kind: e.kind, label: e.label || '', x: X(e.x, e.w), y: e.y, w: e.w, l: e.l, rotation: 0, dockId: '', color: '' }; self.clamp(n); self.els.push(n); });
                var docks = self.docks.slice().sort(function (p, q) { return p.code < q.code ? -1 : 1; }), used = {}, k = docks.length;
                self.els.forEach(function (e) { if (e.dockId) used[e.dockId] = 1; });
                a.docks.map(function (x) { return X(x - 1.6, 3.2); }).sort(function (p, q) { return p - q; }).forEach(function (x) {
                    var n = { id: null, kind: 'Dock', label: '', x: x, y: 0, w: 3.2, l: 1.2, rotation: 0, dockId: '', color: '' };
                    var d = docks.filter(function (q) { return !used[q.id]; })[0];
                    if (d) { n.dockId = d.id; n.label = d.code; used[d.id] = 1; } else { k++; n.label = 'D' + String(k).padStart(2, '0') + ' ใหม่'; }
                    self.els.push(n);
                });
                var im = self.imp.img, q = a.px;
                self.bg = { kind: 'img', name: self.imp.name, src: im.src, w: im.w, h: im.h, s: q.sx, sy: q.sy, ox: q.ox, oy: q.oy, flip: flip, W: W };
                self.bgOp = 0.3; self.bgStore(); self.imp.open = false; self.bgOn = false;  // the layout is built; the picture stays one click away
                var c = self.aiCount();
                oms.toast('สร้างผังจากแบบแล้ว: ' + W + ' × ' + L + ' ม. · โซนใหม่ ' + c.zones + ' · ร่างแถวชั้นวาง ' + c.rows + ' · Dock ' + c.docks + ' · ห้อง/พื้นที่ ' + c.rooms + ' · ตรวจแล้วกดบันทึก');
            },
            clearBg: function () { var self = this; oms.ask({ title: 'เอาแบบพื้นหลังออก?', message: 'ของที่วางบนผังแล้วยังอยู่ครบ', ok: 'เอาออก', cancel: 'ไม่เอาออก', danger: true }).then(function (y) { if (y) { self.bg = null; self.bgStore(); } }); },
            bgSvg: function () {
                var b = this.bg; if (!b || !this.bgOn) return '';
                if (b.kind === 'img' && b.flip) { var sy = b.sy || b.s;
                    return '<image href="' + b.src + '" width="' + b.w + '" height="' + b.h + '" opacity="' + this.bgOp + '" preserveAspectRatio="none" transform="matrix(' + (-b.s) + ' 0 0 ' + (-sy) + ' ' + r2(b.W + b.ox * b.s) + ' ' + r2(this.l + b.oy * sy) + ')"/>'; }
                if (b.kind === 'img') return '<image href="' + b.src + '" x="' + r2(-b.ox * b.s) + '" y="' + r2(this.l - b.oy * b.s) + '" width="' + r2(b.w * b.s) + '" height="' + r2(b.h * b.s) + '" opacity="' + this.bgOp + '" preserveAspectRatio="none"/>';
                return '<g opacity="' + this.bgOp + '">' + this.shapesSvg(b.shapes, this.l, 1, false) + '</g>';
            },
        };
    };
})();
