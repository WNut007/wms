// Scan app /M (MobileController): shared helpers + the real screens (home, Locate, Putaway).
// Scanner-first: one big scan box that always has focus; hardware keys F1..F7 / Enter / Esc drive the screen.
(function () {
    'use strict';
    function hdr() { return { Accept: 'application/json', 'X-Requested-With': 'XMLHttpRequest' }; }
    function res(r) {
        if (r.status === 401) throw new Error('หมดเวลาล็อกอิน · ล็อกอินใหม่แล้วกลับมาหน้านี้');
        return r.json().catch(function () { return {}; }).then(function (j) { if (!r.ok) throw new Error(j.error || ('HTTP ' + r.status)); return j; });
    }
    var M = window.M = {
        get: function (u) { return fetch(u, { credentials: 'same-origin', headers: hdr() }).then(res); },
        post: function (u, b) {
            var m = document.querySelector('meta[name=csrf]'), h = hdr();
            h['Content-Type'] = 'application/json'; h.RequestVerificationToken = m ? m.content : '';
            return fetch(u, { method: 'POST', credentials: 'same-origin', headers: h, body: JSON.stringify(b) }).then(res);
        },
        toast: function (m) { window.dispatchEvent(new CustomEvent('mtoast', { detail: m })); },
        n: function (v) { return (+v || 0).toLocaleString('en-US', { maximumFractionDigits: 2 }); },
        ago: function (mins) { return mins < 60 ? mins + ' นาที' : mins < 1440 ? Math.floor(mins / 60) + ' ชม. ' + (mins % 60) + ' นาที' : Math.floor(mins / 1440) + ' วัน'; },
        beep: function (ok) { try { if (navigator.vibrate) navigator.vibrate(ok ? 40 : [80, 60, 80]); } catch (e) { } },
        // "ล่าสุดของฉัน" on this device (last 8 actions)
        log: function (icon, title, sub) {
            try {
                var a = JSON.parse(localStorage.getItem('wms.m.recent') || '[]');
                var d = new Date(); var t = ('0' + d.getHours()).slice(-2) + ':' + ('0' + d.getMinutes()).slice(-2);
                a.unshift({ i: icon, t: title, s: t + (sub ? ' · ' + sub : '') }); localStorage.setItem('wms.m.recent', JSON.stringify(a.slice(0, 8)));
            } catch (e) { }
        },
        recent: function () { try { return JSON.parse(localStorage.getItem('wms.m.recent') || '[]'); } catch (e) { return []; } },
        focus: function () { setTimeout(function () { var i = document.querySelector('.scan input:not([readonly])'); if (i && document.activeElement !== i && !document.querySelector('.msheet')) i.focus(); }, 30); },
    };

    window.mHome = function () {
        return {
            c: null, code: '', recent: M.recent(), err: '',
            tiles: [
                { href: '/M/Recv', icon: 'ti-package-import', t: 'รับสินค้า', k: 'receipts', s: 'ใบรับที่ยังไม่โพสต์', key: 'F1' },
                { href: '/M/Put', icon: 'ti-arrow-bar-to-down', t: 'จัดเก็บ', k: 'putaway', s: 'LPN / ของรอเก็บที่โซนรับ', key: 'F2', warn: true },
                { href: '/M/Pick', icon: 'ti-hand-grab', t: 'หยิบ', k: 'picks', s: 'งานหยิบที่ยังเปิด', key: 'F3' },
                { href: '/M/Pack', icon: 'ti-package', t: 'แพ็ก', k: 'packs', s: 'ออเดอร์รอแพ็ก', key: 'F4' },
                { href: '/M/Count', icon: 'ti-checklist', t: 'นับสต็อก', k: 'counts', s: 'รอบนับที่กำลังนับ', key: 'F5' },
                { href: '/M/Locate', icon: 'ti-map-search', t: 'ค้นหา', k: '', s: 'สินค้า ตำแหน่ง LPN', key: 'F6' },
                { href: '/M/Serial', icon: 'ti-barcode', t: 'ยิง Serial', k: '', s: 'รับเข้า · หยิบ', key: 'F7' },
            ],
            init: function () {
                var self = this;
                M.get('/M/Api/Home').then(function (j) { self.c = j; }).catch(function (e) { self.err = e.message; });
                window.addEventListener('keydown', function (e) {
                    var t = self.tiles.filter(function (x) { return x.key === e.key; })[0];
                    if (t) { e.preventDefault(); location.href = t.href; }
                });
                M.focus();
            },
            count: function (t) { return t.k && this.c ? this.c[t.k] : null; },
            scan: function () { var c = this.code.trim(); if (c) location.href = '/M/Locate?q=' + encodeURIComponent(c); },
        };
    };

    window.mLocate = function () {
        return {
            code: '', last: '', d: null, loading: false, err: '',
            init: function () {
                var q = new URLSearchParams(location.search).get('q');
                if (q) { this.code = q; this.scan(); } else M.focus();
            },
            scan: function () {
                var self = this, c = self.code.trim(); if (!c) return;
                self.loading = true; self.err = ''; self.last = c;
                M.get('/M/Api/Locate?code=' + encodeURIComponent(c)).then(function (j) { self.d = j; M.beep(true); history.replaceState(null, '', '?q=' + encodeURIComponent(c)); })
                    .catch(function (e) { self.err = e.message; self.d = null; M.beep(false); })
                    .finally(function () { self.loading = false; self.code = ''; M.focus(); });
            },
            kindText: function () { return !this.d ? '' : { loc: 'ตำแหน่ง', lpn: 'LPN', sku: this.d.skus > 1 ? 'SKU · ' + this.d.skus + ' Storer' : 'SKU' }[this.d.kind]; },
            sum: function (f) { return (this.d ? this.d.rows : []).reduce(function (a, r) { return a + (+r[f] || 0); }, 0); },
            icon: function (r) { return r.hold ? 'ti-lock' : r.ztype === 'Picking' ? 'ti-hand-grab' : r.ztype === 'Receiving' || r.ztype === 'Staging' ? 'ti-truck-loading' : r.lpn ? 'ti-stack-2' : 'ti-map-pin'; },
            go: function (c) { this.code = c; this.scan(); },
        };
    };

    window.mPut = function () {
        return {
            view: 'list', items: [], it: null, code: '', to: null, qty: null, loading: false, err: '', busy: false, other: false,
            init: function () {
                var self = this;
                window.addEventListener('keydown', function (e) {
                    if (e.key === 'Escape' && self.view === 'task') { e.preventDefault(); self.back(); }
                    if (e.key === 'F2' && self.view === 'task') { e.preventDefault(); self.other = !self.other; M.focus(); }
                });
                var h = decodeURIComponent(location.hash.replace(/^#/, ''));
                self.list().then(function () { if (h) { self.code = h; self.scan(); } });
            },
            list: function () {
                var self = this; self.loading = true; self.err = '';
                return M.get('/M/Api/Put').then(function (j) { self.items = j.items || []; })
                    .catch(function (e) { self.err = e.message; }).finally(function () { self.loading = false; M.focus(); });
            },
            back: function () { this.view = 'list'; this.it = null; this.to = null; this.other = false; this.err = ''; history.replaceState(null, '', location.pathname); this.list(); },
            open: function (x) { this.load(x.stock ? '/M/Api/Put/Item?stock=' + x.stock : '/M/Api/Put/Item?code=' + encodeURIComponent(x.lpn)); },
            load: function (u) {
                var self = this; self.loading = true; self.err = '';
                return M.get(u).then(function (j) {
                    self.it = j; self.view = 'task'; self.to = j.suggest[0] || null; self.other = !self.to;
                    self.qty = j.stock ? j.rows[0].qty : null;
                    history.replaceState(null, '', '#' + encodeURIComponent(j.lpn || j.rows[0].sku)); M.beep(true);
                }).catch(function (e) { self.err = e.message; M.beep(false); }).finally(function () { self.loading = false; M.focus(); });
            },
            // list: scan LPN / SKU to open it. task: scan a bin to confirm (the suggested one, or any bin with F2).
            scan: function () {
                var self = this, c = self.code.trim().toUpperCase(); self.code = ''; if (!c) return;
                if (self.view === 'list') return self.load('/M/Api/Put/Item?code=' + encodeURIComponent(c));
                if (self.to && c === self.to.code) return self.done(c);
                var alt = self.it.suggest.filter(function (s) { return s.code === c; })[0];
                if (alt || self.other) return self.done(c);
                self.err = 'สแกน ' + c + ' ไม่ตรงตำแหน่งที่แนะนำ · กด F2 ถ้าจะเก็บที่อื่น'; M.beep(false); M.focus();
            },
            done: function (code) {
                var self = this; if (self.busy) return; self.busy = true; self.err = '';
                var it = self.it, b = it.lpnId ? { lpn: it.lpnId, to: code } : { stock: it.stock, qty: +self.qty || null, to: code };
                M.post('/M/Api/Put/Do', b).then(function (j) {
                    var what = it.lpn || it.rows[0].sku;
                    M.toast('เก็บ ' + what + ' ที่ ' + j.to + ' แล้ว'); M.beep(true);
                    M.log('ti-check', 'เก็บ ' + what + ' → ' + j.to, it.rows.length > 1 ? it.rows.length + ' รายการ' : it.rows[0].sku + ' · ' + M.n(j.qty || it.rows[0].qty) + ' ' + it.rows[0].uom);
                    self.back();
                }).catch(function (e) { self.err = e.message; M.beep(false); }).finally(function () { self.busy = false; M.focus(); });
            },
            confirm: function () { if (this.to) this.done(this.to.code); },
            total: function () { return this.it ? this.it.rows.reduce(function (a, r) { return a + r.qty; }, 0) : 0; },
        };
    };
})();
