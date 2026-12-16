// Warehouse 3D view (ADR-021). One InstancedMesh for every location keeps 10k+ bins at one draw call.
// Warehouse axes: X east, Y north, Z up (metres). Three.js: x = X, y = Z, z = -Y (north goes into the screen).
// window.wms3d.create(el, { onPick(loc), onHover(loc, x, y) }) -> view
//   view.setScene({ layout:{width,length,height}, zones:[...], locs:[{id,c,x,y,h0,rot,l,w,h,...}] }, colorOf)
//   view.recolor(colorOf) · view.highlight(ids) · view.flyTo(ids) · view.reset() · view.ghost(slots) · view.resize()
import * as THREE from 'three';
import { OrbitControls } from 'three/addons/OrbitControls.js';

const BG = 0xf4f5f8, DIM = new THREE.Color(0xe3e6ec), EDGE = 0x534ab7;

function label(text, color) {
    const c = document.createElement('canvas'), g = c.getContext('2d');
    const f = 48; g.font = '600 ' + f + 'px Anuphan, sans-serif';
    c.width = Math.ceil(g.measureText(text).width) + 24; c.height = f + 20;
    g.font = '600 ' + f + 'px Anuphan, sans-serif'; g.fillStyle = color || '#3a3f4b'; g.textBaseline = 'middle'; g.fillText(text, 12, c.height / 2);
    const s = new THREE.Sprite(new THREE.SpriteMaterial({ map: new THREE.CanvasTexture(c), depthTest: false, transparent: true }));
    s.scale.set(c.width / c.height * 1.1, 1.1, 1); s.renderOrder = 10;
    return s;
}

function create(el, opts) {
    opts = opts || {};
    const renderer = new THREE.WebGLRenderer({ antialias: true, preserveDrawingBuffer: true });
    renderer.setPixelRatio(Math.min(2, window.devicePixelRatio || 1));
    renderer.setClearColor(BG);
    el.appendChild(renderer.domElement);
    const scene = new THREE.Scene();
    const camera = new THREE.PerspectiveCamera(45, 1, 0.1, 2000);
    scene.add(new THREE.HemisphereLight(0xffffff, 0xb8bccb, 1.1));
    const sun = new THREE.DirectionalLight(0xffffff, 1.4); sun.position.set(-40, 80, 30); scene.add(sun);
    const controls = new OrbitControls(camera, renderer.domElement);
    controls.enableDamping = true; controls.dampingFactor = 0.12; controls.maxPolarAngle = Math.PI * 0.49; controls.screenSpacePanning = false;

    const world = new THREE.Group(); scene.add(world);
    let mesh = null, locs = [], index = new Map(), colors = [], hl = null, edges = null, ghostMesh = null, size = { width: 60, length: 40, height: 10 };
    let frame = 0, anim = null;
    const render = () => { frame = 0; renderer.render(scene, camera); };
    const kick = () => { if (!frame) frame = requestAnimationFrame(tick); };
    function tick() {
        frame = 0;
        let moving = controls.update();
        if (anim) {
            const t = Math.min(1, (performance.now() - anim.t0) / anim.ms), e = 1 - Math.pow(1 - t, 3);
            camera.position.lerpVectors(anim.p0, anim.p1, e); controls.target.lerpVectors(anim.c0, anim.c1, e);
            if (t >= 1) anim = null; moving = true;
        }
        renderer.render(scene, camera);
        if (moving || anim) kick();
    }
    controls.addEventListener('change', kick);

    const dummy = new THREE.Object3D(), tmp = new THREE.Color();
    function place(i, L) {
        const w = Math.max(0.05, L.l / 100), d = Math.max(0.05, L.w / 100), h = Math.max(0.05, L.h / 100);
        dummy.position.set(+L.x, +L.h0 + h * 0.44, -L.y);
        dummy.rotation.set(0, (90 - (+L.rot || 0)) * Math.PI / 180, 0);
        dummy.scale.set(w * 0.94, h * 0.86, d * 0.94);
        dummy.updateMatrix(); mesh.setMatrixAt(i, dummy.matrix);
    }

    function setScene(data, colorOf) {
        world.clear(); hl = null; edges = null; ghostMesh = null;
        size = data.layout || size;
        const W = +size.width || 60, Lg = +size.length || 40;
        const floor = new THREE.Mesh(new THREE.PlaneGeometry(W, Lg), new THREE.MeshLambertMaterial({ color: 0xffffff }));
        floor.rotation.x = -Math.PI / 2; floor.position.set(W / 2, 0, -Lg / 2); world.add(floor);
        const grid = new THREE.GridHelper(Math.max(W, Lg), Math.round(Math.max(W, Lg) / 5), 0xd5d8e0, 0xe7e9ee);
        grid.position.set(W / 2, 0.005, -Lg / 2); grid.scale.set(W / Math.max(W, Lg), 1, Lg / Math.max(W, Lg)); world.add(grid);
        const border = new THREE.LineSegments(new THREE.EdgesGeometry(new THREE.BoxGeometry(W, 0.01, Lg)), new THREE.LineBasicMaterial({ color: 0x9aa1b2 }));
        border.position.set(W / 2, 0, -Lg / 2); world.add(border);
        (data.zones || []).forEach(z => {
            if (z.w == null || z.l == null || z.x == null || z.y == null) return;
            const m = new THREE.Mesh(new THREE.PlaneGeometry(+z.w, +z.l), new THREE.MeshBasicMaterial({ color: z.color || '#8f88d6', transparent: true, opacity: 0.14 }));
            m.rotation.x = -Math.PI / 2; m.position.set(+z.x + z.w / 2, 0.01, -(+z.y + z.l / 2)); world.add(m);
            const s = label(z.code + ' · ' + z.name, '#4a4f5c'); s.position.set(+z.x + 0.4 + s.scale.x / 2, 0.05, -(+z.y + 0.6)); world.add(s);
        });
        locs = data.locs || []; index = new Map(locs.map((l, i) => [l.id, i]));
        if (locs.length) {
            mesh = new THREE.InstancedMesh(new THREE.BoxGeometry(1, 1, 1), new THREE.MeshLambertMaterial({ color: 0xffffff }), locs.length);
            locs.forEach((L, i) => place(i, L));
            mesh.instanceMatrix.needsUpdate = true;
            world.add(mesh);
            // aisle labels at the first slot of each aisle
            const seen = new Set();
            locs.forEach(L => { const a = (L.c || '').split('-')[0]; if (!a || seen.has(a)) return; seen.add(a);
                const s = label(a, '#534ab7'); s.position.set(+L.x, +L.h0 + 0.2, -L.y + 1.2); world.add(s); });
        } else mesh = null;
        recolor(colorOf);
        if (!opts.keepView) reset(true);
        kick();
    }

    function recolor(colorOf) {
        if (colorOf) colors = locs.map(colorOf);
        if (!mesh) return;
        locs.forEach((L, i) => {
            tmp.set(colors[i] || '#c9ced6');
            if (hl && !hl.has(L.id)) tmp.lerp(DIM, 0.78);
            mesh.setColorAt(i, tmp);
        });
        if (mesh.instanceColor) mesh.instanceColor.needsUpdate = true;
        kick();
    }

    function highlight(ids) {
        if (edges) { world.remove(edges); edges.geometry.dispose(); edges = null; }
        hl = ids && ids.length ? new Set(ids) : null;
        if (hl && mesh) {
            const g = new THREE.EdgesGeometry(new THREE.BoxGeometry(1, 1, 1)), pos = [];
            const m4 = new THREE.Matrix4(), v = new THREE.Vector3();
            const src = g.attributes.position.array;
            [...hl].slice(0, 400).forEach(id => {
                const i = index.get(id); if (i == null) return;
                mesh.getMatrixAt(i, m4);
                for (let k = 0; k < src.length; k += 3) { v.set(src[k] * 1.06, src[k + 1] * 1.06, src[k + 2] * 1.06).applyMatrix4(m4); pos.push(v.x, v.y, v.z); }
            });
            const eg = new THREE.BufferGeometry(); eg.setAttribute('position', new THREE.Float32BufferAttribute(pos, 3));
            edges = new THREE.LineSegments(eg, new THREE.LineBasicMaterial({ color: EDGE, depthTest: false }));
            edges.renderOrder = 5; world.add(edges);
        }
        recolor();
    }

    function boxOf(ids) {
        const b = new THREE.Box3(), m4 = new THREE.Matrix4(), v = new THREE.Vector3();
        (ids || []).forEach(id => { const i = index.get(id); if (i == null) return; mesh.getMatrixAt(i, m4); v.setFromMatrixPosition(m4); b.expandByPoint(v); });
        return b;
    }

    function moveTo(target, dist, ms) {
        const dir = new THREE.Vector3(-0.35, 0.75, 1).normalize();
        anim = { t0: performance.now(), ms: ms || 700, p0: camera.position.clone(), c0: controls.target.clone(), c1: target.clone(), p1: target.clone().add(dir.multiplyScalar(dist)) };
        kick();
    }

    // cover: share of the viewer width hidden on the right (side pane) -> the target sits in the middle of what is left
    function flyTo(ids, cover) {
        if (!mesh || !ids || !ids.length) return;
        const b = boxOf(ids); if (b.isEmpty()) return;
        const c = b.getCenter(new THREE.Vector3()), r = b.getSize(new THREE.Vector3()).length(), dist = Math.max(13, r * 1.4 + 8);
        moveTo(c, dist);
        if (cover > 0) {
            const dir = new THREE.Vector3(-0.35, 0.75, 1).normalize(), right = new THREE.Vector3(0, 1, 0).cross(dir).normalize();
            const half = dist * Math.tan(camera.fov * Math.PI / 360) * camera.aspect;
            const off = right.multiplyScalar(half * cover);
            anim.c1.add(off); anim.p1.add(off);
        }
    }

    function reset(instant) {
        const W = +size.width || 60, Lg = +size.length || 40;
        const c = new THREE.Vector3(W / 2, 0, -Lg / 2), dist = Math.max(W, Lg) * 0.9 + 6;
        if (instant) { const dir = new THREE.Vector3(-0.35, 0.75, 1).normalize(); controls.target.copy(c); camera.position.copy(c.clone().add(dir.multiplyScalar(dist))); controls.update(); kick(); }
        else moveTo(c, dist, 600);
    }

    // preview slots (not saved yet) drawn translucent purple on top of the saved scene
    function ghost(slots) {
        if (ghostMesh) { world.remove(ghostMesh); ghostMesh.geometry.dispose(); ghostMesh = null; }
        if (!slots || !slots.length) { kick(); return; }
        ghostMesh = new THREE.InstancedMesh(new THREE.BoxGeometry(1, 1, 1), new THREE.MeshLambertMaterial({ color: 0x7f77dd, transparent: true, opacity: 0.75 }), slots.length);
        const keep = mesh; mesh = ghostMesh;
        slots.forEach((s, i) => place(i, { x: s.x, y: s.y, h0: s.z, rot: s.rot, l: s.l, w: s.w, h: s.h }));
        mesh = keep; ghostMesh.instanceMatrix.needsUpdate = true; world.add(ghostMesh);
        const b = new THREE.Box3(), m4 = new THREE.Matrix4(), v = new THREE.Vector3();
        for (let i = 0; i < slots.length; i++) { ghostMesh.getMatrixAt(i, m4); b.expandByPoint(v.setFromMatrixPosition(m4)); }
        if (!b.isEmpty()) moveTo(b.getCenter(new THREE.Vector3()), Math.max(9, b.getSize(new THREE.Vector3()).length() * 1.2 + 6), 400);
        kick();
    }

    const ray = new THREE.Raycaster(), ptr = new THREE.Vector2();
    function hit(ev) {
        if (!mesh) return null;
        const r = renderer.domElement.getBoundingClientRect();
        ptr.set(((ev.clientX - r.left) / r.width) * 2 - 1, -((ev.clientY - r.top) / r.height) * 2 + 1);
        ray.setFromCamera(ptr, camera);
        const h = ray.intersectObject(mesh, false)[0];
        return h && h.instanceId != null ? locs[h.instanceId] : null;
    }
    let down = null;
    renderer.domElement.addEventListener('pointerdown', e => { down = [e.clientX, e.clientY]; });
    renderer.domElement.addEventListener('pointerup', e => {
        if (!down || Math.abs(e.clientX - down[0]) + Math.abs(e.clientY - down[1]) > 4) return;
        const L = hit(e); if (opts.onPick) opts.onPick(L);
    });
    let hovT = 0;
    renderer.domElement.addEventListener('pointermove', e => {
        if (!opts.onHover || e.buttons) return;
        const now = performance.now(); if (now - hovT < 40) return; hovT = now;
        const r = el.getBoundingClientRect(); opts.onHover(hit(e), e.clientX - r.left, e.clientY - r.top);
    });
    renderer.domElement.addEventListener('pointerleave', () => opts.onHover && opts.onHover(null));

    function resize() {
        const w = el.clientWidth || 300, h = el.clientHeight || 200;
        renderer.setSize(w, h, false); renderer.domElement.style.width = '100%'; renderer.domElement.style.height = '100%';
        camera.aspect = w / h; camera.updateProjectionMatrix(); kick();
    }
    const ro = new ResizeObserver(resize); ro.observe(el); resize();

    return {
        setScene, recolor, highlight, flyTo, reset, ghost, resize, render,
        dispose() { ro.disconnect(); controls.dispose(); renderer.dispose(); el.removeChild(renderer.domElement); },
    };
}

// fill colour per location (thresholds per warehouse): empty grey / under mid green / mid yellow / high orange-red /
// over capacity dark red / blocked or maintenance purple / stock but capacity unknown blue
const FILL = { empty: '#c9ced6', low: '#3fae6a', mid: '#e8b931', high: '#e4572e', over: '#8b1e2d', blocked: '#5b2a6e', unknown: '#4a8fd9' };
function fillKey(L, mid, high) {
    if (L.st && L.st !== 'Active') return 'blocked';
    if (!(+L.q > 0)) return 'empty';
    if (L.f == null) return 'unknown';
    const f = +L.f;
    return f > 100 ? 'over' : f >= high ? 'high' : f >= mid ? 'mid' : 'low';
}
window.wms3d = { create, FILL, fillKey, fillColor: (L, mid, high) => FILL[fillKey(L, mid, high)] };
window.dispatchEvent(new Event('wms3d:ready'));
