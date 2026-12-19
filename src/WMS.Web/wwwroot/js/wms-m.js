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
        focus: function () { setTimeout(function () { var i = document.querySelector('.scan input:not([readonly]), .wz-in input, .qty input'); var sh = [].some.call(document.querySelectorAll('.msheet'), function (x) { return getComputedStyle(x).display !== 'none'; }); if (i && document.activeElement !== i && !sh) i.focus(); }, 30); },
    };

    window.mHome = function () {
        return {
            c: null, code: '', recent: M.recent(), err: '',
            tiles: [
                { href: '/M/Recv', icon: 'ti-package-import', t: 'รับสินค้า', k: 'receipts', s: 'PO ที่รอรับเข้าคลังนี้', key: 'F1' },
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
            open: function (x) { this.load('/M/Api/Put/Item?id=' + encodeURIComponent(x.id)); },
            load: function (u) {
                var self = this; self.loading = true; self.err = '';
                return M.get(u).then(function (j) {
                    self.it = j; self.view = 'task'; self.to = j.suggest[0] || null; self.other = !self.to;
                    self.qty = j.stock ? j.rows[0].qty : null;
                    history.replaceState(null, '', '#' + encodeURIComponent(j.lpn || j.kit || j.rows[0].sku)); M.beep(true);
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
                var it = self.it, b = it.lpnId ? { lpn: it.lpnId, to: code } : it.kit ? { id: it.id, to: code } : { id: it.id, stock: it.stock, qty: +self.qty || null, to: code };
                M.post('/M/Api/Put/Do', b).then(function (j) {
                    var what = it.lpn || (it.kit ? it.kit + ' x ' + it.kits + ' ชุด' : it.rows[0].sku);
                    M.toast('เก็บ ' + what + ' ที่ ' + j.to + ' แล้ว'); M.beep(true);
                    M.log(it.kit ? 'ti-puzzle' : 'ti-check', 'เก็บ ' + what + ' → ' + j.to, it.rows.length > 1 ? it.rows.length + ' รายการ' : it.rows[0].sku + ' · ' + M.n(j.qty || it.rows[0].qty) + ' ' + it.rows[0].uom);
                    self.back();
                }).catch(function (e) { self.err = e.message; M.beep(false); }).finally(function () { self.busy = false; M.focus(); });
            },
            confirm: function () { if (this.to) this.done(this.to.code); },
            total: function () { return this.it ? this.it.rows.reduce(function (a, r) { return a + r.qty; }, 0) : 0; },
        };
    };

    // Pattern mask of a lot template field: Y M D N = digit, A = letter, # = letter or digit, else literal
    // (same rule as LotAttributeRulesService.MatchesPattern / patOk() in wms-receipt.js).
    function patOk(v, p) {
        if (!p) return true; if (v.length !== p.length) return false;
        for (var i = 0; i < p.length; i++) {
            var c = v[i], k = p[i];
            var ok = 'YMDN'.indexOf(k) >= 0 ? /[0-9]/.test(c) : k === 'A' ? /[A-Za-z]/.test(c) : k === '#' ? /[A-Za-z0-9]/.test(c) : c === k;
            if (!ok) return false;
        }
        return true;
    }
    var LOT_SUB = { LotNumber: 'LOT NO.', ExpiryDate: 'EXPIRY', ManufactureDate: 'MFG', SupplierLotNumber: 'SUPPLIER LOT' };
    // default receive unit = biggest Pack Key level allowed for receiving, not pallet / layer (= wmsPage.defUnit)
    function defUnit(us) {
        us = (us || []).slice().sort(function (a, b) { return b.qtyPerBase - a.qtyPerBase; });
        return us.filter(function (u) { return u.levelType !== 'Pallet' && u.levelType !== 'Layer'; })[0] || us[0] || null;
    }
    // dates on a handheld are typed / scanned as text: 15/03/2027, 15-03-27, 150327, 15032027 or 2027-03-15
    function parseD(v) {
        v = (v || '').trim(); var m, d, mo, y;
        if ((m = /^(\d{4})-(\d{1,2})-(\d{1,2})$/.exec(v))) { y = +m[1]; mo = +m[2]; d = +m[3]; }
        else if ((m = /^(\d{1,2})[\/.\-](\d{1,2})[\/.\-](\d{2}|\d{4})$/.exec(v))) { d = +m[1]; mo = +m[2]; y = +m[3]; }
        else if ((m = /^(\d{2})(\d{2})(\d{2}|\d{4})$/.exec(v))) { d = +m[1]; mo = +m[2]; y = +m[3]; }
        else return '';
        if (y < 100) y += 2000; if (y > 2400) y -= 543;   // Buddhist year on Thai labels
        var dt = new Date(Date.UTC(y, mo - 1, d));
        if (dt.getUTCFullYear() !== y || dt.getUTCMonth() !== mo - 1 || dt.getUTCDate() !== d) return '';
        return y + '-' + ('0' + mo).slice(-2) + '-' + ('0' + d).slice(-2);
    }
    function fmtD(v) { var m = /^(\d{4})-(\d{2})-(\d{2})/.exec(v || ''); return m ? m[3] + '/' + m[2] + '/' + m[1] : v; }

    // Receive by PO on the same receipt drafts as /Inbound/Receipts: scan SKU -> Required lot fields one per step
    // (a lot that already exists fills the rest) -> qty / LPN / receiving location -> line saved into the PO's draft.
    // F5 posts the draft (lot template + serial + over-receive checks are the desktop ones).
    window.mRecv = function () {
        return {
            view: 'list', pos: [], wh: null, code: '', loading: false, busy: false, err: '', note: '',
            po: null, lines: [], units: [], rules: [], locs: [], draft: null, del: null, ask: null,
            ln: null, steps: [], opts: [], st: 0, vals: {}, lock: {}, found: null, bad: '', qty: null, uom: null, loc: null, lpn: '', serialHint: false,
            init: function () {
                var self = this;
                window.addEventListener('keydown', function (e) { self.key(e); });
                M.get('/M/Api/Recv/Locs').then(function (j) { self.locs = j; });
                var h = decodeURIComponent(location.hash.replace(/^#/, ''));
                self.list().then(function () { if (h) { self.code = h; self.scan(); } });
            },
            key: function (e) {
                if (this.ask || this.del) { if (e.key === 'Escape') { e.preventDefault(); this.ask = null; this.del = null; M.focus(); } else if (e.key === 'Enter') { e.preventDefault(); this.ask ? this.post() : this.doDel(); } return; }
                if (e.key === 'Escape' && this.view === 'line') { e.preventDefault(); this.prev(); }
                else if (e.key === 'Escape' && this.view === 'po') { e.preventDefault(); this.back(); }
                else if (e.key === 'F5' && this.view === 'po') { e.preventDefault(); this.askPost(); }
                else if (e.key === 'F2' && this.view === 'line') { e.preventDefault(); this.toOpt(); }
                else if (this.view === 'line' && this.cur() && this.cur().list && /^[1-9]$/.test(e.key) && document.activeElement.tagName !== 'INPUT') {
                    var v = this.cur().list[+e.key - 1]; if (v) { e.preventDefault(); this.pick(v); }
                }
            },
            list: function () {
                var self = this; self.loading = true; self.err = '';
                return M.get('/M/Api/Recv/Pos').then(function (j) { self.pos = j.rows || []; self.wh = j.wh; })
                    .catch(function (e) { self.err = e.message; }).finally(function () { self.loading = false; M.focus(); });
            },
            back: function () {
                this.err = ''; this.bad = '';
                if (this.view === 'line') { this.view = 'po'; this.ln = null; M.focus(); return; }
                this.view = 'list'; this.po = null; this.draft = null; history.replaceState(null, '', location.pathname); this.list();
            },
            // ---- PO ----
            openPo: function (p) {
                var self = this; self.loading = true; self.err = '';
                return Promise.all([
                    M.get('/Inbound/Receipts/PoLines/' + p.id),
                    M.get('/Inbound/Receipts/Data?status=Draft&q=' + encodeURIComponent(p.poNumber) + '&wh=' + (self.wh || '') + '&size=20'),
                ]).then(function (r) {
                    var j = r[0]; self.po = j.po; self.lines = j.lines; self.units = j.units; self.rules = j.rules;
                    var d = (r[1].items || []).filter(function (x) { return x.poNumber === p.poNumber; })[0];
                    return d ? M.get('/Inbound/Receipts/Get/' + d.id).then(function (g) { self.draft = g.doc; }) : (self.draft = null);
                }).then(function () { self.view = 'po'; history.replaceState(null, '', '#' + encodeURIComponent(self.po.poNumber)); M.beep(true); })
                    .catch(function (e) { self.err = e.message; M.beep(false); }).finally(function () { self.loading = false; M.focus(); });
            },
            reloadPo: function () { return this.openPo({ id: this.po.id, poNumber: this.po.poNumber }); },
            inDraft: function (l) { return (this.draft ? this.draft.lines : []).filter(function (x) { return x.purchaseOrderLineId === l.purchaseOrderLineId; }).reduce(function (a, x) { return a + (+x.receivedQuantity || 0); }, 0); },
            left: function (l) { return Math.max(0, l.ordered - l.received - this.inDraft(l)); },
            got: function () { var self = this; return self.lines.reduce(function (a, l) { return a + l.received + self.inDraft(l); }, 0); },
            ordered: function () { return this.lines.reduce(function (a, l) { return a + l.ordered; }, 0); },
            pct: function () { var o = this.ordered(); return o ? Math.min(100, Math.round(this.got() / o * 100)) : 0; },
            draftLines: function () { return this.draft ? this.draft.lines : []; },
            unitsOf: function (pid) { return this.units.filter(function (u) { return u.productId === pid; }); },
            ruleOf: function (pid) { return this.rules.filter(function (r) { return r.productId === pid; })[0] || { lot: false, fields: [] }; },
            scan: function () {
                var self = this, c = self.code.trim(); self.code = ''; self.err = ''; if (!c) return;
                if (self.view === 'list') {
                    var hit = self.pos.filter(function (p) { return p.poNumber.toUpperCase() === c.toUpperCase() || (p.externalRef || '').toUpperCase() === c.toUpperCase(); })[0];
                    if (hit) return self.openPo({ id: hit.id, poNumber: hit.poNumber });
                    return M.get('/M/Api/Recv/Pos?q=' + encodeURIComponent(c)).then(function (j) {
                        if (j.rows.length === 1) return self.openPo({ id: j.rows[0].id, poNumber: j.rows[0].poNumber });
                        if (!j.rows.length) throw new Error('ไม่พบ PO ที่รอรับ ' + c + ' ในคลังนี้');
                        self.pos = j.rows; M.beep(true);
                    }).catch(function (e) { self.err = e.message; M.beep(false); M.focus(); });
                }
                if (self.view === 'po') return self.scanSku(c);
                if (self.view === 'line' && self.cur()) { self.vals[self.cur().key] = c; return self.next(); }
            },
            scanSku: function (c) {
                var self = this, u = c.toUpperCase();
                var direct = self.lines.filter(function (l) { return l.productCode.toUpperCase() === u; });
                var go = function (ls) {
                    if (!ls.length) throw new Error(c + ' ไม่อยู่ใน ' + self.po.poNumber);
                    var open = ls.filter(function (l) { return self.left(l) > 0; });
                    self.openLine((open.length ? open : ls)[0]);
                };
                if (direct.length) return go(direct);
                M.get('/M/Api/Scan?code=' + encodeURIComponent(c)).then(function (j) {
                    var ids = j.hits.filter(function (h) { return h.kind === 'sku'; }).map(function (h) { return h.id; });
                    go(self.lines.filter(function (l) { return ids.indexOf(l.productId) >= 0; }));
                }).catch(function (e) { self.err = e.message; M.beep(false); M.focus(); });
            },
            // ---- one line: lot wizard -> qty ----
            openLine: function (l) {
                var self = this, rule = self.ruleOf(l.productId);
                self.ln = l; self.vals = {}; self.lock = {}; self.found = null; self.bad = ''; self.err = ''; self.serialHint = !!rule.serial;
                var st = [];
                if (rule.lot) st.push({ key: 'LotNumber', label: 'Lot', sub: 'LOT NO.', type: 'Text', req: true, max: 50 });
                (rule.fields || []).filter(function (f) { return f.mode === 'Required'; }).sort(function (a, b) { return a.sort - b.sort; })
                    .forEach(function (f) { st.push({ key: f.key, label: f.label, sub: LOT_SUB[f.key] || f.key.replace('Attr', 'LOT ').replace(/LOT 0/, 'LOT '), type: f.type, list: f.list, pattern: f.pattern, max: f.max, req: true }); });
                self.steps = st; self.opts = (rule.fields || []).filter(function (f) { return f.mode !== 'Required'; }).sort(function (a, b) { return a.sort - b.sort; })
                    .map(function (f) { return { key: f.key, label: f.label, sub: LOT_SUB[f.key] || f.key.replace('Attr', 'LOT ').replace(/LOT 0/, 'LOT '), type: f.type, list: f.list, pattern: f.pattern, max: f.max }; });
                if (!rule.lot) self.opts.unshift({ key: 'LotNumber', label: 'Lot', sub: 'LOT NO.', type: 'Text', max: 50 });
                if (l.expectedLot && rule.lot) self.vals.LotNumber = '';
                var units = self.unitsOf(l.productId).filter(function (u) { return u.useReceive !== false; });
                var d = defUnit(units);
                var left = self.left(l), f = d ? d.qtyPerBase : 1;
                self.uom = d && left > 0 && left % f === 0 ? d.uomId : l.uomId;
                self.qty = left > 0 ? (self.uom === l.uomId ? left : left / f) : null;
                self.loc = self.loc || localStorage.getItem('wms.m.rcvloc') || (self.locs[0] && self.locs[0].id);
                if (self.locs.length && !self.locs.some(function (x) { return x.id === self.loc; })) self.loc = self.locs[0].id;
                self.lpn = ''; self.st = st.length ? 0 : 'qty'; self.view = 'line'; M.beep(true); M.focus();
            },
            cur: function () { return typeof this.st === 'number' ? this.steps[this.st] || null : null; },
            // null-safe views for the templates (Alpine re-evaluates bindings once more while an x-if tears down)
            get C() { return this.cur() || {}; },
            get L() { return this.ln || {}; },
            check: function (s, v) {
                v = (v == null ? '' : String(v)).trim();
                if (!v) return s.req ? 'ต้องกรอก ' + s.label : '';
                if (s.max && v.length > s.max) return s.label + ' ยาวเกิน ' + s.max + ' ตัวอักษร';
                if (s.pattern && !patOk(v, s.pattern)) return 'ต้องตามรูปแบบ ' + s.pattern;
                if (s.type === 'Number' && isNaN(+v)) return s.label + ' ต้องเป็นตัวเลข';
                if (s.type === 'Date' && !parseD(v)) return s.label + ' ต้องเป็นวันที่ เช่น 15/03/2027 หรือ 150327';
                if (s.list && s.list.length && s.list.map(function (x) { return x.toUpperCase(); }).indexOf(v.toUpperCase()) < 0) return s.label + ' ต้องเป็น ' + s.list.join(', ');
                return '';
            },
            mask: function (s) {
                var v = this.vals[s.key] || '', out = [];
                for (var i = 0; i < s.pattern.length; i++) {
                    var p = s.pattern[i], lit = 'YMDNA#'.indexOf(p) < 0, ch = i < v.length ? v[i] : p;
                    out.push({ c: ch, cls: lit ? 'l' : i < v.length ? (patOk(v.slice(0, i + 1), s.pattern.slice(0, i + 1)) ? 'f' : 'x') : '' });
                }
                return out;
            },
            pick: function (v) { this.vals[this.cur().key] = v; this.next(); },
            next: function () {
                var self = this, s = self.cur(); if (!s) return self.confirm();
                var v = (self.vals[s.key] || '').trim(); self.vals[s.key] = v;
                self.bad = self.check(s, v); if (self.bad) { M.beep(false); M.focus(); return; }
                if (s.type === 'Date' && v) self.vals[s.key] = parseD(v);
                if (s.key === 'LotNumber') {
                    // same lot already in this draft (not posted yet) -> same values
                    var dl = self.draftLines().filter(function (x) { return x.productId === self.ln.productId && (x.lotNumber || '').toUpperCase() === v.toUpperCase(); })[0];
                    if (dl) {
                        self.lock = {}; self.found = { lot: dl.lotNumber, received: '', draft: true };
                        if (dl.expiryDate) { self.vals.ExpiryDate = dl.expiryDate.slice(0, 10); self.lock.ExpiryDate = 1; }
                        if (dl.manufactureDate) { self.vals.ManufactureDate = dl.manufactureDate.slice(0, 10); self.lock.ManufactureDate = 1; }
                        Object.keys(dl.attrs || {}).forEach(function (k) { if (dl.attrs[k]) { self.vals[k] = dl.attrs[k]; self.lock[k] = 1; } });
                        return self.adv();
                    }
                    self.busy = true;
                    return M.get('/M/Api/Recv/Lot?product=' + self.ln.productId + '&lot=' + encodeURIComponent(v)).then(function (j) {
                        self.found = j.found ? j : null; self.lock = {};
                        if (j.found) {
                            if (j.exp) { self.vals.ExpiryDate = j.exp; self.lock.ExpiryDate = 1; }
                            if (j.mfg) { self.vals.ManufactureDate = j.mfg; self.lock.ManufactureDate = 1; }
                            Object.keys(j.attrs || {}).forEach(function (k) { self.vals[k] = j.attrs[k]; self.lock[k] = 1; });
                        }
                        self.adv();
                    }).catch(function (e) { self.err = e.message; }).finally(function () { self.busy = false; M.focus(); });
                }
                self.adv();
            },
            // next step that still needs a value (a known lot fills them)
            adv: function () {
                var i = this.st + 1;
                while (i < this.steps.length && this.vals[this.steps[i].key]) i++;
                this.st = i < this.steps.length ? i : 'qty'; this.bad = ''; M.beep(true); M.focus();
            },
            prev: function () {
                if (this.st === 'opt') { this.st = 'qty'; return; }
                if (this.st === 'qty') { if (this.steps.length) this.st = this.steps.length - 1; else this.back(); return; }
                if (this.st > 0) { this.st--; this.bad = ''; } else this.back();
                M.focus();
            },
            edit: function (k) {
                if (this.lock[k]) return;
                var i = this.steps.findIndex(function (s) { return s.key === k; }); if (i >= 0) { this.st = i; this.bad = ''; M.focus(); } else this.toOpt();
            },
            newLot: function () { this.vals = {}; this.lock = {}; this.found = null; this.st = 0; M.focus(); },
            toOpt: function () { if (this.st === 'qty' || this.st === 'opt') { this.st = this.st === 'opt' ? 'qty' : 'opt'; M.focus(); } },
            optBad: function () {
                var self = this;
                return self.opts.map(function (s) { return self.check(s, self.vals[s.key]); }).filter(Boolean)[0] || '';
            },
            filled: function () {
                var self = this;
                return self.steps.concat(self.opts).filter(function (s) { return self.vals[s.key]; })
                    .map(function (s) { return { key: s.key, label: s.label, sub: s.sub, v: s.type === 'Date' ? fmtD(self.vals[s.key]) : self.vals[s.key] }; });
            },
            curUnit: function () { var self = this; if (!self.ln) return null; return self.unitsOf(self.ln.productId).filter(function (u) { return u.uomId === self.uom; })[0]; },
            base: function () { var u = this.curUnit(); return (+this.qty || 0) * (u ? u.qtyPerBase : 1); },
            rcvUnits: function () { return this.ln ? this.unitsOf(this.ln.productId).filter(function (u) { return u.useReceive !== false; }).sort(function (a, b) { return b.qtyPerBase - a.qtyPerBase; }) : []; },
            step1: function (d) { this.qty = Math.max(0, (+this.qty || 0) + d); },
            confirm: function () {
                var self = this; if (self.busy) return;
                if (self.st === 'opt') {
                    self.bad = self.optBad(); if (self.bad) return M.beep(false);
                    self.opts.forEach(function (o) { if (o.type === 'Date' && self.vals[o.key]) self.vals[o.key] = parseD(self.vals[o.key]); });
                    self.st = 'qty'; return;
                }
                if (!(+self.qty > 0)) { self.err = 'ใส่จำนวนที่รับ'; M.beep(false); return; }
                if (!self.loc) { self.err = 'ไม่มีตำแหน่งในโซนรับเข้า ตั้งโซนประเภท Receiving ก่อน'; M.beep(false); return; }
                var v = self.vals, attrs = {};
                Object.keys(v).forEach(function (k) { if (/^Attr\d\d$|^SupplierLotNumber$/.test(k) && v[k]) attrs[k] = v[k]; });
                var l = self.ln, line = {
                    purchaseOrderLineId: l.purchaseOrderLineId, productId: l.productId, productCode: l.productCode, entryUomId: self.uom, entryQuantity: +self.qty,
                    locationId: self.loc, lotNumber: v.LotNumber || null, expiryDate: v.ExpiryDate || null, manufactureDate: v.ManufactureDate || null,
                    palletNumber: (self.lpn || '').trim().toUpperCase() || null, attrs: attrs,
                    // part of a virtual kit on the PO: keep the kit columns so the receipt band + group putaway see it
                    kitProductId: l.kitProductId || null, kitGroupNo: l.kitGroupNo || null, qtyPerKit: l.qtyPerKit || null,
                };
                localStorage.setItem('wms.m.rcvloc', self.loc);
                self.busy = true; self.err = '';
                var doc = self.draft ? JSON.parse(JSON.stringify(self.draft)) : { mode: 'PO', purchaseOrderId: self.po.id, ownerId: self.po.ownerId, warehouseId: self.po.warehouseId, lines: [] };
                doc.lines.push(line);
                var u = self.curUnit(), what = l.productCode + ' ' + M.n(self.qty) + ' ' + (u ? u.code : l.baseUomCode);
                M.post('/Inbound/Receipts/Save', doc).then(function () {
                    M.toast('เพิ่ม ' + what + ' ในใบรับแล้ว' + (self.serialHint ? ' · SKU นี้ต้องยิง Serial (F7 ที่หน้าแรก)' : ''));
                    M.log('ti-package-import', 'รับ ' + what, self.po.poNumber + (line.lotNumber ? ' · ล็อต ' + line.lotNumber : ''));
                    self.view = 'po'; self.ln = null; return self.reloadPo();
                }).catch(function (e) { self.err = e.message; M.beep(false); }).finally(function () { self.busy = false; M.focus(); });
            },
            // ---- draft lines / post ----
            askDel: function (x) { this.del = x; },
            doDel: function () {
                var self = this, x = self.del; self.del = null; if (!x) return;
                var doc = JSON.parse(JSON.stringify(self.draft));
                doc.lines = doc.lines.filter(function (y) { return y.lineKey !== x.lineKey; });
                var p = doc.lines.length ? M.post('/Inbound/Receipts/Save', doc) : M.post('/Inbound/Receipts/Discard/' + doc.id, {});
                p.then(function () { M.toast('เอา ' + x.productCode + ' ออกจากใบรับแล้ว'); return self.reloadPo(); }).catch(function (e) { self.err = e.message; });
            },
            askPost: function () { if (this.draftLines().length) this.ask = true; },
            post: function () {
                var self = this; self.ask = null; if (self.busy || !self.draft) return; self.busy = true; self.err = '';
                M.get('/Inbound/Receipts/Get/' + self.draft.id).then(function (g) { return M.post('/Inbound/Receipts/Post', g.doc); })
                    .then(function (j) {
                        M.toast('โพสต์ ' + j.number + ' แล้ว · ของอยู่ที่โซนรับเข้า ไปจัดเก็บได้ (F2 ที่หน้าแรก)'); M.beep(true);
                        M.log('ti-circle-check', 'โพสต์ใบรับ ' + j.number, self.po.poNumber + ' · ' + self.draftLines().length + ' รายการ');
                        return self.reloadPo();
                    }).catch(function (e) { self.err = e.message; M.beep(false); }).finally(function () { self.busy = false; M.focus(); });
            },
            uomCode: function (x) { var u = this.units.filter(function (u) { return u.uomId === x.entryUomId; })[0]; return u ? u.code : x.baseUomCode; },
            fmtD: fmtD,
            dateHint: function () { var v = parseD(this.vals[this.C.key]); return v ? '= ' + fmtD(v) : ''; },
        };
    };

    // Pick job: walk pick points in route order. What was picked is kept per line on this device
    // (localStorage wms.m.pick.<job>) and each order's pick task is submitted as soon as all its lines are done.
    var SHORT = ['ไม่พบของที่ช่อง', 'ของไม่พอ', 'ของเสีย / แตก', 'ล็อตไม่ตรง'];
    window.mPick = function () {
        return {
            view: 'list', jobs: [], job: null, code: '', loading: false, busy: false, err: '', note: '',
            local: {}, skip: [], cnt: 0, locOk: false, sh: null, reasons: SHORT, sent: 0,
            kq: [], kit: null, kSn: {}, kSku: false,
            init: function () {
                var self = this;
                window.addEventListener('keydown', function (e) { self.key(e); });
                var h = decodeURIComponent(location.hash.replace(/^#/, ''));
                self.list().then(function () { if (h) { var j = self.jobs.filter(function (x) { return x.no === h; })[0]; if (j) self.open(j.id); } });
            },
            key: function (e) {
                if (this.sh) {
                    if (e.key === 'Escape') { e.preventDefault(); this.sh = null; M.focus(); }
                    else if (e.key === 'Enter') { e.preventDefault(); this.short(); }
                    else if (/^[1-4]$/.test(e.key) && document.activeElement.tagName !== 'INPUT') { e.preventDefault(); this.sh.reason = SHORT[+e.key - 1]; }
                    return;
                }
                if (this.view === 'kit') {
                    if (e.key === 'Escape') { e.preventDefault(); this.back(); }
                    return;
                }
                if (this.view !== 'job') return;
                if (e.key === 'Escape') { e.preventDefault(); this.back(); }
                else if (e.key === 'F3' && this.cur()) { e.preventDefault(); this.askShort(); }
                else if (e.key === 'F4' && this.cur()) { e.preventDefault(); this.skipIt(); }
            },
            list: function () {
                var self = this; self.loading = true; self.err = '';
                M.get('/Inventory/Kitting/PickQueue').then(function (j) { self.kq = j.rows || []; }).catch(function () { self.kq = []; });
                return M.get('/M/Api/Pick').then(function (j) { self.jobs = j.rows || []; })
                    .catch(function (e) { self.err = e.message; }).finally(function () { self.loading = false; M.focus(); });
            },
            back: function () { this.view = 'list'; this.job = null; this.kit = null; this.err = ''; this.note = ''; history.replaceState(null, '', location.pathname); this.list(); },
            store: function () { return 'wms.m.pick.' + (this.job ? this.job.id : ''); },
            save: function () { try { localStorage.setItem(this.store(), JSON.stringify({ l: this.local, s: this.skip })); } catch (e) { } },
            open: function (id) {
                var self = this; self.loading = true; self.err = '';
                return M.get('/M/Api/Pick/' + id).then(function (j) {
                    self.job = j; self.view = 'job';
                    var st = {}; try { st = JSON.parse(localStorage.getItem(self.store()) || '{}'); } catch (e) { }
                    self.local = st.l || {}; self.skip = st.s || [];
                    // lines the server already closed no longer need a local entry
                    j.points.forEach(function (p) { p.rows.forEach(function (r) { if (!r.open || r.status !== 'Pending') delete self.local[r.line]; }); });
                    self.save(); self.cnt = 0; self.locOk = false;
                    history.replaceState(null, '', '#' + encodeURIComponent(j.no)); M.beep(true);
                    return self.flush();
                }).catch(function (e) { self.err = e.message; M.beep(false); }).finally(function () { self.loading = false; M.focus(); });
            },
            todo: function (r) { return r.open && r.status === 'Pending' && !this.local[r.line]; },
            need: function (p) { var self = this; return p.rows.filter(function (r) { return self.todo(r); }); },
            left: function () {
                var self = this, ps = self.job ? self.job.points.filter(function (p) { return self.need(p).length; }) : [];
                return ps.filter(function (p) { return self.skip.indexOf(p.seq) < 0; }).concat(ps.filter(function (p) { return self.skip.indexOf(p.seq) >= 0; }));
            },
            cur: function () { return this.left()[0] || null; },
            nxt: function () { return this.left()[1] || null; },
            get P() { return this.cur() || { rows: [] }; },
            qty: function (p) { return this.need(p || this.P).reduce(function (a, r) { return a + r.qty; }, 0); },
            total: function () { return this.job ? this.job.points.reduce(function (a, p) { return a + p.rows.reduce(function (b, r) { return b + r.qty; }, 0); }, 0) : 0; },
            got: function () {
                var self = this; if (!self.job) return 0;
                return self.job.points.reduce(function (a, p) { return a + p.rows.reduce(function (b, r) { var l = self.local[r.line]; return b + (l ? l.q : r.status !== 'Pending' ? (+r.picked || 0) : 0); }, 0); }, 0);
            },
            pointsDone: function () { return this.job ? this.job.points.length - this.left().length : 0; },
            pending: function () { return Object.keys(this.local).length; },
            scan: function () {
                var self = this, c = self.code.trim(); self.code = ''; self.err = '';
                if (!c) { if (self.view === 'job' && self.cur()) self.confirm(); else if (self.view === 'kit' && self.kCur()) self.kPick(); return; }   // Enter on an empty box = "ครบ"
                var u = c.toUpperCase();
                if (self.view === 'kit') return self.kScan(c, u);
                if (self.view === 'list') {
                    var kq = self.kq.filter(function (x) { return x.woNumber.toUpperCase() === u; })[0];
                    if (kq) return self.openKit(kq);
                    var j = self.jobs.filter(function (x) { return x.no.toUpperCase() === u; })[0];
                    if (j) return self.open(j.id);
                    return M.get('/M/Api/Pick?q=' + encodeURIComponent(c)).then(function (r) {
                        if (r.rows.length === 1) return self.open(r.rows[0].id);
                        throw new Error(r.rows.length ? 'พบหลายงาน เลือกจากรายการ' : 'ไม่พบงานหยิบ ' + c + ' ที่ยังเปิดในคลังนี้');
                    }).catch(function (e) { self.err = e.message; M.beep(false); M.focus(); });
                }
                var p = self.cur(); if (!p) return;
                if (u === p.loc.toUpperCase()) { self.locOk = true; M.beep(true); return M.focus(); }
                if (u === p.code.toUpperCase()) return self.hit();
                M.get('/M/Api/Scan?code=' + encodeURIComponent(c)).then(function (j) {
                    if (j.hits.some(function (h) { return h.kind === 'sku' && h.id === p.productId; })) return self.hit();
                    if (j.hits.some(function (h) { return h.kind === 'loc'; })) throw new Error('สแกน ' + c + ' · ไม่ใช่ช่อง ' + p.loc);
                    throw new Error('สแกน ' + c + ' · ไม่ใช่ ' + p.code);
                }).catch(function (e) { self.err = e.message; M.beep(false); M.focus(); });
            },
            hit: function () {
                this.locOk = true; this.cnt++; M.beep(true);
                if (this.cnt >= this.qty()) return this.full();
                M.focus();
            },
            // record the current point: found qty spread over its orders in tote order, the rest short with the reason
            put: function (found, reason) {
                var self = this, p = self.cur(); if (!p) return;
                var left = found, tot = self.qty(p);
                self.need(p).forEach(function (r) {
                    var q = Math.min(r.qty, Math.max(0, left)); left -= q;
                    self.local[r.line] = { q: q, st: q === 0 && found === 0 ? 'Skipped' : 'Picked', r: q < r.qty ? reason : null, t: r.task };
                });
                M.log(found < tot ? 'ti-alert-triangle' : 'ti-hand-grab', 'หยิบ ' + p.code + ' ' + M.n(found) + '/' + M.n(tot) + ' ' + (p.unit || ''), self.job.no + ' · ' + p.loc);
                self.skip = self.skip.filter(function (s) { return s !== p.seq; });
                self.cnt = 0; self.locOk = false; self.save(); self.flush(); M.focus();
            },
            full: function () { if (this.cur()) this.put(this.qty(), null); },
            confirm: function () {
                var q = +this.cnt || 0, need = this.qty();
                if (q >= need || q === 0) return this.full();
                this.sh = { found: q, reason: '' };
            },
            askShort: function () { this.sh = { found: +this.cnt || 0, reason: '' }; },
            short: function () {
                var s = this.sh; if (!s) return;
                if (!s.reason) { this.err = 'เลือกเหตุผลที่หยิบไม่ครบ'; return M.beep(false); }
                var f = Math.min(this.qty(), Math.max(0, +s.found || 0));
                this.sh = null; this.put(f, s.reason);
            },
            skipIt: function () {
                var p = this.cur(); if (!p || this.left().length < 2) return;
                this.skip = this.skip.filter(function (s) { return s !== p.seq; }).concat([p.seq]);
                this.cnt = 0; this.locOk = false; this.save(); M.toast('ข้าม ' + p.loc + ' ไว้ทำท้ายสุด'); M.focus();
            },
            // submit every order whose lines are all done on this device
            flush: function () {
                var self = this; if (!self.job || self.busy) return Promise.resolve();
                var byTask = {};
                self.job.points.forEach(function (p) { p.rows.forEach(function (r) { if (r.open && r.status === 'Pending') (byTask[r.task] = byTask[r.task] || []).push(r); }); });
                var ready = Object.keys(byTask).filter(function (t) { return byTask[t].every(function (r) { return self.local[r.line]; }); });
                if (!ready.length) return Promise.resolve();
                self.busy = true;
                return ready.reduce(function (pr, t) {
                    return pr.then(function () {
                        var lines = byTask[t].map(function (r) { var l = self.local[r.line]; return { line: r.line, qty: l.q, status: l.st, reason: l.r }; });
                        return M.post('/M/Api/Pick/Submit', { wave: self.job.id, task: t, lines: lines }).then(function (j) {
                            self.sent++; M.toast('ส่ง ' + j.so + (j.status === 'Picked' ? ' หยิบครบ' : ' หยิบไม่ครบ ' + j.shortLines + ' รายการ'));
                        }).catch(function (e) { self.err = e.message; M.beep(false); });
                    });
                }, Promise.resolve()).then(function () {
                    return M.get('/M/Api/Pick/' + self.job.id).then(function (j) {
                        self.job = j;
                        j.points.forEach(function (p) { p.rows.forEach(function (r) { if (!r.open || r.status !== 'Pending') delete self.local[r.line]; }); });
                        self.save();
                    });
                }).finally(function () { self.busy = false; M.focus(); });
            },
            // ---- kitting work orders: move reserved parts from their bins to the kitting station (same call as the desktop
            // parts tab, POST /Inventory/Kitting/Pick). Serial parts are scanned here (kind Use) so assembly needs no rescan.
            openKit: function (q) {
                var self = this; self.loading = true; self.err = '';
                return Promise.all([M.get('/Inventory/Kitting/Picks/' + q.id), M.get('/Inventory/Kitting/SerialNeeds/' + q.id)]).then(function (r) {
                    var cnt = {};
                    (r[1].counts || []).forEach(function (x) { if (x.kind === 'Use' && x.line) cnt[x.line] = x.count; });
                    self.kit = { id: q.id, no: q.woNumber, kitCode: q.kitCode, planned: q.plannedQty, station: q.station, rows: r[0].rows || [], sn: r[1].lines || {} };
                    self.view = 'kit'; self.kSn = cnt; self.locOk = false; self.kSku = false;
                    history.replaceState(null, '', '#' + encodeURIComponent(q.woNumber)); M.beep(true);
                }).catch(function (e) { self.err = e.message; M.beep(false); }).finally(function () { self.loading = false; M.focus(); });
            },
            kTodo: function () { return this.kit ? this.kit.rows.filter(function (r) { return !r.picked; }) : []; },
            kCur: function () { return this.kTodo()[0] || null; },
            kNext: function () { return this.kTodo()[1] || null; },
            get K() { return this.kCur() || {}; },
            kIsSn: function (r) { return !!(r && this.kit && this.kit.sn[r.lineId]); },
            // serials scanned on the order (server count, kind Use) not yet covering parts already at the station
            kSnHave: function (r) {
                if (!r || !this.kit) return 0;
                var atSt = this.kit.rows.filter(function (x) { return x.picked && x.lineId === r.lineId; }).reduce(function (a, x) { return a + x.qty; }, 0);
                return Math.max(0, (this.kSn[r.lineId] || 0) - atSt);
            },
            kDone: function () { return this.kit ? this.kit.rows.filter(function (r) { return r.picked; }).length : 0; },
            kScan: function (c, u) {
                var self = this, r = self.kCur(); if (!r) return;
                if (u === String(r.from).toUpperCase()) { self.locOk = true; M.beep(true); return M.focus(); }
                if (u === r.sku.toUpperCase()) { self.locOk = true; self.kSku = true; M.beep(true); return M.focus(); }
                if (self.kIsSn(r)) {
                    // anything else on a serial part is a serial: register it on the order now
                    return M.post('/Inventory/Kitting/Serials/' + self.kit.id + '/Use/' + r.lineId, { serials: [c], deviceId: 'm' }).then(function (j) {
                        var rej = (j.rejected || [])[0];
                        if (rej) return M.get('/M/Api/Scan?code=' + encodeURIComponent(c)).catch(function () { return { hits: [] }; }).then(function (x) {
                            // not a serial: say what it was instead
                            if (x.hits.some(function (h) { return h.kind === 'loc'; })) throw new Error('สแกน ' + c + ' · ไม่ใช่ช่อง ' + r.from);
                            if (x.hits.some(function (h) { return h.kind === 'sku'; })) throw new Error('สแกน ' + c + ' · ไม่ใช่ ' + r.sku);
                            throw new Error('Serial ' + (rej.serialNo || c) + ' · ' + (rej.error || 'ใช้ไม่ได้'));
                        });
                        self.kSn[r.lineId] = j.count;
                        if (!j.saved) throw new Error('Serial ' + c + ' ยิงในใบงานนี้ไปแล้ว'); self.kSku = true; self.locOk = true; M.beep(true);
                        if ((j.warnings || []).length) M.toast(j.warnings[0]);
                        if (self.kSnHave(r) >= r.qty) self.kPick();
                    }).catch(function (e) { self.err = e.message; M.beep(false); }).finally(function () { M.focus(); });
                }
                M.get('/M/Api/Scan?code=' + encodeURIComponent(c)).then(function (j) {
                    if (j.hits.some(function (h) { return h.kind === 'sku' && h.id === r.productId; })) { self.locOk = true; self.kSku = true; M.beep(true); return; }
                    if (j.hits.some(function (h) { return h.kind === 'loc'; })) throw new Error('สแกน ' + c + ' · ไม่ใช่ช่อง ' + r.from);
                    throw new Error('สแกน ' + c + ' · ไม่ใช่ ' + r.sku);
                }).catch(function (e) { self.err = e.message; M.beep(false); }).finally(function () { M.focus(); });
            },
            kPick: function () {
                var self = this, r = self.kCur(); if (!r || self.busy) return;
                if (self.kIsSn(r) && self.kSnHave(r) < r.qty) { self.err = 'ยิง Serial ' + r.sku + ' ให้ครบก่อน · ' + self.kSnHave(r) + ' / ' + M.n(r.qty); M.beep(false); return M.focus(); }
                self.busy = true; self.err = '';
                return M.post('/Inventory/Kitting/Pick/' + self.kit.id, { allocId: r.allocId }).then(function (j) {
                    M.log('ti-puzzle', 'หยิบ ' + r.sku + ' ' + M.n(j.qty) + ' ' + (r.uom || '') + ' ไป ' + self.kit.station, self.kit.no + ' · ' + r.from);
                    return M.get('/Inventory/Kitting/Picks/' + self.kit.id).then(function (p) { self.kit.rows = p.rows || []; });
                }).then(function () {
                    self.locOk = false; self.kSku = false; M.beep(true);
                    if (!self.kCur()) M.toast('หยิบครบ ' + self.kit.no + ' · ของอยู่ที่ ' + self.kit.station);
                }).catch(function (e) { self.err = e.message; M.beep(false); }).finally(function () { self.busy = false; M.focus(); });
            },
            kAge: function (q) { var h = q.releasedAt ? Math.max(0, Math.round((Date.now() - new Date(q.releasedAt + (/Z|[+-]\d\d:?\d\d$/.test(q.releasedAt) ? '' : 'Z')).getTime()) / 3600000)) : 0; return h >= 24 ? Math.floor(h / 24) + ' วัน' : h + ' ชม.'; },
            totes: function (p) { var self = this; return (p || self.P).rows.filter(function (r) { return self.todo(r); }); },
            jobType: function (t) { return { single: 'ใบเดียว', zone: 'แยกโซน', batch: 'รวมหลายออเดอร์' }[t] || t; },
        };
    };

    // Pack: the queue is /M/Api/Pack, every action is the desk's /PackStation service (cartons, serials, box + weight rules).
    var PACK_SHORT = ['สินค้าไม่ครบจากการหยิบ', 'ของเสีย / แตก', 'ลูกค้าขอส่งเท่าที่มี', 'หัวหน้าสั่งปิด'];
    window.mPack = function () {
        return {
            view: 'list', rows: [], S: null, fb: { ok: true, kind: 'idle', message: '' }, code: '', loading: false, busy: false, err: '',
            serialFor: null, serialCode: '', lastHit: null, sh: null, weight: '', reason: '', reasons: PACK_SHORT, pendingScan: '', afterBox: false,
            init: function () {
                var self = this;
                window.addEventListener('keydown', function (e) { self.key(e); });
                var h = decodeURIComponent(location.hash.replace(/^#/, ''));
                self.list().then(function () { if (h) self.openSo(h); });
            },
            key: function (e) {
                var self = this;
                if (self.sh) {
                    if (e.key === 'Escape') { e.preventDefault(); self.sh = null; self.afterBox = false; M.focus(); }
                    else if (self.sh === 'box' && /^[1-9]$/.test(e.key)) { var b = self.boxes()[+e.key - 1]; if (b) { e.preventDefault(); self.pickBox(b); } }
                    else if (self.sh === 'short' && /^[1-4]$/.test(e.key)) { e.preventDefault(); self.reason = PACK_SHORT[+e.key - 1]; }
                    else if (self.sh === 'short' && e.key === 'Enter' && self.reason) { e.preventDefault(); self.closeOrder(self.reason); }
                    return;
                }
                if (self.view !== 'order') return;
                if (self.closed()) { if (e.key === 'Enter' || e.key === 'Escape') { e.preventDefault(); self.back(); } return; }
                if (e.key === 'Escape') { e.preventDefault(); self.back(); }
                else if (e.key === 'F2') { e.preventDefault(); self.askBox(); }
                else if (e.key === 'F9' && self.next() === 'carton') { e.preventDefault(); self.askClose(); }
                else if (e.key === 'F10' && !self.S.isComplete) { e.preventDefault(); self.askShort(); }
            },
            list: function () {
                var self = this; self.loading = true; self.err = '';
                return M.get('/M/Api/Pack').then(function (j) { self.rows = j.rows || []; })
                    .catch(function (e) { self.err = e.message; }).finally(function () { self.loading = false; M.focus(); });
            },
            back: function () { this.view = 'list'; this.S = null; this.serialFor = null; this.fb = { ok: true, kind: 'idle', message: '' }; history.replaceState(null, '', location.pathname); this.list(); },
            call: function (u, b) {
                var self = this; self.busy = true;
                return M.post(u, b).then(function (s) { self.apply(s); return s; })
                    .catch(function (e) { self.fb = { ok: false, kind: 'error', message: e.message }; M.beep(false); })
                    .finally(function () { self.busy = false; M.focus(); });
            },
            openSo: function (no) {
                var self = this; self.err = '';
                return self.call('/PackStation/Scan', { task: null, carton: null, value: no }).then(function (s) {
                    if (!s || !s.order) { self.view = 'list'; self.err = s && s.feedback ? s.feedback.message : 'ไม่พบออเดอร์'; return; }
                    self.view = 'order'; history.replaceState(null, '', '#' + encodeURIComponent(s.order.soNumber));
                    if (s.feedback && s.feedback.kind === 'order') self.fb = { ok: true, kind: 'order', message: '' };
                });
            },
            apply: function (s) {
                var self = this, f = s.feedback || { ok: true, kind: 'idle', message: '' };
                if (s.order) self.S = s;
                self.fb = f;
                if (f.kind !== 'idle') M.beep(f.ok);
                if (f.kind === 'needSerial') { self.serialFor = f.productId; self.serialCode = f.productCode || ''; }
                else if (f.ok || !self.serialFor) { self.serialFor = null; self.serialCode = ''; }
                if (f.ok && f.productId) self.lastHit = f.productId;
                if (f.kind === 'needCarton') { self.pendingScan = self.lastScan || ''; self.sh = 'box'; }
                if (f.kind === 'needBox') { self.afterBox = true; self.sh = 'box'; }
                if (f.kind === 'needWeight') { self.weight = ''; self.sh = 'weight'; }
                if (f.kind === 'short') { self.reason = ''; self.sh = 'short'; }
                if (f.kind === 'closed' && f.printCartonId && (f.printManifest || f.printCaseMark)) self.print(f.printCartonId, f.printManifest, f.printCaseMark);
                if (f.kind === 'orderClosed' && s.order) M.log('ti-package', 'แพ็ก ' + s.order.soNumber, s.cartonCount + ' กล่อง');
            },
            scan: function () {
                var self = this, c = self.code.trim(); self.code = '';
                if (self.view === 'list') { if (c) self.openSo(c); return; }
                if (!c) { self.primary(); return; }
                self.lastScan = c;
                self.call('/PackStation/Scan', { task: self.S.order.packTaskId, carton: null, value: c, serialFor: self.serialFor });
            },
            open: function () { return this.S && this.S.carton && this.S.carton.status === 'Open' ? this.S.carton : null; },
            closed: function () { return !!(this.S && this.S.order && this.S.order.status !== 'Pending'); },
            lineDone: function () { return this.S ? this.S.lines.filter(function (l) { return l.remaining <= 0; }).length : 0; },
            next: function () { var o = this.open(); return o && o.pieces > 0 ? 'carton' : this.S && this.S.isComplete ? 'order' : null; },
            primary: function () { var n = this.next(); if (n === 'carton') this.askClose(); else if (n === 'order') this.closeOrder(null); },
            boxes: function () { return this.S ? this.S.boxes.filter(function (b) { return b.isActive; }).slice(0, 9) : []; },
            dims: function (b) { return b.internalLengthCm ? [b.internalLengthCm, b.internalWidthCm, b.internalHeightCm].map(function (x) { return +x; }).join('×') : ''; },
            askBox: function () { if (!this.boxes().length) { this.fb = { ok: false, kind: 'error', message: 'เจ้าของสินค้านี้ยังไม่มีขนาดกล่องให้เลือก' }; return; } this.sh = 'box'; },
            pickBox: function (b) {
                var self = this, o = self.open(); self.sh = null;
                var p = o ? self.call('/PackStation/ChangeBox', { carton: o.id, box: b.id }) : self.call('/PackStation/OpenCarton', { task: self.S.order.packTaskId, box: b.id });
                p.then(function (s) {
                    if (!s || !s.feedback || !s.feedback.ok) return;
                    if (self.afterBox) { self.afterBox = false; self.askClose(); }
                    else if (self.pendingScan) { var v = self.pendingScan; self.pendingScan = ''; self.code = v; self.scan(); }
                });
            },
            askClose: function () { if (this.S.settings.requireWeight) { this.weight = ''; this.sh = 'weight'; } else this.closeCarton(); },
            closeCarton: function () {
                var self = this, o = self.open(); if (!o) return;
                if (self.sh === 'weight' && self.S.settings.requireWeight && !(+self.weight > 0)) return;
                var w = self.weight === '' || self.weight === null ? null : +self.weight; self.sh = null;
                self.call('/PackStation/CloseCarton', { carton: o.id, weight: w, delta: 0 }).then(function (s) {
                    // the last carton closed and nothing is left: close the order in the same go
                    if (s && s.feedback && s.feedback.kind === 'closed' && s.isComplete) self.closeOrder(null);
                });
            },
            askShort: function () { this.reason = ''; this.sh = 'short'; },
            closeOrder: function (reason) {
                var self = this; self.sh = null;
                return self.call('/PackStation/CloseOrder', { task: self.S.order.packTaskId, reason: reason });
            },
            fbStyle: function () {
                var k = this.fb.kind;
                if (!this.fb.ok && ['needSerial', 'needCarton', 'short', 'needBox', 'needWeight'].indexOf(k) < 0) return { color: 'var(--error)', background: 'var(--error-bg)', borderColor: 'var(--error)' };
                if (this.fb.ok && k !== 'needSerial') return { color: 'var(--ok)', background: 'var(--ok-bg)', borderColor: 'var(--ok)' };
                return {};
            },
            print: function (cartonId, manifest, casemark) {
                var jobs = []; if (manifest) jobs.push('manifest'); if (casemark) jobs.push('casemark');
                var run = function () {
                    var what = jobs.shift(); if (!what) return;
                    var f = document.createElement('iframe'); f.style.cssText = 'position:fixed;right:0;bottom:0;width:0;height:0;border:0';
                    f.src = '/PackStation/Print/' + what + '/' + cartonId + '?auto=1';
                    f.onload = function () { setTimeout(function () { f.remove(); run(); }, 1500); };
                    document.body.appendChild(f);
                    M.post('/PackStation/Printed', { carton: cartonId, delta: 0, what: what }).catch(function () { });
                };
                run();
            },
        };
    };

    // Cycle count (blind): sessions from /M/Api/Count, each line saved at once (ICycleCountService on the server).
    window.mCount = function () {
        return {
            view: 'list', rows: [], C: null, code: '', loading: false, busy: false, err: '', info: '', skip: [], cur: null, locOk: false, sel: null, q: '', ask: null, sent: false,
            init: function () {
                var self = this;
                window.addEventListener('keydown', function (e) { self.key(e); });
                var h = decodeURIComponent(location.hash.replace(/^#/, ''));
                self.list().then(function () { var r = self.rows.filter(function (x) { return x.no === h; })[0]; if (r) self.open(r.id); });
            },
            key: function (e) {
                var self = this;
                if (self.ask) { if (e.key === 'Escape') { e.preventDefault(); self.ask = null; M.focus(); } else if (e.key === 'Enter') { e.preventDefault(); self.empty(); } return; }
                if (self.view !== 'count') return;
                if (!self.L) { if (e.key === 'Escape') { e.preventDefault(); self.back(); } else if (e.key === 'Enter' && !self.sent) { e.preventDefault(); self.submit(); } return; }
                if (self.sel && /^[0-9]$/.test(e.key) && document.activeElement.tagName !== 'INPUT') { e.preventDefault(); self.key2(e.key); }
                else if (e.key === 'Escape' && !self.sel) { e.preventDefault(); self.back(); }
                else if (e.key === 'F3' && self.locOk && self.pendingAt().length) { e.preventDefault(); self.ask = 'empty'; }
                else if (e.key === 'F4' && self.leftLocs().length > 1) { e.preventDefault(); self.skipIt(); }
            },
            list: function () {
                var self = this; self.loading = true; self.err = '';
                return M.get('/M/Api/Count').then(function (j) { self.rows = j.rows || []; })
                    .catch(function (e) { self.err = e.message; }).finally(function () { self.loading = false; M.focus(); });
            },
            back: function () { this.view = 'list'; this.C = null; this.sel = null; this.err = ''; this.info = ''; history.replaceState(null, '', location.pathname); this.list(); },
            open: function (id) {
                var self = this; self.loading = true; self.err = '';
                return M.get('/M/Api/Count/' + id).then(function (j) {
                    self.C = j; self.view = 'count'; self.skip = []; self.cur = null; self.locOk = false; self.sel = null; self.sent = j.status !== 'Counting';
                    history.replaceState(null, '', '#' + encodeURIComponent(j.no)); M.beep(true);
                }).catch(function (e) { self.err = e.message; M.beep(false); }).finally(function () { self.loading = false; M.focus(); });
            },
            allLines: function () { return this.C ? [].concat.apply([], this.C.locs.map(function (l) { return l.lines; })) : []; },
            doneLines: function () { return this.allLines().filter(function (l) { return l.status !== 'Pending'; }).length; },
            leftLocs: function () {
                var self = this, ls = self.C ? self.C.locs.filter(function (l) { return l.lines.some(function (x) { return x.status === 'Pending'; }); }) : [];
                return ls.filter(function (l) { return self.skip.indexOf(l.id) < 0; }).concat(ls.filter(function (l) { return self.skip.indexOf(l.id) >= 0; }));
            },
            // the location on screen: one picked by hand (recount) or the next one with lines left
            get L() { var self = this; if (!self.C) return null; if (self.cur) { var c = self.C.locs.filter(function (l) { return l.id === self.cur; })[0]; if (c) return c; } return self.leftLocs()[0] || null; },
            get S() { var self = this, L = self.L; return (L && L.lines.filter(function (l) { return l.line === self.sel; })[0]) || { }; },
            nextLoc: function () { var self = this, L = self.L; return self.leftLocs().filter(function (l) { return !L || l.id !== L.id; })[0] || null; },
            locIx: function () { var L = this.L; return L ? this.C.locs.indexOf(L) : this.C.locs.length; },
            pendingAt: function () { return this.L ? this.L.lines.filter(function (l) { return l.status === 'Pending'; }) : []; },
            goLoc: function (x) { this.cur = x.id; this.locOk = false; this.sel = null; this.err = ''; M.focus(); },
            skipIt: function () { var L = this.L; if (!L) return; this.skip = this.skip.filter(function (s) { return s !== L.id; }).concat([L.id]); this.cur = null; this.locOk = false; this.sel = null; this.err = ''; M.focus(); },
            pick: function (l) { if (!this.locOk) { this.err = 'สแกนป้ายตำแหน่งก่อน'; M.beep(false); return; } if (l.mine) { this.err = 'คุณนับรายการนี้ครั้งแรกแล้ว · ให้คนอื่นนับซ้ำ'; M.beep(false); return; } this.err = ''; this.sel = l.line; this.q = l.status === 'Pending' ? '' : String(+l.qty); this.focusQty(); },
            focusQty: function () { setTimeout(function () { var i = document.querySelector('.qty input'); if (i) { i.focus(); i.select(); } }, 40); },
            key2: function (k) { this.q = k === 'C' ? '' : k === '⌫' ? this.q.slice(0, -1) : (this.q === '0' ? '' : this.q) + k; },
            scan: function () {
                var self = this, c = self.code.trim(), u = c.toUpperCase(); self.code = ''; self.err = '';
                if (self.view === 'list') { var r = self.rows.filter(function (x) { return x.no.toUpperCase() === u; })[0]; if (r) self.open(r.id); else { self.err = 'ไม่พบรอบนับ ' + c; M.beep(false); } return; }
                if (!c) return;
                var loc = self.C.locs.filter(function (l) { return l.code.toUpperCase() === u; })[0];
                if (loc) { self.cur = loc.id; self.locOk = true; self.sel = null; M.beep(true); M.focus(); return; }
                if (!self.locOk) { self.err = 'สแกนป้ายตำแหน่ง ' + self.L.code + ' ก่อน'; M.beep(false); return; }
                var match = function (ids) {
                    var ls = self.L.lines.filter(function (l) { return ids.indexOf(l.productId) >= 0 || l.code.toUpperCase() === u || (l.lpn && l.lpn.toUpperCase() === u); });
                    return ls.filter(function (l) { return l.status === 'Pending'; })[0] || ls[0];
                };
                var hit = match([]);
                var p = hit ? Promise.resolve(hit) : M.get('/M/Api/Scan?code=' + encodeURIComponent(c)).then(function (j) {
                    var h = match(j.hits.filter(function (x) { return x.kind === 'sku'; }).map(function (x) { return x.id; }));
                    if (h) return h;
                    if (j.hits.some(function (x) { return x.kind === 'loc'; })) throw new Error(c + ' ไม่อยู่ในรอบนับนี้');
                    throw new Error(j.hits.length ? c + ' ไม่อยู่ในรายการที่ตำแหน่งนี้ · แจ้งหัวหน้าเพิ่มในรอบนับ' : 'ไม่รู้จักบาร์โค้ด ' + c);
                });
                p.then(function (l) { M.beep(true); self.pick(l); }).catch(function (e) { self.err = e.message; M.beep(false); M.focus(); });
            },
            post: function (lines) {
                var self = this; self.busy = true; self.err = '';
                var keep = self.cur;
                return M.post('/M/Api/Count/Save', { id: self.C.id, lines: lines }).then(function (j) {
                    self.C = j; self.sel = null; self.q = ''; M.beep(true);
                    // stay on a hand-picked location until it is done, then move on with the walk
                    var L = j.locs.filter(function (l) { return l.id === keep; })[0];
                    if (!L || !L.lines.some(function (x) { return x.status === 'Pending'; })) { self.cur = null; self.locOk = false; }
                }).catch(function (e) { self.err = e.message; M.beep(false); }).finally(function () { self.busy = false; M.focus(); });
            },
            save: function () {
                if (!this.sel || this.q === '' || isNaN(+this.q) || +this.q < 0) { this.err = 'ใส่จำนวนที่นับได้'; return; }
                var L = this.L; this.cur = L ? L.id : null;
                this.post([{ line: this.sel, qty: +this.q, status: 'Counted' }]);
            },
            empty: function () {
                this.ask = null; var L = this.L; this.cur = L ? L.id : null;
                var ls = this.pendingAt().map(function (l) { return { line: l.line, qty: 0, status: 'Counted' }; });
                if (ls.length) this.post(ls);
            },
            submit: function () {
                var self = this; self.busy = true; self.err = '';
                M.post('/M/Api/Count/Submit', { id: self.C.id }).then(function (j) {
                    M.log('ti-checklist', 'ส่งรอบนับ ' + self.C.no, self.doneLines() + ' รายการ');
                    if (j.recount) { var id = self.C.id; return self.open(id).then(function () { self.info = 'ต่างจากระบบเกินเกณฑ์ ' + j.recount + ' รายการ · ให้พนักงานคนอื่นนับซ้ำ'; }); }
                    self.sent = true; M.beep(true);
                })
                    .catch(function (e) { self.err = e.message; M.beep(false); }).finally(function () { self.busy = false; });
            },
        };
    };
})();
