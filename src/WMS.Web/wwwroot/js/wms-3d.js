// Warehouse 3D view (ADR-021, v2 "real racking" after Nut007 2026-12-16): building shell, floor markings,
// dock doors with trucks by live dock state, staging lanes, office, columns, chargers, equipment (IP cameras,
// temperature sensors, forklifts) and selective pallet racking built from the locations themselves (blue
// uprights + orange beams per level, wooden pallet and a carton load whose height follows the bin fill).
// Instanced meshes keep 10k+ bins at a handful of draw calls.
// Warehouse axes: X east, Y north (into the building from the dock wall), Z up (metres). Three.js: x = X, y = Z, z = -Y.
// window.wms3d.create(el, { onPick(loc), onHover(loc, x, y, dock, eq), onDock(dock), onEquip(eq), theme, keepView })
//   view.setScene({ layout, zones, locs, elements, docks, equipment }, colorOf) · recolor · highlight(ids) · flyTo(ids, cover)
//   view.flyToPoint(x, y, z) · reset() · top() · spin(on) · setTheme(t) · setDocks(docks) · setEquipment(list) · ghost(slots) · resize()
import * as THREE from 'three';
import { OrbitControls } from 'three/addons/OrbitControls.js';

const THEMES = {
    dark: { floor: 0x1b2333, yard: 0x10151f, line: 0x2a3650, wall: 0x6f86b3, wallOp: 0.16, roofEdge: 0x3cc8ff, text: '#e7eef9', textBg: 'rgba(8,14,28,.85)', dim: 0x2a3347, hemi: [0xbfd4ff, 0x10151f, 1.0], sun: 1.6, paint: 0xd9b23a, upright: 0x2f6fd0, beam: 0xff8a3d },
    light: { floor: 0xdfe3ea, yard: 0xb9bfc9, line: 0xc6ccd6, wall: 0x8a96aa, wallOp: 0.22, roofEdge: 0x0a7cc4, text: '#0d1a2f', textBg: 'rgba(255,255,255,.92)', dim: 0xd5dae3, hemi: [0xffffff, 0x9aa3b5, 1.15], sun: 1.5, paint: 0xe0b021, upright: 0x2059b3, beam: 0xe8691e },
};
const DOCK = { Free: '#35d07f', Waiting: '#ffb020', Loading: '#3cc8ff', Ready: '#b48cff', Blocked: '#ff5a5f' };
const DOCK_TH = { Free: 'ว่าง', Waiting: 'รอเข้าประตู', Loading: 'กำลังโหลด', Ready: 'ปิดตู้ รอออก', Blocked: 'งดใช้' };
const STATE = { ok: '#35d07f', warn: '#ffb020', error: '#ff5a5f', offline: '#8d9fbe' };
const EDGE = 0x3cc8ff;
const rad = d => d * Math.PI / 180;

function sign(text, o) {
    o = o || {};
    const c = document.createElement('canvas'), g = c.getContext('2d'), f = o.size || 44, pad = o.bg ? 18 : 8;
    const font = (o.weight || 600) + ' ' + f + 'px "Barlow Condensed", Anuphan, sans-serif';
    g.font = font;
    c.width = Math.ceil(g.measureText(text).width) + pad * 2 + (o.dot ? f * 0.8 : 0); c.height = f + pad * 1.4;
    g.font = font;
    if (o.bg) { g.fillStyle = o.bg; g.beginPath(); g.roundRect(2, 2, c.width - 4, c.height - 4, 10); g.fill(); if (o.border) { g.strokeStyle = o.border; g.lineWidth = 3; g.stroke(); } }
    let x = pad;
    if (o.dot) { g.fillStyle = o.dot; g.beginPath(); g.arc(x + f * 0.25, c.height / 2, f * 0.22, 0, Math.PI * 2); g.fill(); x += f * 0.8; }
    g.fillStyle = o.color || '#fff'; g.textBaseline = 'middle'; g.fillText(text, x, c.height / 2 + 2);
    const tex = new THREE.CanvasTexture(c); tex.colorSpace = THREE.SRGBColorSpace; tex.anisotropy = 4;
    const s = new THREE.Sprite(new THREE.SpriteMaterial({ map: tex, depthTest: o.depth !== false, transparent: true }));
    const h = o.h || 0.7; s.scale.set(c.width / c.height * h, h, 1); s.renderOrder = 10;
    return s;
}

// flat painted text lying on the floor
function floorText(text, color, h) {
    const c = document.createElement('canvas'), g = c.getContext('2d'), f = 64;
    const font = '700 ' + f + 'px "Barlow Condensed", Anuphan, sans-serif';
    g.font = font; c.width = Math.ceil(g.measureText(text).width) + 16; c.height = f + 16;
    g.font = font; g.fillStyle = color; g.textBaseline = 'middle'; g.fillText(text, 8, c.height / 2);
    const tex = new THREE.CanvasTexture(c); tex.colorSpace = THREE.SRGBColorSpace;
    const m = new THREE.Mesh(new THREE.PlaneGeometry(c.width / c.height * h, h), new THREE.MeshBasicMaterial({ map: tex, transparent: true, depthWrite: false }));
    m.rotation.x = -Math.PI / 2; m.userData.w = c.width / c.height * h; return m;
}

// carton seams + tape, multiplied by the instance colour
function cartonTexture() {
    const c = document.createElement('canvas'); c.width = c.height = 128; const g = c.getContext('2d');
    g.fillStyle = '#fff'; g.fillRect(0, 0, 128, 128);
    g.strokeStyle = 'rgba(0,0,0,.30)'; g.lineWidth = 3;
    for (let i = 0; i <= 128; i += 42.6) { g.beginPath(); g.moveTo(0, i); g.lineTo(128, i); g.stroke(); }
    for (let r = 0; r < 3; r++) for (let i = (r % 2) * 32; i <= 128; i += 64) { g.beginPath(); g.moveTo(i, r * 42.6); g.lineTo(i, r * 42.6 + 42.6); g.stroke(); }
    g.fillStyle = 'rgba(0,0,0,.12)'; for (let r = 0; r < 3; r++) g.fillRect(0, r * 42.6 + 18, 128, 5);
    const t = new THREE.CanvasTexture(c); t.colorSpace = THREE.SRGBColorSpace; return t;
}

function stripeTexture(a, b) {
    const c = document.createElement('canvas'); c.width = c.height = 64; const g = c.getContext('2d');
    g.fillStyle = a; g.fillRect(0, 0, 64, 64); g.fillStyle = b;
    for (let i = -64; i < 128; i += 22) { g.beginPath(); g.moveTo(i, 0); g.lineTo(i + 11, 0); g.lineTo(i + 11 - 64, 64); g.lineTo(i - 64, 64); g.fill(); }
    const t = new THREE.CanvasTexture(c); t.wrapS = t.wrapT = THREE.RepeatWrapping; t.colorSpace = THREE.SRGBColorSpace; return t;
}

function create(el, opts) {
    opts = opts || {};
    let themeName = THEMES[opts.theme] ? opts.theme : 'dark', T = Object.assign({}, THEMES[themeName], opts.palette || {});
    const renderer = new THREE.WebGLRenderer({ antialias: true, alpha: true, preserveDrawingBuffer: true });
    renderer.setPixelRatio(Math.min(2, window.devicePixelRatio || 1));
    renderer.setClearColor(0x000000, 0);
    renderer.shadowMap.enabled = true; renderer.shadowMap.type = THREE.PCFSoftShadowMap;
    renderer.outputColorSpace = THREE.SRGBColorSpace;
    el.appendChild(renderer.domElement);
    const scene = new THREE.Scene();
    const camera = new THREE.PerspectiveCamera(40, 1, 0.1, 3000);
    const hemi = new THREE.HemisphereLight(); scene.add(hemi);
    const sun = new THREE.DirectionalLight(0xffffff, 1.5); sun.castShadow = true; sun.shadow.mapSize.set(2048, 2048); sun.shadow.bias = -0.0006; sun.shadow.normalBias = 0.02;
    scene.add(sun); scene.add(sun.target);
    const controls = new OrbitControls(camera, renderer.domElement);
    controls.enableDamping = true; controls.dampingFactor = 0.12; controls.maxPolarAngle = Math.PI * 0.49; controls.screenSpacePanning = false;
    controls.autoRotateSpeed = 0.6;

    const world = new THREE.Group(); scene.add(world);
    const dockGroup = new THREE.Group(), eqGroup = new THREE.Group(), lvGroup = new THREE.Group();
    let levels = [], lvActive = 'all';
    let pick = null, loads = null, pallets = null, locs = [], index = new Map(), colors = [], hl = null, edges = null, ghostMesh = null;
    let size = { width: 60, length: 40, height: 10 }, data = null, colorFn = null, dockObjs = [], eqObjs = [], blink = [], dockEls = [];
    const slotM = [];
    let frame = 0, anim = null, spinning = false;
    const kick = () => { if (!frame) frame = requestAnimationFrame(tick); };
    function tick(now) {
        frame = 0;
        let moving = controls.update();
        if (anim) {
            const t = Math.min(1, (performance.now() - anim.t0) / anim.ms), e = 1 - Math.pow(1 - t, 3);
            camera.position.lerpVectors(anim.p0, anim.p1, e); controls.target.lerpVectors(anim.c0, anim.c1, e);
            if (t >= 1) anim = null; moving = true;
        }
        if (blink.length) { const on = Math.floor((now || performance.now()) / 600) % 2 === 0; blink.forEach(m => { m.material.opacity = on ? 1 : 0.2; }); }
        renderer.render(scene, camera);
        if (moving || anim || spinning || blink.length) kick();
    }
    controls.addEventListener('change', kick);

    function applyLights() { hemi.color.set(T.hemi[0]); hemi.groundColor.set(T.hemi[1]); hemi.intensity = T.hemi[2]; sun.intensity = T.sun; }
    applyLights();

    let mats = null;
    function makeMats() {
        const dark = themeName === 'dark';
        mats = {
            floor: new THREE.MeshStandardMaterial({ color: T.floor, roughness: 0.92 }),
            yard: new THREE.MeshStandardMaterial({ color: T.yard, roughness: 1 }),
            wall: new THREE.MeshStandardMaterial({ color: T.wall, transparent: true, opacity: T.wallOp, roughness: 0.6, depthWrite: false, side: THREE.DoubleSide }),
            wallLow: new THREE.MeshStandardMaterial({ color: T.wall, roughness: 0.8 }),
            upright: new THREE.MeshStandardMaterial({ color: T.upright, roughness: 0.45, metalness: 0.35 }),
            beam: new THREE.MeshStandardMaterial({ color: T.beam, roughness: 0.45, metalness: 0.3 }),
            pallet: new THREE.MeshStandardMaterial({ color: 0xffffff, roughness: 0.9 }),
            load: new THREE.MeshStandardMaterial({ color: 0xffffff, map: cartonTexture(), roughness: 0.75 }),
            pick: new THREE.MeshBasicMaterial({ visible: false }),
            column: new THREE.MeshStandardMaterial({ color: dark ? 0x55627c : 0x9aa3b2, roughness: 0.7 }),
            stripe: new THREE.MeshStandardMaterial({ map: stripeTexture('#f2c230', '#1d1d1d'), roughness: 0.6 }),
            office: new THREE.MeshStandardMaterial({ color: dark ? 0x7aa7d6 : 0x9fc4e8, transparent: true, opacity: 0.35, roughness: 0.2, metalness: 0.1 }),
            officeRoof: new THREE.MeshStandardMaterial({ color: dark ? 0x2b3a55 : 0xcfd6e0, roughness: 0.7 }),
            trailer: new THREE.MeshStandardMaterial({ color: 0xf2f4f7, roughness: 0.5, metalness: 0.15 }),
            cab: new THREE.MeshStandardMaterial({ color: 0x2c5aa0, roughness: 0.4, metalness: 0.3 }),
            glass: new THREE.MeshStandardMaterial({ color: 0x0d1520, metalness: 0.6, roughness: 0.2 }),
            tyre: new THREE.MeshStandardMaterial({ color: 0x1a1a1a, roughness: 0.9 }),
            door: new THREE.MeshStandardMaterial({ color: dark ? 0x3a465c : 0x8c95a5, roughness: 0.5, metalness: 0.4 }),
            shutter: new THREE.MeshStandardMaterial({ color: dark ? 0x55627c : 0xb9c1cd, metalness: 0.5, roughness: 0.4 }),
            steel: new THREE.MeshStandardMaterial({ color: 0x4a5161, metalness: 0.6, roughness: 0.5 }),
            fork: new THREE.MeshStandardMaterial({ color: 0xf2a516, roughness: 0.5, metalness: 0.2 }),
            dark: new THREE.MeshStandardMaterial({ color: 0x23272f, roughness: 0.6, metalness: 0.3 }),
            camBody: new THREE.MeshStandardMaterial({ color: 0xeef1f5, roughness: 0.4, metalness: 0.2 }),
        };
    }
    makeMats();

    const box = new THREE.BoxGeometry(1, 1, 1);
    function mesh(geo, mat, x, y, z, sx, sy, sz) {
        const m = new THREE.Mesh(geo || box, mat); m.position.set(x, y, z); m.scale.set(sx, sy, sz);
        m.castShadow = true; m.receiveShadow = true; return m;
    }
    function flat(w, l, color, op) {
        const m = new THREE.Mesh(new THREE.PlaneGeometry(w, l), new THREE.MeshBasicMaterial({ color, transparent: true, opacity: op, depthWrite: false }));
        m.rotation.x = -Math.PI / 2; return m;
    }
    function flatRect(x, y, w, l, color, op) { const m = flat(w, l, color, op); m.position.set(x + w / 2, 0.012, -(y + l / 2)); return m; }
    function paintRect(x, y, w, l, color, t) {
        t = t || 0.1; const g = new THREE.Group(), mat = new THREE.MeshBasicMaterial({ color });
        [[x, y, w, t], [x, y + l - t, w, t], [x, y, t, l], [x + w - t, y, t, l]].forEach(r => {
            const m = new THREE.Mesh(new THREE.PlaneGeometry(r[2], r[3]), mat); m.rotation.x = -Math.PI / 2; m.position.set(r[0] + r[2] / 2, 0.014, -(r[1] + r[3] / 2)); g.add(m);
        });
        return g;
    }

    // ---------- building ----------
    function buildShell(W, Lg, H) {
        const floor = new THREE.Mesh(new THREE.PlaneGeometry(W, Lg), mats.floor); floor.rotation.x = -Math.PI / 2; floor.position.set(W / 2, 0, -Lg / 2); floor.receiveShadow = true; world.add(floor);
        const yard = new THREE.Mesh(new THREE.PlaneGeometry(W + 40, 28), mats.yard); yard.rotation.x = -Math.PI / 2; yard.position.set(W / 2, -0.01, 14); yard.receiveShadow = true; world.add(yard);
        const pts = [];
        for (let x = 5; x < W; x += 5) pts.push(x, 0.006, 0, x, 0.006, -Lg);
        for (let y = 5; y < Lg; y += 5) pts.push(0, 0.006, -y, W, 0.006, -y);
        const gg = new THREE.BufferGeometry(); gg.setAttribute('position', new THREE.Float32BufferAttribute(pts, 3));
        world.add(new THREE.LineSegments(gg, new THREE.LineBasicMaterial({ color: T.line, transparent: true, opacity: 0.6 })));
        const t = 0.25;
        world.add(mesh(null, mats.wall, W / 2, H / 2, -Lg - t / 2, W + t * 2, H, t));
        world.add(mesh(null, mats.wall, -t / 2, H / 2, -Lg / 2, t, H, Lg));
        world.add(mesh(null, mats.wallLow, W + t / 2, 0.55, -Lg / 2, t, 1.1, Lg));
        const e = new THREE.LineSegments(new THREE.EdgesGeometry(new THREE.BoxGeometry(W, H, Lg)), new THREE.LineBasicMaterial({ color: T.roofEdge, transparent: true, opacity: 0.35 }));
        e.position.set(W / 2, H / 2, -Lg / 2); world.add(e);
    }
    const frontWall = (x0, x1) => mesh(null, mats.wallLow, (x0 + x1) / 2, 0.55, 0.125, x1 - x0, 1.1, 0.25);

    // ---------- racking from locations ----------
    // Rack = first two code segments (aisle-rack). Local u runs along the beams, v across the rack depth.
    // Uprights stand at every bay end (front + back), beams pair up on every level above the floor.
    function buildRacks() {
        const groups = new Map();
        locs.forEach((L, i) => { const p = (L.c || '').split('-'), key = p.length >= 3 ? p[0] + '-' + p[1] : L.c; (groups.get(key) || groups.set(key, []).get(key)).push(i); });
        const up = [], bm = [], brace = [], aisles = new Map(), d = new THREE.Object3D();
        groups.forEach(ids => {
            const L0 = locs[ids[0]], a = rad(90 - (+L0.rot || 0));
            const ux = Math.cos(a), uz = -Math.sin(a), vx = Math.sin(a), vz = Math.cos(a);
            const U = L => (+L.x) * ux + (-L.y) * uz, V = L => (+L.x) * vx + (-L.y) * vz;
            let u0 = 1e9, u1 = -1e9, v0 = 1e9, v1 = -1e9, top = 0; const lv = new Set();
            ids.forEach(i => { const L = locs[i], u = U(L), v = V(L);
                u0 = Math.min(u0, u - L.l / 200); u1 = Math.max(u1, u + L.l / 200); v0 = Math.min(v0, v - L.w / 200); v1 = Math.max(v1, v + L.w / 200);
                lv.add(Math.round(+L.h0 * 100) / 100); top = Math.max(top, +L.h0 + L.h / 100); });
            const P = (u, v, y) => new THREE.Vector3(u * ux + v * vx, y, u * uz + v * vz);
            const cuts = new Set([+u0.toFixed(2), +u1.toFixed(2)]);
            ids.forEach(i => { const L = locs[i], u = U(L); cuts.add(+(u - L.l / 200).toFixed(1)); });
            const frames = [...cuts].sort((p, q) => p - q).filter((u, k, arr) => k === 0 || u - arr[k - 1] > 0.3);
            const H = top + 0.15;
            frames.forEach(u => [v0, v1].forEach(v => { d.position.copy(P(u, v, H / 2)); d.rotation.set(0, a, 0); d.scale.set(0.09, H, 0.09); d.updateMatrix(); up.push(d.matrix.clone()); }));
            frames.forEach(u => { let y = 0.15, s = 0; while (y < H - 0.3) { const y2 = Math.min(H - 0.1, y + 1.0), p1 = P(u, s ? v0 : v1, y), p2 = P(u, s ? v1 : v0, y2); brace.push(p1.x, p1.y, p1.z, p2.x, p2.y, p2.z); y = y2; s = 1 - s; } });
            const levels = [...lv].sort((p, q) => p - q);
            for (let k = 0; k + 1 < frames.length; k++) levels.forEach(h => { if (h < 0.05) return; [v0 + 0.03, v1 - 0.03].forEach(v => {
                d.position.copy(P((frames[k] + frames[k + 1]) / 2, v, h - 0.06)); d.rotation.set(0, a, 0); d.scale.set(frames[k + 1] - frames[k] - 0.09, 0.12, 0.06); d.updateMatrix(); bm.push(d.matrix.clone()); }); });
            const aisle = (L0.c || '').split('-')[0], list = aisles.get(aisle) || [];
            list.push(P(u0 - 0.7, (v0 + v1) / 2, H + 0.9), P(u1 + 0.7, (v0 + v1) / 2, H + 0.9)); aisles.set(aisle, list);
        });
        const inst = (mat, list) => { if (!list.length) return; const m = new THREE.InstancedMesh(box, mat, list.length); list.forEach((x, i) => m.setMatrixAt(i, x)); m.castShadow = m.receiveShadow = true; m.instanceMatrix.needsUpdate = true; world.add(m); };
        inst(mats.upright, up); inst(mats.beam, bm);
        if (brace.length) { const bg = new THREE.BufferGeometry(); bg.setAttribute('position', new THREE.Float32BufferAttribute(brace, 3)); world.add(new THREE.LineSegments(bg, new THREE.LineBasicMaterial({ color: T.upright }))); }
        // aisle signs hanging over both ends of each aisle (the two points furthest apart)
        aisles.forEach((pts, aisle) => {
            let best = [pts[0], pts[1]], bd = -1;
            for (let i = 0; i < pts.length; i++) for (let j = i + 1; j < pts.length; j++) { const dd = pts[i].distanceTo(pts[j]); if (dd > bd) { bd = dd; best = [pts[i], pts[j]]; } }
            best.forEach(p => { const s = sign('AISLE ' + aisle, { bg: T.textBg, color: T.text, border: themeName === 'dark' ? 'rgba(60,200,255,.7)' : 'rgba(10,124,196,.6)', h: 0.75, weight: 700 }); s.position.copy(p); world.add(s); });
        });
    }

    // per slot: invisible pick box (full slot), wooden pallet + carton load sized by fill when it has stock
    function buildSlots() {
        const n = locs.length; slotM.length = 0;
        pick = new THREE.InstancedMesh(box, mats.pick, n);
        pallets = new THREE.InstancedMesh(box, mats.pallet, n); pallets.castShadow = pallets.receiveShadow = true;
        loads = new THREE.InstancedMesh(box, mats.load, n); loads.castShadow = loads.receiveShadow = true;
        const stacks = new Map();
        locs.forEach((L, i) => { const p = (L.c || '').split('-'), k = p[0] + '-' + p[1] + '-' + (p[3] || '') + '|' + Math.round(L.x * 10) + '|' + Math.round(L.y * 10); (stacks.get(k) || stacks.set(k, []).get(k)).push(i); });
        const clear = new Array(n);
        stacks.forEach(ids => { ids.sort((p, q) => locs[p].h0 - locs[q].h0); ids.forEach((i, j) => { const L = locs[i], nx = ids[j + 1]; clear[i] = nx != null ? +locs[nx].h0 - +L.h0 - 0.14 : L.h / 100; }); });
        const d = new THREE.Object3D(), zero = new THREE.Matrix4().makeScale(0, 0, 0);
        locs.forEach((L, i) => {
            const l = Math.max(0.2, L.l / 100), w = Math.max(0.2, L.w / 100), h = Math.max(0.3, clear[i] || L.h / 100), base = +L.h0;
            d.rotation.set(0, rad(90 - (+L.rot || 0)), 0);
            d.position.set(+L.x, base + h / 2, -L.y); d.scale.set(l * 0.96, h, w * 0.96); d.updateMatrix(); pick.setMatrixAt(i, d.matrix);
            const rec = { m: d.matrix.clone() };
            const pl = Math.min(1.2, l - 0.12), pw = Math.min(1.0, w - 0.02);
            if (+L.q > 0) {
                d.position.set(+L.x, base + 0.07, -L.y); d.scale.set(pl, 0.14, pw); d.updateMatrix(); pallets.setMatrixAt(i, d.matrix);
                const f = L.f == null ? 0.55 : Math.max(0.12, Math.min(1, +L.f / 100)), lh = Math.max(0.18, (h - 0.24) * f);
                d.position.set(+L.x, base + 0.14 + lh / 2, -L.y); d.scale.set(pl * 0.96, lh, pw * 0.94); d.updateMatrix(); loads.setMatrixAt(i, d.matrix);
            } else { pallets.setMatrixAt(i, zero); loads.setMatrixAt(i, zero); }
            slotM.push(rec);
        });
        [pick, pallets, loads].forEach(m => { m.instanceMatrix.needsUpdate = true; world.add(m); });
    }

    // ---------- floor plan elements ----------
    function buildElements(list, H) {
        (list || []).forEach(e => {
            const x = +e.x, y = +e.y, w = +e.w, l = +e.l, cx = x + w / 2, cz = -(y + l / 2), label = e.label || '';
            if (e.kind === 'Staging') {
                const c = new THREE.Color(e.color || '#2bb3c0');
                world.add(flatRect(x, y, w, l, c, 0.16)); world.add(paintRect(x, y, w, l, c, 0.08));
                if (label) { const t = floorText(label.toUpperCase(), '#' + c.getHexString(), Math.min(0.7, Math.min(w, l) * 0.3)); if (l > w * 1.5) t.rotation.z = Math.PI / 2; t.position.set(cx, 0.02, cz); world.add(t); }
            } else if (e.kind === 'Walkway') {
                world.add(flatRect(x, y, w, l, 0x35d07f, 0.2)); world.add(paintRect(x, y, w, l, 0x35d07f, 0.07));
                const t = floorText('WALKWAY', '#35d07f', Math.min(0.6, Math.min(w, l) * 0.55)); if (l > w) t.rotation.z = Math.PI / 2; t.position.set(cx, 0.02, cz); world.add(t);
            } else if (e.kind === 'Office') {
                const oh = 3.2;
                world.add(mesh(null, mats.office, cx, oh / 2, cz, w, oh, l));
                world.add(mesh(null, mats.officeRoof, cx, oh + 0.05, cz, w + 0.1, 0.1, l + 0.1));
                const s = sign((label || 'OFFICE').toUpperCase(), { bg: T.textBg, color: T.text, h: 0.7 }); s.position.set(cx, oh + 0.8, cz); world.add(s);
            } else if (e.kind === 'Charger') {
                world.add(paintRect(x, y, w, l, T.paint, 0.1));
                for (let i = 0; i < Math.max(1, Math.floor(w / 1.6)); i++) world.add(mesh(null, mats.stripe, x + 0.8 + i * 1.6, 0.7, -(y + 0.25), 0.6, 1.4, 0.35));
                const s = sign('⚡ ' + (label || 'CHARGING').toUpperCase(), { bg: T.textBg, color: '#ffb020', h: 0.6 }); s.position.set(cx, 2.1, cz); world.add(s);
            } else if (e.kind === 'Column') {
                world.add(mesh(null, mats.column, cx, H / 2, cz, w, H, l));
                world.add(mesh(null, mats.stripe, cx, 0.6, cz, w + 0.08, 1.2, l + 0.08));
            } else if (e.kind === 'Wall') {
                world.add(mesh(null, mats.wall, cx, H * 0.45, cz, w, H * 0.9, l));
            } else if (e.kind === 'Label') {
                const s = sign(label, { bg: T.textBg, color: T.text, h: 0.7 }); s.position.set(cx, 2.5, cz); world.add(s);
            }
        });
    }

    // ---------- docks: door on the nearest outside wall, status lamp + sign, truck when a load is at the door ----------
    function truck(carrier) {
        const tr = new THREE.Group();
        tr.add(mesh(null, mats.trailer, 0, 2.15, 6.3, 2.5, 2.7, 12));
        tr.add(mesh(null, mats.cab, 0, 1.6, 13.4, 2.4, 2.6, 2.2));
        tr.add(mesh(null, mats.glass, 0, 2.2, 14.52, 2.1, 1.0, 0.05));
        const wg = new THREE.CylinderGeometry(0.45, 0.45, 0.32, 16);
        [1.2, 3.0, 10.6, 12.2, 13.8].forEach(z => [-1.05, 1.05].forEach(xo => { const t = mesh(wg, mats.tyre, xo, 0.45, z, 1, 1, 1); t.rotation.z = Math.PI / 2; tr.add(t); }));
        if (carrier) { const b = sign(carrier.toUpperCase(), { color: '#0d1a2f', h: 0.8, weight: 700 }); b.position.set(0, 3.0, 6.3); tr.add(b); }
        return tr;
    }
    function setDocks(docks) {
        dockGroup.clear(); dockObjs = []; blink = blink.filter(m => m.userData.eq);
        const W = +size.width || 60, Lg = +size.length || 40, byId = new Map((docks || []).map(d => [d.id, d]));
        dockEls.forEach(e => {
            const d = byId.get(e.dockId) || { code: e.dockCode || e.label, state: 'Free' };
            const x = +e.x, y = +e.y, w = +e.w, l = +e.l, cx = x + w / 2, cy = y + l / 2;
            const near = [[cy, 0, -1], [Lg - cy, 0, 1], [cx, -1, 0], [W - cx, 1, 0]].sort((p, q) => p[0] - q[0])[0];
            const nx = near[1], ny = near[2], wallX = nx ? (nx < 0 ? 0 : W) : cx, wallY = ny ? (ny < 0 ? 0 : Lg) : cy, dw = nx ? l : w;
            const col = DOCK[d.state] || DOCK.Free, g = new THREE.Group(), open = d.state === 'Loading' || d.state === 'Ready';
            g.add(mesh(null, mats.door, 0, 3.3, 0, dw + 0.3, 0.3, 0.35));
            g.add(mesh(null, mats.door, -dw / 2 - 0.1, 1.6, 0, 0.2, 3.2, 0.35)); g.add(mesh(null, mats.door, dw / 2 + 0.1, 1.6, 0, 0.2, 3.2, 0.35));
            if (!open) g.add(mesh(null, mats.shutter, 0, 1.6, 0, dw, 3.1, 0.08));
            const plate = mesh(null, mats.steel, 0, 0.03, -1.0, dw * 0.85, 0.06, 1.8); g.add(plate);
            const lamp = new THREE.Mesh(new THREE.SphereGeometry(0.16, 16, 12), new THREE.MeshBasicMaterial({ color: col, transparent: true }));
            lamp.position.set(dw / 2 + 0.1, 3.75, 0.2); g.add(lamp);
            if (d.state === 'Blocked' || d.state === 'Loading') blink.push(lamp);
            const glow = flat(dw * 0.95, 2.4, col, open ? 0.35 : 0.16); glow.position.set(0, 0.016, -1.2); g.add(glow);
            if (d.state !== 'Free' && d.state !== 'Blocked') { const tr = truck(d.carrier); tr.position.z = d.state === 'Waiting' ? 7 : 0.4; g.add(tr); }
            const s = sign(d.code + ' · ' + (DOCK_TH[d.state] || d.state) + (d.carrier ? ' · ' + d.carrier : ''), { bg: T.textBg, color: T.text, dot: col, h: 0.62, border: col });
            s.position.set(0, 4.6, 0.3); g.add(s);
            g.rotation.y = nx ? (nx > 0 ? Math.PI / 2 : -Math.PI / 2) : (ny < 0 ? 0 : Math.PI);
            g.position.set(wallX, 0, -wallY);
            g.userData.dock = d; dockGroup.add(g); dockObjs.push(g);
        });
        applyLabels(); kick();
    }

    // ---------- equipment: IP cameras (mount + view cone), temperature sensors (live value), forklifts ----------
    function forklift(color) {
        const f = new THREE.Group(), body = new THREE.MeshStandardMaterial({ color: color || 0xf2a516, roughness: 0.5, metalness: 0.2 });
        f.add(mesh(null, body, 0, 0.55, 0.2, 1.1, 0.8, 1.8));
        f.add(mesh(null, mats.dark, 0, 0.75, 0.9, 1.0, 0.5, 0.5));                      // counterweight
        f.add(mesh(null, mats.dark, 0, 1.55, 0.25, 1.0, 0.06, 1.1));                    // overhead guard
        [[-0.45, -0.25], [0.45, -0.25], [-0.45, 0.75], [0.45, 0.75]].forEach(p => f.add(mesh(null, mats.dark, p[0], 1.2, p[1], 0.06, 0.7, 0.06)));
        f.add(mesh(null, mats.dark, -0.32, 1.25, -0.78, 0.08, 2.3, 0.08)); f.add(mesh(null, mats.dark, 0.32, 1.25, -0.78, 0.08, 2.3, 0.08)); // mast
        f.add(mesh(null, mats.fork, -0.22, 0.12, -1.35, 0.1, 0.05, 1.1)); f.add(mesh(null, mats.fork, 0.22, 0.12, -1.35, 0.1, 0.05, 1.1));
        const wg = new THREE.CylinderGeometry(0.25, 0.25, 0.2, 14);
        [[-0.55, -0.45], [0.55, -0.45], [-0.55, 0.75], [0.55, 0.75]].forEach(p => { const t = mesh(wg, mats.tyre, p[0], 0.25, p[1], 1, 1, 1); t.rotation.z = Math.PI / 2; f.add(t); });
        return f;
    }
    // ---------- every other equipment type from the master: one model per type, sized by its footprint (wms-eqtypes.js) ----------
    let eqm = null;
    function eqMats() {
        if (eqm) return eqm;
        const M = (c, r, m) => new THREE.MeshStandardMaterial({ color: c, roughness: r ?? 0.6, metalness: m ?? 0.1 });
        eqm = { top: M(0xd9c7a3, 0.8), frame: M(0x8a94a6, 0.4, 0.5), dark: M(0x2a3140, 0.5, 0.2), screen: new THREE.MeshBasicMaterial({ color: 0x3cc8ff }),
            carton: M(0xc89a5a, 0.85), belt: M(0x30343c, 0.9), roller: M(0xb8c0cc, 0.3, 0.7), yellow: M(0xf2c230, 0.5), orange: M(0xf29a2e, 0.5),
            white: M(0xf2f4f7, 0.6), skin: M(0xe8b98f, 0.7), vest: M(0xff8a3d, 0.6), film: new THREE.MeshStandardMaterial({ color: 0xcfe8ff, transparent: true, opacity: 0.35, roughness: 0.2 }) };
        return eqm;
    }
    function eqModel(q) {
        const t = (window.WMS_EQ ? window.WMS_EQ.of(q.type) : { w: 1, d: 1, h: 1.2 }), m = eqMats(), g = new THREE.Group();
        const w = +t.w, d = +t.d, h = +t.h, add = (mat, x, y, z, sx, sy, sz, geo) => { g.add(mesh(geo || null, mat, x, y, z, sx, sy, sz)); };
        switch (q.type) {
            case 'PackStation':   // bench + monitor + label printer + scale pad + cartons on a shelf
                add(m.top, 0, 0.88, 0, w, 0.05, d); add(m.frame, 0, 0.4, 0, w * 0.96, 0.04, d * 0.9);
                [[-1, -1], [1, -1], [-1, 1], [1, 1]].forEach(p => add(m.frame, p[0] * (w / 2 - 0.05), 0.44, p[1] * (d / 2 - 0.05), 0.05, 0.88, 0.05));
                add(m.frame, 0, 1.5, d / 2 - 0.05, w, 0.04, 0.3); add(m.frame, -w / 2 + 0.05, 1.2, d / 2 - 0.05, 0.04, 0.64, 0.04); add(m.frame, w / 2 - 0.05, 1.2, d / 2 - 0.05, 0.04, 0.64, 0.04);
                add(m.dark, -w * 0.25, 1.17, d / 2 - 0.2, 0.55, 0.35, 0.04); add(m.screen, -w * 0.25, 1.17, d / 2 - 0.225, 0.5, 0.3, 0.01);
                add(m.white, w * 0.3, 1.02, d / 2 - 0.25, 0.3, 0.22, 0.3); add(m.dark, 0, 0.93, -d * 0.1, 0.45, 0.04, 0.4);
                add(m.carton, -w * 0.35, 1.68, d / 2 - 0.1, 0.4, 0.32, 0.3); add(m.carton, 0.05, 1.64, d / 2 - 0.1, 0.32, 0.24, 0.26); add(m.carton, w * 0.32, 1.66, d / 2 - 0.1, 0.36, 0.28, 0.28);
                add(m.carton, w * 0.18, 0.62, 0, 0.5, 0.4, 0.4); add(m.carton, -w * 0.2, 0.55, -0.05, 0.4, 0.26, 0.35);
                return { g, top: 1.95 };
            case 'Workstation':
                add(m.top, 0, h, 0, w, 0.05, d); [[-1, -1], [1, -1], [-1, 1], [1, 1]].forEach(p => add(m.frame, p[0] * (w / 2 - 0.05), h / 2, p[1] * (d / 2 - 0.05), 0.05, h, 0.05));
                add(m.dark, 0, h + 0.3, d / 2 - 0.15, 0.6, 0.38, 0.04); add(m.screen, 0, h + 0.3, d / 2 - 0.175, 0.55, 0.32, 0.01); add(m.dark, 0, h + 0.05, 0, 0.45, 0.03, 0.16);
                return { g, top: h + 0.6 };
            case 'Conveyor': {    // frame + rollers along its length (w), belt width d
                add(m.frame, 0, h - 0.06, -d / 2, w, 0.12, 0.06); add(m.frame, 0, h - 0.06, d / 2, w, 0.12, 0.06);
                const n = Math.max(2, Math.round(w / 0.25)), rg = new THREE.CylinderGeometry(0.04, 0.04, 1, 10);
                for (let i = 0; i < n; i++) { const r = mesh(rg, m.roller, -w / 2 + (i + 0.5) * w / n, h - 0.04, 0, 1, d - 0.08, 1); r.rotation.x = Math.PI / 2; g.add(r); }
                for (let x = -w / 2 + 0.2; x <= w / 2; x += 1.5) { add(m.frame, x, (h - 0.1) / 2, -d / 2, 0.05, h - 0.1, 0.05); add(m.frame, x, (h - 0.1) / 2, d / 2, 0.05, h - 0.1, 0.05); }
                add(m.carton, -w * 0.25, h + 0.15, 0, 0.45, 0.3, 0.4); add(m.carton, w * 0.15, h + 0.12, 0, 0.35, 0.24, 0.32);
                return { g, top: h + 0.5 };
            }
            case 'Wrapper': {
                const tt = mesh(new THREE.CylinderGeometry(1, 1, 1, 32), m.dark, 0, 0.06, 0, w * 0.45, 0.12, w * 0.45); g.add(tt);
                add(m.frame, w / 2 - 0.1, h / 2, 0, 0.15, h, 0.15); add(m.yellow, w / 2 - 0.25, h * 0.55, 0, 0.25, 0.3, 0.3);
                add(m.carton, 0, 0.75, 0, 1.1, 1.2, 1.1); add(m.film, 0, 0.8, 0, 1.16, 1.3, 1.16);
                return { g, top: h + 0.3 };
            }
            case 'Printer': add(m.white, 0, h / 2, 0, w, h, d); add(m.dark, 0, h * 0.8, d / 2 + 0.005, w * 0.7, 0.08, 0.01); return { g, top: h + 0.25 };
            case 'Scale': add(m.dark, 0, 0.05, 0, w, 0.1, d); add(m.frame, 0, 0.11, 0, w - 0.1, 0.02, d - 0.1); add(m.frame, w / 2 - 0.1, 0.6, -d / 2 + 0.1, 0.05, 1, 0.05); add(m.dark, w / 2 - 0.1, 1.15, -d / 2 + 0.1, 0.3, 0.2, 0.08); return { g, top: 1.5 };
            case 'Scanner': add(m.frame, 0, h / 2, 0, 0.05, h, 0.05); add(m.dark, 0, h, 0, 0.12, 0.2, 0.08); add(m.screen, 0, h + 0.02, 0.045, 0.08, 0.08, 0.005); return { g, top: h + 0.4 };
            case 'PalletJack':
                add(m.orange, 0, 0.35, d / 2 - 0.15, 0.5, 0.45, 0.25); add(m.dark, 0, 0.85, d / 2 - 0.05, 0.05, 0.9, 0.05); add(m.dark, 0, 1.3, d / 2, 0.35, 0.05, 0.05);
                add(m.frame, -0.17, 0.08, -0.2, 0.16, 0.08, d - 0.4); add(m.frame, 0.17, 0.08, -0.2, 0.16, 0.08, d - 0.4); return { g, top: 1.6 };
            case 'AMR': add(m.white, 0, h / 2, 0, w, h, d); add(m.dark, 0, h + 0.02, 0, w * 0.9, 0.04, d * 0.9); add(m.screen, 0, h * 0.6, -d / 2 - 0.005, w * 0.5, 0.05, 0.01); return { g, top: h + 0.4 };
            case 'Tag': {   // a person wearing a tracking card
                const body = mesh(new THREE.CylinderGeometry(0.2, 0.17, 0.9, 16), m.vest, 0, 1.1, 0, 1, 1, 1); g.add(body);
                g.add(mesh(new THREE.CylinderGeometry(0.08, 0.08, 0.65, 10), m.dark, -0.09, 0.33, 0, 1, 1, 1)); g.add(mesh(new THREE.CylinderGeometry(0.08, 0.08, 0.65, 10), m.dark, 0.09, 0.33, 0, 1, 1, 1));
                g.add(mesh(new THREE.SphereGeometry(0.13, 16, 12), m.skin, 0, 1.68, 0, 1, 1, 1)); g.add(mesh(new THREE.SphereGeometry(0.14, 16, 8, 0, Math.PI * 2, 0, Math.PI / 2), m.yellow, 0, 1.72, 0, 1, 1, 1));
                return { g, top: 2 };
            }
            default: add(m.dark, 0, h / 2, 0, w, h, d); return { g, top: h + 0.25 };
        }
    }
    function setEquipment(list) {
        eqGroup.clear(); eqObjs = []; blink = blink.filter(m => !m.userData.eq);
        (list || []).forEach(q => {
            if (q.x == null || q.y == null) return;
            const g = new THREE.Group(), col = STATE[q.state] || STATE.ok, z = q.z != null ? +q.z : null;
            const dot = new THREE.Mesh(new THREE.SphereGeometry(0.13, 14, 10), new THREE.MeshBasicMaterial({ color: col, transparent: true })); dot.userData.eq = true;
            if (q.state === 'warn' || q.state === 'error') blink.push(dot);
            if (q.type === 'Camera') {
                const h = z ?? 6;
                g.add(mesh(null, mats.steel, 0, h / 2, 0, 0.08, h, 0.08));
                const head = new THREE.Group(); head.position.y = h; head.rotation.y = rad(90 - (+q.rot || 0)) - Math.PI / 2;
                head.add(mesh(null, mats.camBody, 0, 0, -0.18, 0.22, 0.2, 0.42));
                const fov = 14, cone = new THREE.Mesh(new THREE.ConeGeometry(Math.tan(rad(35)) * fov, fov, 24, 1, true),
                    new THREE.MeshBasicMaterial({ color: col, transparent: true, opacity: 0.07, depthWrite: false, side: THREE.DoubleSide }));
                cone.rotation.x = -Math.PI / 2 - rad(28); cone.position.set(0, -Math.sin(rad(28)) * fov / 2, -Math.cos(rad(28)) * fov / 2);
                head.add(cone); g.add(head);
                dot.position.set(0, h + 0.3, 0); g.add(dot);
                const s = sign('📹 ' + q.code, { bg: T.textBg, color: T.text, h: 0.5, border: col }); s.position.set(0, h + 0.85, 0); g.add(s);
            } else if (q.type === 'TempSensor' || q.type === 'HumiditySensor') {
                const h = z ?? 2;
                g.add(mesh(null, mats.camBody, 0, h, 0, 0.22, 0.3, 0.1));
                dot.position.set(0, h + 0.28, 0); g.add(dot);
                const txt = (q.value != null ? (+q.value).toFixed(1) + (q.unit || '°C') : '—') + ' · ' + q.code;
                const s = sign('🌡 ' + txt, { bg: T.textBg, color: q.state === 'ok' ? T.text : col, h: 0.55, border: col }); s.position.set(0, h + 0.8, 0); g.add(s);
            } else if (q.type === 'Forklift' || q.type === 'ReachTruck') {
                const f = forklift(q.color); if (q.type === 'ReachTruck') f.scale.set(1, 1.3, 0.95); f.rotation.y = rad(90 - (+q.rot || 0)) - Math.PI / 2; g.add(f);
                dot.position.set(0, 2.1, 0); g.add(dot);
                const s = sign(q.code + (q.operator ? ' · ' + q.operator : ''), { bg: T.textBg, color: T.text, h: 0.5, border: col }); s.position.set(0, 2.6, 0); g.add(s);
            } else {
                const r = eqModel(q); r.g.rotation.y = -rad(+q.rot || 0); g.add(r.g);
                dot.position.set(0, r.top + 0.15, 0); g.add(dot);
                const s = sign(q.code + (q.name && q.type === 'PackStation' ? ' · ' + q.name : ''), { bg: T.textBg, color: T.text, h: 0.45, border: col }); s.position.set(0, r.top + 0.6, 0); g.add(s);
            }
            g.position.set(+q.x, 0, -q.y); g.userData.eq = q; eqGroup.add(g); eqObjs.push(g);
        });
        applyLabels(); kick();
    }

    function setScene(d, colorOf) {
        data = d; if (colorOf) colorFn = colorOf;
        world.clear(); world.add(dockGroup); world.add(eqGroup); world.add(lvGroup); hl = null; edges = null; ghostMesh = null; pick = loads = pallets = null;
        size = d.layout || size;
        const W = +size.width || 60, Lg = +size.length || 40, H = Math.max(6, +size.height || 10);
        buildShell(W, Lg, H);
        (d.zones || []).forEach(z => {
            if (z.w == null || z.l == null || z.x == null || z.y == null) return;
            const c = new THREE.Color(z.color || '#8f88d6');
            world.add(flatRect(+z.x, +z.y, +z.w, +z.l, c, themeName === 'dark' ? 0.07 : 0.1)); world.add(paintRect(+z.x, +z.y, +z.w, +z.l, c, 0.06));
            const t = floorText(('ZONE ' + z.code).toUpperCase(), '#' + c.getHexString(), 0.8); t.position.set(+z.x + 0.4 + t.userData.w / 2, 0.02, -(+z.y + +z.l - 0.7)); world.add(t);
        });
        dockEls = (d.elements || []).filter(e => e.kind === 'Dock');
        const front = dockEls.filter(e => +e.y < 1).map(e => [+e.x - 0.25, +e.x + +e.w + 0.25]).sort((p, q) => p[0] - q[0]);
        let cur = 0; front.forEach(r => { if (r[0] > cur + 0.05) world.add(frontWall(cur, r[0])); cur = Math.max(cur, r[1]); }); if (cur < W) world.add(frontWall(cur, W));
        buildElements((d.elements || []).filter(e => e.kind !== 'Dock'), H);
        locs = d.locs || []; index = new Map(locs.map((l, i) => [l.id, i]));
        if (locs.length) { buildRacks(); buildSlots(); }
        const R = Math.max(W, Lg);
        sun.position.set(W * 0.2 - R * 0.4, R * 1.1, -Lg * 0.2 + R * 0.6); sun.target.position.set(W / 2, 0, -Lg / 2);
        Object.assign(sun.shadow.camera, { left: -R * 0.8, right: R * 0.8, top: R * 0.8, bottom: -R * 0.8, near: 1, far: R * 4 }); sun.shadow.camera.updateProjectionMatrix();
        setDocks(d.docks || []); setEquipment(d.equipment || []);
        recolor(); buildLevels();
        if (!opts.keepView) reset(true);
        applyLabels(); kick();
    }

    // ---------- multi-storey: upper floors stacked on the ground floor (ground = the saved scene) ----------
    function lvElev(i) { let e = 0; for (let k = 0; k < i; k++) e += k === 0 ? Math.max(6, +size.height || 10) : (+levels[k].h || 6); return e; }
    function lvIndex(c) { return levels.findIndex(f => f.code === c); }
    function buildLevels() {
        lvGroup.clear();
        if (levels.length < 2) return;
        const W = +size.width || 60, Lg = +size.length || 40, act = lvActive === 'all' ? levels.length - 1 : Math.max(0, lvIndex(lvActive));
        const slabMat = (op) => new THREE.MeshStandardMaterial({ color: T.floor, transparent: true, opacity: op, roughness: 0.9, depthWrite: op > 0.8 });
        for (let i = 1; i <= act; i++) {
            const f = levels[i], E = lvElev(i), h = +f.h || 6, fw = +f.w || W, fl = +f.l || Lg, top = i === act;
            const g = new THREE.Group(); g.position.y = E;
            const slab = new THREE.Mesh(new THREE.BoxGeometry(fw, 0.3, fl), slabMat(lvActive === 'all' ? 0.28 : top ? 0.96 : 0.3)); slab.position.set(fw / 2, -0.15, -fl / 2); slab.receiveShadow = true; g.add(slab);
            const edge = new THREE.LineSegments(new THREE.EdgesGeometry(new THREE.BoxGeometry(fw, h, fl)), new THREE.LineBasicMaterial({ color: T.roofEdge, transparent: true, opacity: top ? 0.6 : 0.3 }));
            edge.position.set(fw / 2, h / 2, -fl / 2); g.add(edge);
            if (lvActive !== 'all' && top) {   // the floor being looked at gets its grid + elements
                const pts = []; for (let x = 5; x < fw; x += 5) pts.push(x, 0.01, 0, x, 0.01, -fl); for (let y = 5; y < fl; y += 5) pts.push(0, 0.01, -y, fw, 0.01, -y);
                const gg = new THREE.BufferGeometry(); gg.setAttribute('position', new THREE.Float32BufferAttribute(pts, 3)); g.add(new THREE.LineSegments(gg, new THREE.LineBasicMaterial({ color: T.line, transparent: true, opacity: 0.6 })));
                const n0 = world.children.length; buildElements((f.els || []).filter(e => ['Lift', 'Ramp', 'Stair', 'Dock'].indexOf(e.kind) < 0), h);
                world.children.slice(n0).forEach(o => { world.remove(o); g.add(o); });
            }
            const s = sign(f.name.toUpperCase() + ' · +' + E + ' M', { bg: T.textBg, color: T.text, h: Math.max(1.2, W / 60) }); s.position.set(-2, h * 0.5, 2); g.add(s);
            lvGroup.add(g);
        }
        // lifts / ramps / stairs: one shaft per label from the lowest to the highest floor it serves
        const shafts = new Map();
        levels.forEach((f, i) => (f.els || []).forEach(e => { if (['Lift', 'Ramp', 'Stair'].indexOf(e.kind) < 0) return; const k = e.kind + ':' + e.label; const o = shafts.get(k) || { e, lo: i, hi: i }; o.lo = Math.min(o.lo, i); o.hi = Math.max(o.hi, i); shafts.set(k, o); }));
        shafts.forEach(o => {
            const e = o.e, x = +e.x, y = +e.y, w = +e.w, l = +e.l, hi = Math.min(o.hi, act), y0 = lvElev(o.lo), y1 = lvElev(hi) + (hi === 0 ? Math.max(6, +size.height || 10) * 0.4 : 3);
            if (hi < o.lo) return;
            const col = e.kind === 'Lift' ? 0xf29a2e : e.kind === 'Ramp' ? 0x8d6be8 : 0x8a94a8;
            if (e.kind === 'Ramp') {   // slab rising from each floor to the next along the long side
                for (let i = Math.max(1, o.lo + 1); i <= hi; i++) {
                    const a = lvElev(i - 1), b = lvElev(i), long = l >= w, run = long ? l : w, ang = Math.atan2(b - a, run);
                    const m = new THREE.Mesh(new THREE.BoxGeometry(long ? w : Math.hypot(run, b - a), 0.25, long ? Math.hypot(run, b - a) : l), new THREE.MeshStandardMaterial({ color: col, transparent: true, opacity: 0.75 }));
                    m.position.set(x + w / 2, (a + b) / 2, -(y + l / 2)); if (long) m.rotation.x = ang; else m.rotation.z = ang; lvGroup.add(m);
                }
            } else {
                const m = new THREE.Mesh(new THREE.BoxGeometry(w, y1 - y0, l), new THREE.MeshStandardMaterial({ color: col, transparent: true, opacity: 0.55 }));
                m.position.set(x + w / 2, (y0 + y1) / 2, -(y + l / 2)); lvGroup.add(m);
                const ed = new THREE.LineSegments(new THREE.EdgesGeometry(new THREE.BoxGeometry(w, y1 - y0, l)), new THREE.LineBasicMaterial({ color: col })); ed.position.copy(m.position); lvGroup.add(ed);
            }
            const s = sign(e.label + ' · ' + levels.filter((f, i) => i >= o.lo && i <= o.hi).map(f => f.code).join('/'), { bg: T.textBg, color: '#' + new THREE.Color(col).getHexString(), h: 0.9 });
            s.position.set(x + w / 2, y1 + 1.2, -(y + l / 2)); lvGroup.add(s);
        });
        applyLabels(); kick();
    }
    function setLevels(list, active) { levels = list || []; lvActive = active || 'all'; buildLevels(); }
    function viewLevel(c) {
        lvActive = c || 'all'; buildLevels();
        const W = +size.width || 60, Lg = +size.length || 40, i = lvActive === 'all' ? -1 : lvIndex(lvActive);
        if (i < 0) { const c0 = center(); c0.y = lvElev(levels.length - 1) * 0.35; moveTo(c0, Math.max(W, Lg) * 1.2 + 14, 700, new THREE.Vector3(-0.55, 0.75, 1).normalize()); return; }
        const c1 = center(); c1.y = lvElev(i); moveTo(c1, Math.max(W, Lg) * 1.0 + 10, 700);
    }

    const tmp = new THREE.Color(), wood = new THREE.Color(0xb08a58);
    function recolor(colorOf) {
        if (colorOf) colorFn = colorOf;
        if (colorFn) colors = locs.map(colorFn);
        if (!loads) { kick(); return; }
        const dim = new THREE.Color(T.dim);
        locs.forEach((L, i) => {
            tmp.set(colors[i] || '#c9a46b'); if (hl && !hl.has(L.id)) tmp.lerp(dim, 0.85); loads.setColorAt(i, tmp);
            tmp.copy(wood); if (hl && !hl.has(L.id)) tmp.lerp(dim, 0.7); pallets.setColorAt(i, tmp);
        });
        loads.instanceColor.needsUpdate = true; pallets.instanceColor.needsUpdate = true;
        kick();
    }

    function highlight(ids) {
        if (edges) { world.remove(edges); edges.geometry.dispose(); edges = null; }
        hl = ids && ids.length ? new Set(ids) : null;
        if (hl && pick) {
            const src = new THREE.EdgesGeometry(box).attributes.position.array, pos = [], v = new THREE.Vector3();
            [...hl].slice(0, 600).forEach(id => {
                const i = index.get(id); if (i == null) return; const m4 = slotM[i].m;
                for (let k = 0; k < src.length; k += 3) { v.set(src[k] * 1.04, src[k + 1] * 1.02, src[k + 2] * 1.08).applyMatrix4(m4); pos.push(v.x, v.y, v.z); }
            });
            const eg = new THREE.BufferGeometry(); eg.setAttribute('position', new THREE.Float32BufferAttribute(pos, 3));
            edges = new THREE.LineSegments(eg, new THREE.LineBasicMaterial({ color: T.edge || (themeName === 'dark' ? EDGE : 0x0a7cc4), depthTest: false, transparent: true }));
            edges.renderOrder = 5; world.add(edges);
        }
        recolor();
    }

    const VIEW = new THREE.Vector3(-0.3, 0.72, 1).normalize();
    function moveTo(target, dist, ms, dir) {
        anim = { t0: performance.now(), ms: ms || 700, p0: camera.position.clone(), c0: controls.target.clone(), c1: target.clone(), p1: target.clone().add((dir || VIEW).clone().multiplyScalar(dist)) };
        kick();
    }
    function offset(dist, cover) {
        if (!(cover > 0)) return;
        const right = new THREE.Vector3(0, 1, 0).cross(VIEW).normalize(), half = dist * Math.tan(camera.fov * Math.PI / 360) * camera.aspect;
        const off = right.multiplyScalar(half * cover); anim.c1.add(off); anim.p1.add(off);
    }
    function flyTo(ids, cover) {
        if (!pick || !ids || !ids.length) return;
        const b = new THREE.Box3(), v = new THREE.Vector3();
        ids.forEach(id => { const i = index.get(id); if (i != null) b.expandByPoint(v.setFromMatrixPosition(slotM[i].m)); });
        if (b.isEmpty()) return;
        const dist = Math.max(11, b.getSize(new THREE.Vector3()).length() * 1.3 + 7);
        moveTo(b.getCenter(new THREE.Vector3()), dist); offset(dist, cover);
    }
    function flyToPoint(x, y, z, cover) { moveTo(new THREE.Vector3(+x, +(z || 1), -y), 16); offset(16, cover); }

    function center() { const W = +size.width || 60, Lg = +size.length || 40; return new THREE.Vector3(W / 2, 0, -Lg / 2 + 8); }
    function reset(instant) {
        const W = +size.width || 60, Lg = +size.length || 40, dist = Math.max(W, Lg) * 1.05 + 10, c = center();
        if (instant) { controls.target.copy(c); camera.position.copy(c.clone().add(VIEW.clone().multiplyScalar(dist))); controls.update(); kick(); }
        else moveTo(c, dist, 600);
    }
    function top() { const W = +size.width || 60, Lg = +size.length || 40; moveTo(center(), Math.max(W, Lg) * 1.25, 700, new THREE.Vector3(0, 1, 0.02).normalize()); }
    function docksView() {
        const b = new THREE.Box3().setFromObject(dockGroup); if (b.isEmpty()) return reset();
        const c = b.getCenter(new THREE.Vector3()); c.y = 0;
        moveTo(c, b.getSize(new THREE.Vector3()).length() * 0.85 + 10, 700, new THREE.Vector3(-0.25, 1.5, 1).normalize());
    }
    function spin(on) { spinning = !!on; controls.autoRotate = spinning; kick(); }
    // view control bar: left-drag mode, orbit speed multiplier, labels (sprite signs) on/off
    let labelsOn = true;
    function applyLabels() { world.traverse(o => { if (o.isSprite) o.visible = labelsOn; }); }
    function setLabels(on) { labelsOn = !!on; applyLabels(); kick(); }
    function setSpeed(x) { controls.autoRotateSpeed = 0.6 * (+x || 1); kick(); }
    function setDragMode(m) { controls.mouseButtons.LEFT = m === 'pan' ? THREE.MOUSE.PAN : THREE.MOUSE.ROTATE; controls.mouseButtons.RIGHT = m === 'pan' ? THREE.MOUSE.ROTATE : THREE.MOUSE.PAN; }
    // t = 'dark' | 'light' base + palette overrides read from the app theme's CSS variables (floor, yard, line, roofEdge, text, textBg, edge)
    function setTheme(t, palette) {
        themeName = THEMES[t] ? t : 'dark'; T = Object.assign({}, THEMES[themeName], palette || {}); applyLights(); makeMats();
        if (data) { const keep = opts.keepView; opts.keepView = true; setScene(data); opts.keepView = keep; highlight(hl ? [...hl] : null); }
    }

    // preview slots (not saved yet) drawn translucent on top of the saved scene
    function ghost(slots) {
        if (ghostMesh) { world.remove(ghostMesh); ghostMesh.geometry.dispose(); ghostMesh = null; }
        if (!slots || !slots.length) { kick(); return; }
        ghostMesh = new THREE.InstancedMesh(new THREE.BoxGeometry(1, 1, 1), new THREE.MeshStandardMaterial({ color: 0x7f77dd, transparent: true, opacity: 0.7 }), slots.length);
        const d = new THREE.Object3D(), b = new THREE.Box3();
        slots.forEach((s, i) => {
            const w = Math.max(0.05, s.l / 100), dp = Math.max(0.05, s.w / 100), h = Math.max(0.05, s.h / 100);
            d.position.set(+s.x, +s.z + h * 0.44, -s.y); d.rotation.set(0, rad(90 - (+s.rot || 0)), 0); d.scale.set(w * 0.94, h * 0.86, dp * 0.94); d.updateMatrix();
            ghostMesh.setMatrixAt(i, d.matrix); b.expandByPoint(d.position);
        });
        ghostMesh.instanceMatrix.needsUpdate = true; world.add(ghostMesh);
        if (!b.isEmpty()) moveTo(b.getCenter(new THREE.Vector3()), Math.max(9, b.getSize(new THREE.Vector3()).length() * 1.2 + 6), 400);
        kick();
    }

    const ray = new THREE.Raycaster(), ptr = new THREE.Vector2();
    function hit(ev) {
        const r = renderer.domElement.getBoundingClientRect();
        ptr.set(((ev.clientX - r.left) / r.width) * 2 - 1, -((ev.clientY - r.top) / r.height) * 2 + 1);
        ray.setFromCamera(ptr, camera);
        const hs = ray.intersectObjects([pick, ...dockObjs, ...eqObjs].filter(Boolean), true);
        for (const h of hs) {
            if (h.object.isSprite) continue;
            if (h.object === pick && h.instanceId != null) return { loc: locs[h.instanceId] };
            let o = h.object; while (o && !o.userData.dock && !(o.userData.eq && o.userData.eq.type)) o = o.parent;
            if (o && o.userData.dock) return { dock: o.userData.dock };
            if (o) return { eq: o.userData.eq };
        }
        return null;
    }
    let down = null;
    renderer.domElement.addEventListener('pointerdown', e => { down = [e.clientX, e.clientY]; if (spinning) spin(false); });
    renderer.domElement.addEventListener('pointerup', e => {
        if (!down || Math.abs(e.clientX - down[0]) + Math.abs(e.clientY - down[1]) > 4) return;
        const h = hit(e);
        if (h && h.dock) { opts.onDock && opts.onDock(h.dock); return; }
        if (h && h.eq) { opts.onEquip && opts.onEquip(h.eq); return; }
        opts.onPick && opts.onPick(h ? h.loc : null);
    });
    let hovT = 0;
    renderer.domElement.addEventListener('pointermove', e => {
        if (!opts.onHover || e.buttons) return;
        const now = performance.now(); if (now - hovT < 40) return; hovT = now;
        const r = el.getBoundingClientRect(), h = hit(e);
        opts.onHover(h && h.loc ? h.loc : null, e.clientX - r.left, e.clientY - r.top, h && h.dock, h && h.eq);
        renderer.domElement.style.cursor = h ? 'pointer' : '';
    });
    renderer.domElement.addEventListener('pointerleave', () => opts.onHover && opts.onHover(null));

    function resize() {
        const w = el.clientWidth || 300, h = el.clientHeight || 200;
        renderer.setSize(w, h, false); renderer.domElement.style.width = '100%'; renderer.domElement.style.height = '100%';
        camera.aspect = w / h; camera.updateProjectionMatrix(); kick();
    }
    const ro = new ResizeObserver(resize); ro.observe(el); resize();

    return {
        setScene, setLevels, viewLevel, recolor, highlight, flyTo, flyToPoint, reset, docksView, top, spin, setLabels, setSpeed, setDragMode, setTheme, setDocks, setEquipment, ghost, resize, render: kick,
        get spinning() { return spinning; },
        dispose() { ro.disconnect(); controls.dispose(); renderer.dispose(); el.removeChild(renderer.domElement); },
    };
}

// fill colour per location (thresholds per warehouse): empty / under mid green / mid amber / high orange /
// over capacity red / blocked or maintenance purple / stock but capacity unknown blue
const FILL = { empty: '#8d9fbe', low: '#35d07f', mid: '#ffb020', high: '#ff6a3d', over: '#c8323a', blocked: '#a070e0', unknown: '#3cc8ff' };
function fillKey(L, mid, high) {
    if (L.st && L.st !== 'Active') return 'blocked';
    if (!(+L.q > 0)) return 'empty';
    if (L.f == null) return 'unknown';
    const f = +L.f;
    return f > 100 ? 'over' : f >= high ? 'high' : f >= mid ? 'mid' : 'low';
}
window.wms3d = { create, FILL, DOCK, DOCK_TH, STATE, fillKey, fillColor: (L, mid, high) => FILL[fillKey(L, mid, high)] };
window.dispatchEvent(new Event('wms3d:ready'));
