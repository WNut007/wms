// Create-order form (Alpine component omsOrderForm). Sections 1–3 are the order header; section 4 is the
// line grid. Lines are saved to a server-side draft as they are typed (OmsOrdersController.Drafts.cs), so
// the grid pages on the server, survives a closed tab (?draft= in the URL) and big orders stay fast.
// Grid rules: server paging + prefetch, loading skeleton, empty states with an icon, colours from theme tokens.
(function () {
    'use strict';
    var csrf = function () { var m = document.querySelector('meta[name=csrf]'); return m ? m.content : ''; };
    var PAGE = 50;

    document.addEventListener('alpine:init', function () { Alpine.data('omsOrderForm', omsOrderForm); });

    function omsOrderForm(cfg) {
        var u = cfg.urls, D = function (id, tail) { return u.drafts + '/' + id + (tail ? '/' + tail : ''); };
        return {
            cfg: cfg,
            h: { orderDate: cfg.today, shipBy: '', referenceNo: '', recipientName: '', recipientPhone: '', postalCode: '', subDistrictId: '',
                 addressLine: '', deliveryMethod: 'Carrier', paymentMethod: 'Prepaid', shippingFee: 0, orderDiscount: 0, note: '' },
            subs: [], district: '', province: '', zipBusy: false, zipLooked: '',
            err: {}, formError: '', problems: [], saving: false,

            // Draft + grid state
            draftId: null, resumeList: [], rows: [], page: 1, filtered: 0, totals: { lines: 0, qty: 0, kg: 0, noKg: 0, amount: 0 },
            gq: '', order: 'new', loading: false, loaded: false, ver: 0, cache: {}, lineErr: {},
            lotCols: [], cellErr: {}, sel: {}, bulkMode: '', bulkVal: '', bulkUom: '', bulkBusy: false,
            fold: false, unfolded: false, edit: null, editVal: '', flash: null, dragId: null, dragOverId: null, undo: null, points: [], catalog: null, busy: false,

            // Entry row (sticky, top of the grid)
            e: { q: '', hits: [], hi: 0, open: false, pos: {}, prod: null, prev: null, qty: 1, uomId: '', uoms: [], price: '', region: '', pointId: '', before: null, seq: 0, adding: false, lot: {} },

            init: function () {
                var self = this;
                this._root = this.$root;
                this.loadCatalog();
                this.json(u.points).then(function (p) { self.points = p || []; });
                if (u.lotCols) this.json(u.lotCols).then(function (c) { self.lotCols = c || []; }, function () { self.lotCols = []; });
                var id = new URLSearchParams(location.search).get('draft');
                if (id) this.resume(id); else {
                    this.loaded = true;
                    this.json(D('Open')).then(function (l) { self.resumeList = l || []; });
                }
                var saveSoon = Alpine.debounce ? Alpine.debounce(function () { self.saveHeader(); }, 700) : function () { self.saveHeader(); };
                this.$watch('h', function () { if (self.draftId && !self.restoring) saveSoon(); }, { deep: true });
                window.addEventListener('beforeunload', function () { self.saveHeader(true); });
                // Keep the teleported results list glued to the search box while anything scrolls or resizes.
                var place = function () { if (self.e.open) self.ePlace(); };
                window.addEventListener('scroll', place, true);
                window.addEventListener('resize', place);
            },

            // ── helpers ──────────────────────────────────────────────────────
            lotKeyName: function (k) { var m = /^Attr(\d+)$/.exec(k); return m ? 'LOT ' + (+m[1]) : { ExpiryDate: 'EXPIRY', ManufactureDate: 'MFG', SupplierLotNumber: 'SUPPLIER LOT' }[k] || k; },
            lotOf: function (r, k) { return (r.lot || {})[k] || ''; },
            lotBody: function (lot) {
                var o = {}, n = 0;
                Object.keys(lot || {}).forEach(function (k) { var v = (lot[k] == null ? '' : String(lot[k])).trim(); if (v) { o[k] = v; n++; } });
                return n ? o : null;
            },
            fmt: function (n) { return (Number(n) || 0).toLocaleString('th-TH', { minimumFractionDigits: 2, maximumFractionDigits: 2 }); },
            n0: function (n) { return (Number(n) || 0).toLocaleString('th-TH', { maximumFractionDigits: 4 }); },
            kg: function (n) { return n == null ? '—' : (Number(n) || 0).toLocaleString('th-TH', { maximumFractionDigits: 3 }); },
            json: function (url) { return fetch(url, { headers: { Accept: 'application/json' } }).then(function (r) { return r.ok ? r.json() : null; }); },
            post: function (url, body, keepalive) {
                return fetch(url, { method: 'POST', keepalive: !!keepalive, headers: { 'Content-Type': 'application/json', Accept: 'application/json', RequestVerificationToken: csrf() },
                    body: JSON.stringify(body == null ? {} : body) })
                    .then(function (r) {
                        return r.json().catch(function () { return {}; }).then(function (j) {
                            if (!r.ok) { var x = new Error(j.error || ('ทำรายการไม่สำเร็จ (' + r.status + ')')); x.closed = j.closed; throw x; }
                            return j;
                        });
                    });
            },
            fail: function (x) { oms.toast(x.message); if (x.closed) { this.draftId = null; this.rows = []; this.setUrl(); } },

            // ── header: address ──────────────────────────────────────────────
            zipHelp: function () {
                if (this.zipBusy) return 'กำลังค้นหา…';
                if (this.h.postalCode.length === 5 && this.zipLooked === this.h.postalCode && !this.subs.length) return 'ไม่พบรหัสไปรษณีย์นี้';
                return this.subs.length ? 'พบ ' + this.subs.length + ' ตำบล' : '5 หลัก';
            },
            postalChanged: function (keep) {
                var self = this, code = (this.h.postalCode || '').replace(/\D/g, '').slice(0, 5);
                this.h.postalCode = code;
                if (code.length !== 5) { this.subs = []; this.h.subDistrictId = ''; this.district = this.province = ''; return; }
                if (code === this.zipLooked) return;
                this.zipBusy = true;
                this.json(u.postal.replace('__', code)).then(function (list) {
                    list = list || [];
                    self.zipBusy = false; self.zipLooked = code; self.subs = list;
                    var mine = keep && list.some(function (s) { return s.id === self.h.subDistrictId; });
                    if (!mine) self.h.subDistrictId = list.length === 1 ? list[0].id : '';
                    self.subChanged();
                });
            },
            subChanged: function () {
                var id = this.h.subDistrictId, s = this.subs.find(function (x) { return x.id === id; }) || this.subs[0];
                var oneDistrict = this.subs.length && this.subs.every(function (x) { return x.district === this.subs[0].district; }, this);
                this.district = s && (id || oneDistrict) ? s.district : '';
                this.province = s ? s.province : '';
            },
            payHint: function () {
                return { Prepaid: 'ลูกค้าจ่ายแล้ว ขนส่งไม่ต้องเก็บเงิน', COD: 'ขนส่งเก็บเงินยอดสุทธิจากผู้รับ', Transfer: 'ออเดอร์รอสลิปโอนก่อนส่ง' }[this.h.paymentMethod];
            },
            grand: function () { return Math.max(0, (+this.totals.amount || 0) + (+this.h.shippingFee || 0) - (+this.h.orderDiscount || 0)); },

            // ── draft lifecycle ──────────────────────────────────────────────
            setUrl: function () {
                if (cfg.mode === 'page') {
                    var url = location.pathname + (this.draftId ? '?draft=' + this.draftId : '');
                    history.replaceState(null, '', url);
                } else {
                    var a = document.getElementById('omsCreateFull');
                    if (a) a.href = u.page + (this.draftId ? '?draft=' + this.draftId : '');
                }
            },
            ensureDraft: function () {
                var self = this;
                if (this.draftId) return Promise.resolve(this.draftId);
                if (this._starting) return this._starting;
                this._starting = this.post(u.drafts, this.h).then(function (r) { self.draftId = r.id; self.setUrl(); self._starting = null; return r.id; },
                    function (x) { self._starting = null; throw x; });
                return this._starting;
            },
            resume: function (id) {
                var self = this;
                this.loading = true;
                this.json(D(id)).then(function (d) {
                    if (!d || d.status !== 'Open') {
                        self.loading = false; self.loaded = true; self.draftId = null; self.setUrl();
                        oms.toast('ใบร่างนี้ถูกยืนยันหรือทิ้งไปแล้ว เริ่มใบใหม่'); return;
                    }
                    self.draftId = d.id; self.resumeList = []; self.setUrl();
                    if (d.header) {
                        self.restoring = true;
                        try { Object.assign(self.h, JSON.parse(d.header)); } catch (e) { }
                        self.$nextTick(function () { self.restoring = false; });
                        if ((self.h.postalCode || '').length === 5) self.postalChanged(true);
                    }
                    self.totals = d.totals;
                    if (d.totals && d.totals.lines && self.hdrOk()) self.fold = true;   // resumed draft: header done, go straight to lines
                    self.load(1);
                });
            },
            saveHeader: function (keepalive) {
                if (!this.draftId || this.saving) return;
                var body = JSON.stringify(this.h);
                if (body === this._savedHeader) return;
                this._savedHeader = body;
                this.post(D(this.draftId, 'Header'), this.h, keepalive).catch(function () { });
            },
            discard: function () {
                var self = this;
                if (!this.draftId) { this.close(); return; }
                var go = function () { self.post(D(self.draftId, 'Discard')).then(function () { self.draftId = null; self.close(); }, function (x) { self.fail(x); }); };
                if (!this.totals.lines) { go(); return; }
                oms.confirm('ใบร่างนี้มี ' + this.totals.lines + ' รายการ ทิ้งแล้วกู้คืนไม่ได้', { title: 'ทิ้งใบร่าง', ok: 'ทิ้งใบร่าง', cancel: 'เก็บไว้', danger: true })
                    .then(function (yes) { if (yes) go(); });
            },
            close: function () {
                this.saveHeader(true);
                if (cfg.mode === 'panel') oms.closeOver(); else window.location.href = u.index;
            },

            // ── catalogue (in-browser product search) ─────────────────────────
            loadCatalog: function () {
                var self = this;
                fetch(u.catalog, { headers: { Accept: 'application/json' } }).then(function (r) { return r.ok && r.status !== 204 ? r.json() : null; })
                    .then(function (c) {
                        if (!c) return;
                        c.byId = {};
                        c.items.forEach(function (p) { p.h = (p.c + ' ' + p.n + ' ' + (p.e || '') + ' ' + (p.s || '') + ' ' + (p.b || '')).toLowerCase(); c.byId[p.id] = p; });
                        self.catalog = c;
                    }).catch(function () { });
            },
            unitsOf: function (productId) {
                var self = this, p = this.catalog && this.catalog.byId[productId];
                if (p) return Promise.resolve(p.u.map(function (x) { return { id: x.id, code: x.c, factor: x.x, price: x.p, kg: x.kg, isBase: x.b }; }));
                return this.json(u.uoms.replace('00000000-0000-0000-0000-000000000000', productId)).then(function (l) {
                    return (l || []).map(function (x) { return { id: x.id, code: x.code, factor: x.factor, price: x.price, kg: x.kg, isBase: x.isBase }; });
                });
            },

            // ── entry row ────────────────────────────────────────────────────
            eSearch: function () {
                var self = this, q = this.e.q.trim().toLowerCase(), my = ++this.e.seq;
                this.e.prod = null;
                if (!q) { this.e.hits = []; this.e.open = false; return; }
                var local = [];
                if (this.catalog) {
                    var words = q.split(/\s+/);
                    for (var i = 0; i < this.catalog.items.length && local.length < 30; i++) {
                        var p = this.catalog.items[i];
                        if (words.every(function (w) { return p.h.indexOf(w) >= 0; })) local.push(p);
                    }
                    local.sort(function (a, b) {
                        var ax = a.c.toLowerCase() === q || (a.b || '') === q ? 0 : a.c.toLowerCase().indexOf(q) === 0 ? 1 : 2;
                        var bx = b.c.toLowerCase() === q || (b.b || '') === q ? 0 : b.c.toLowerCase().indexOf(q) === 0 ? 1 : 2;
                        return ax - bx || (b.f || 0) - (a.f || 0);
                    });
                    local = local.slice(0, 12).map(function (p) {
                        var base = p.u.find(function (x) { return x.b; }) || p.u[0] || {};
                        return { id: p.id, code: p.c, name: p.n, nameEn: p.e, sku: p.s, barcode: p.b, uom: base.c, price: base.p, isSku: false };
                    });
                }
                this.e.hits = local; this.e.hi = 0; this.e.open = true; this.$nextTick(function () { self.ePlace(); });
                // Server: pack / bundle SKUs always, products too when the catalogue is not loaded or is partial.
                clearTimeout(this._eT);
                this._eT = setTimeout(function () {
                    self.busy = true;
                    self.json(u.products + '?q=' + encodeURIComponent(self.e.q.trim())).then(function (list) {
                        self.busy = false;
                        if (my !== self.e.seq || !list) return;
                        var more = list.filter(function (o) { return o.isSku || !self.catalog || !self.catalog.complete; })
                            .filter(function (o) { return !self.e.hits.some(function (h) { return h.id === o.id; }); });
                        self.e.hits = self.e.hits.concat(more);
                    });
                }, 220);
            },
            // Results list lives in <body> (x-teleport) with fixed coordinates taken from the search box:
            // nothing can clip it. Opens below; flips above when there is clearly more room there.
            ePlace: function () {
                var el = this.$refs.esearch; if (!el) return;
                var r = el.closest('.ab-in').getBoundingClientRect(), vh = window.innerHeight, vw = window.innerWidth;
                var below = vh - r.bottom - 12, above = r.top - 12, up = below < 280 && above > below;
                var w = Math.min(Math.max(r.width, 760), vw - 24), left = Math.max(12, Math.min(r.left, vw - w - 12));
                this.e.pos = { left: left + 'px', width: w + 'px', maxHeight: Math.max(160, Math.min(520, up ? above : below)) + 'px',
                    top: up ? 'auto' : (r.bottom + 4) + 'px', bottom: up ? (vh - r.top + 4) + 'px' : 'auto' };
            },
            // Back to the product search box. It is hidden while a product is picked and Alpine shows it again
            // a frame or two later, so keep trying until the focus actually lands.
            focusSearch: function () {
                var self = this, n = 0;
                (function go() {
                    var i = self.$refs.esearch;
                    if (i) { i.focus(); if (document.activeElement === i) return; }
                    if (++n < 20) requestAnimationFrame(go);
                })();
            },
            eFocus: function () {
                var self = this;
                if (!this.fold && !this.unfolded && this.hdrOk()) {
                    this.fold = true;
                    this.$nextTick(function () { var b = self._root.querySelector('tr.ent'); if (b) b.scrollIntoView({ block: 'nearest' }); });
                }
                if (this.e.hits.length) { this.e.open = true; this.$nextTick(function () { self.ePlace(); }); }
            },
            mark: function (t) {
                var esc = function (x) { return String(x).replace(/[&<>"]/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]; }); };
                var q = this.e.q.trim(); t = t == null ? '' : String(t);
                var i = q ? t.toLowerCase().indexOf(q.toLowerCase()) : -1;
                return i < 0 ? esc(t) : esc(t.slice(0, i)) + '<mark>' + esc(t.slice(i, i + q.length)) + '</mark>' + esc(t.slice(i + q.length));
            },
            eSummary: function () {
                var x = this.eUom(), q = +this.e.qty || 0, parts = [];
                if (x && x.kg != null) parts.push(this.kg(x.kg) + ' กก./หน่วย · รวม ' + this.kg(x.kg * q) + ' กก.');
                if (this.e.price !== '' && this.e.price != null) parts.push('฿' + this.fmt(q * (+this.e.price || 0)));
                return parts.join(' · ');
            },
            // ── sections 1–3 fold ────────────────────────────────────────────
            hdrOk: function () { var h = this.h; return !!(h.orderDate && h.recipientName && h.recipientPhone && h.postalCode && h.subDistrictId && h.addressLine); },
            unfold: function (id) {
                var self = this; this.fold = false; this.unfolded = true;
                this.$nextTick(function () { var el = document.getElementById(id); if (el) { el.scrollIntoView({ block: 'start' }); var f = el.parentNode.querySelector('input:not([readonly]),select'); if (f) f.focus(); } });
            },
            sum1: function () { var h = this.h; return 'สั่ง ' + (h.orderDate || '—') + (h.shipBy ? ' · ส่งภายใน ' + h.shipBy : '') + (h.referenceNo ? ' · อ้างอิง ' + h.referenceNo : ''); },
            sum2: function () { var h = this.h; return [h.recipientName, h.recipientPhone, h.postalCode + ' ' + (this.district || '') + ' ' + (this.province || '')].join(' · '); },
            sum3: function () {
                var h = this.h, pay = { Prepaid: 'ชำระแล้ว', COD: 'เก็บเงินปลายทาง', Transfer: 'โอน (รอสลิป)' }[h.paymentMethod] || h.paymentMethod;
                return (h.deliveryMethod === 'SelfPickup' ? 'มารับเอง' : 'ขนส่ง') + ' · ' + pay + ' · ค่าส่ง ฿' + this.fmt(+h.shippingFee || 0);
            },
            eMove: function (d) {
                var n = this.e.hits.length; if (!n) return; this.e.hi = (this.e.hi + d + n) % n;
                this.$nextTick(function () { var tr = document.querySelector('#omsAcList tbody tr[aria-selected=true]'); if (tr) tr.scrollIntoView({ block: 'nearest' }); });
            },
            eClear: function () {
                var self = this;
                this.e.prod = null; this.e.q = ''; this.e.uoms = []; this.e.uomId = ''; this.e.price = '';
                this.$nextTick(function () { self.$refs.esearch.focus(); });
            },
            // Back to the search box with the picked code typed in (qty / unit / price / จุดส่ง stay as they are).
            eEdit: function () {
                if (!this.e.prod) return;   // focus + click both fire: only the first one switches
                var self = this, code = this.e.prod.code;
                this.e.prev = this.e.prod; this.e.prod = null; this.e.q = code;
                this.$nextTick(function () { var i = self.$refs.esearch; i.focus(); i.select(); self.eSearch(); });
            },
            // Left the search box without choosing anything new: keep the product that was picked before.
            eBlur: function () {
                var e = this.e;
                setTimeout(function () {
                    e.open = false;
                    if (!e.prod && e.prev && e.q.trim() === e.prev.code) e.prod = e.prev;
                    if (e.prod) e.prev = null;
                }, 150);
            },
            ePick: function (i) {
                var self = this, o = this.e.hits[i == null ? this.e.hi : i];
                if (!o) return;
                this.e.prod = o; this.e.prev = null; this.e.q = o.code + ' · ' + o.name; this.e.hits = []; this.e.open = false;
                this.e.price = o.price == null ? '' : o.price;
                if (o.isSku) { this.e.uoms = [{ id: '', code: o.uom }]; this.e.uomId = ''; }
                else {
                    this.e.uoms = [{ id: o.uomId || '', code: o.uom }]; this.e.uomId = o.uomId || '';
                    this.unitsOf(o.id).then(function (l) {
                        if (!l.length || self.e.prod !== o) return;
                        self.e.uoms = l;
                        var base = l.find(function (x) { return x.isBase; }) || l[0];
                        if (!l.some(function (x) { return x.id === self.e.uomId; })) self.e.uomId = base.id;
                        self.eUomChanged();
                    });
                }
                // Look the qty box up from the form root: a mouse pick runs from the results list, which is teleported
                // to <body>, and there $refs can't see the entry row, so the focus was lost when the search box hid.
                this.$nextTick(function () { var q = self._root.querySelector('[x-ref=eqty]'); if (q) { q.focus(); q.select(); } });
            },
            eUom: function () { var id = this.e.uomId; return this.e.uoms.find(function (x) { return x.id === id; }); },
            eUomChanged: function () { var x = this.eUom(); if (x && x.price != null) this.e.price = x.price; },
            eKey: function (ev) {
                if (this.e.open && this.e.hits.length && ev.target === this.$refs.esearch) { this.ePick(); return; }
                this.add();
            },
            regions: function () {
                var seen = {}, out = [];
                this.points.forEach(function (p) { if (!seen[p.region]) { seen[p.region] = 1; out.push(p.region); } });
                return out;
            },
            branches: function (region) { return this.points.filter(function (p) { return p.region === region; }); },
            pointName: function (id) {
                var p = id && this.points.find(function (x) { return x.id === id; });
                return p ? p.region + ' › ' + p.name : '';
            },
            add: function () {
                var self = this, e = this.e;
                if (!e.prod) { if (e.q.trim()) oms.toast('เลือกสินค้าจากรายการที่ค้นพบก่อน'); this.$refs.esearch.focus(); return; }
                var qty = +e.qty;
                if (!(qty > 0)) { oms.toast('จำนวนต้องมากกว่า 0'); this.$refs.eqty.focus(); return; }
                if (e.adding) return;
                e.adding = true;
                var body = { productId: e.prod.isSku ? null : e.prod.id, productCode: e.prod.code, uomId: e.uomId || null, quantity: qty,
                             unitPrice: e.price === '' || e.price == null ? null : +e.price, lineDiscount: 0, deliveryPointId: e.pointId || null, beforeLineId: e.before,
                             lot: e.prod.isSku ? null : this.lotBody(e.lot) };
                this.ensureDraft().then(function (id) { return self.post(D(id, 'Lines'), body); }).then(function (r) {
                    e.adding = false; self.totals = r.totals;
                    e.q = ''; e.prod = null; e.qty = 1; e.uoms = []; e.uomId = ''; e.price = ''; e.before = null; e.lot = {};   // delivery point stays for the next line
                    self.gq = ''; self.reload(r.rows[0] && r.rows[0].id);
                    self.focusSearch();
                }, function (x) { e.adding = false; self.fail(x); });
            },

            // ── grid paging ──────────────────────────────────────────────────
            key: function (p) { return [this.ver, this.order, this.gq, p].join('|'); },
            pageUrl: function (p) { return D(this.draftId, 'Lines') + '?page=' + p + '&size=' + PAGE + '&order=' + this.order + '&q=' + encodeURIComponent(this.gq.trim()); },
            load: function (p) {
                var self = this;
                if (!this.draftId) { this.rows = []; this.filtered = 0; this.loaded = true; return; }
                var k = this.key(p), hit = this.cache[k];
                this.page = p;
                var show = function (r) {
                    if (self.key(p) !== k) return;
                    self.rows = r.rows; self.filtered = r.filtered; self.totals = r.totals; self.loading = false; self.loaded = true;
                    if (!r.rows.length && p > 1 && r.filtered) self.load(Math.ceil(r.filtered / PAGE));
                    self.prefetch(p + 1);
                };
                if (hit) { show(hit); return; }
                this.loading = true;
                this.json(this.pageUrl(p)).then(function (r) {
                    if (!r) { self.loading = false; oms.toast('โหลดรายการไม่สำเร็จ'); return; }
                    self.cache[k] = r; show(r);
                });
            },
            prefetch: function (p) {
                var self = this, k = this.key(p);
                if (this.cache[k] || (p - 1) * PAGE >= this.filtered) return;
                this.json(this.pageUrl(p)).then(function (r) { if (r) self.cache[k] = r; });
            },
            reload: function (flashId) { this.ver++; this.cache = {}; this.flash = flashId || null; this.load(this.order === 'new' && flashId ? 1 : this.page); },
            setOrder: function (o) { if (this.order !== o) { this.order = o; this.load(1); } },
            gSearch: function () { this.load(1); },
            pages: function () { return Math.max(1, Math.ceil(this.filtered / PAGE)); },
            from: function () { return this.filtered ? (this.page - 1) * PAGE + 1 : 0; },
            to: function () { return Math.min(this.filtered, this.page * PAGE); },
            canDrag: function () { return !this.gq.trim(); },
            // Patch rows already on screen with the server's fresh copy (edits) without a reload.
            patch: function (rows, totals) {
                var self = this;
                rows.forEach(function (r) { var i = self.rows.findIndex(function (x) { return x.id === r.id; }); if (i >= 0) self.rows.splice(i, 1, r); });
                if (totals) this.totals = totals;
                this.ver++; this.cache = {};
            },

            // ── row maths ────────────────────────────────────────────────────
            total: function (r) { return Math.max(0, Math.round(((+r.qty || 0) * (+r.price || 0) - (+r.disc || 0)) * 100) / 100); },
            rowKg: function (r) { return r.kg == null ? null : Math.round(r.kg * r.qty * 1000) / 1000; },

            // ── selection + bulk bar ─────────────────────────────────────────
            selIds: function () { var s = this.sel; return Object.keys(s).filter(function (k) { return s[k]; }).map(Number); },
            selCount: function () { return this.selIds().length; },
            isSel: function (id) { return !!this.sel[id]; },
            toggleSel: function (id, on) { this.sel[id] = on; },
            allOnPage: function () { var s = this.sel; return this.rows.length > 0 && this.rows.every(function (r) { return s[r.id]; }); },
            selectPage: function (on) { var s = this.sel; this.rows.forEach(function (r) { s[r.id] = on; }); },
            clearSel: function () { this.sel = {}; this.bulkMode = ''; },
            bulkOpen: function (mode) {
                this.bulkMode = this.bulkMode === mode ? '' : mode; this.bulkVal = ''; this.bulkUom = '';
                var self = this; this.$nextTick(function () { var x = self.$refs.bulkInput; if (x) x.focus(); });
            },
            bulkApply: function () {
                var ids = this.selIds(), m = this.bulkMode, v = this.bulkVal;
                if (!ids.length) return;
                if (m === 'qty') { if (!(+v > 0)) { oms.toast('จำนวนต้องมากกว่า 0'); return; } this.doEdit(ids, { quantity: +v }, 'เปลี่ยนจำนวน'); }
                else if (m === 'uom') { if (!v.trim()) return; this.doEdit(ids, { uomCode: v.trim() }, 'เปลี่ยนหน่วย'); }
                else if (m === 'point') { this.doEdit(ids, v ? { deliveryPointId: v } : { clearDeliveryPoint: true }, 'เปลี่ยนจุดส่ง'); }
                this.bulkMode = '';
            },

            // ── line actions (all with undo where it makes sense) ────────────
            doEdit: function (ids, patch, label) {
                var self = this;
                patch.ids = ids;
                return this.post(D(this.draftId, 'Edit'), patch).then(function (r) {
                    self.patch(r.rows, r.totals);
                    ids.forEach(function (id) { delete self.lineErr[id]; });
                    var msg = label + ' ' + (r.before ? r.before.length : r.rows.length) + ' รายการ' + (r.skipped ? ' · ข้าม ' + r.skipped + ' รายการ (ชิ้นส่วนชุดแก้ที่บรรทัดชุด หรือไม่มีหน่วยนี้)' : '');
                    if (r.before && r.before.length) self.offerUndo(msg, function () {
                        return self.post(D(self.draftId, 'Restore'), r.before).then(function (x) { self.patch(x.rows, x.totals); });
                    });
                    else oms.toast(msg);
                }, function (x) { self.fail(x); });
            },
            dup: function (ids) {
                var self = this;
                this.post(D(this.draftId, 'Duplicate'), { ids: ids }).then(function (r) {
                    self.totals = r.totals; self.reload();
                    var added = r.rows.map(function (x) { return x.id; });
                    self.offerUndo('ทำซ้ำ ' + added.length + ' รายการ', function () {
                        return self.post(D(self.draftId, 'Delete'), { ids: added }).then(function (x) { self.totals = x.totals; self.reload(); });
                    });
                }, function (x) { self.fail(x); });
            },
            del: function (ids) {
                var self = this;
                if (!ids || !ids.length) return;
                var one = ids.length === 1 && this.rows.find(function (x) { return x.id === ids[0]; });
                oms.confirm(one ? 'ลบบรรทัด #' + one.no + ' ' + one.code + ' · ' + one.name + '?' : 'ลบ ' + ids.length + ' รายการที่เลือก?',
                    { title: 'ลบรายการสินค้า', ok: 'ลบ', danger: true })
                    .then(function (yes) { if (yes) self.doDel(ids); });
            },
            doDel: function (ids) {
                var self = this;
                this.post(D(this.draftId, 'Delete'), { ids: ids }).then(function (r) {
                    ids.forEach(function (id) { delete self.sel[id]; delete self.lineErr[id]; });
                    self.totals = r.totals; self.reload();
                    self.offerUndo('ลบ ' + ids.length + ' รายการ', function () {
                        return self.post(D(self.draftId, 'Undelete'), { ids: ids }).then(function (x) { self.totals = x.totals; self.reload(); });
                    });
                }, function (x) { self.fail(x); });
            },
            insertAbove: function (r) {
                if (r.kind === 'Component' && this.kitOf(r)) r = this.kitOf(r);
                this.e.before = r.id; this.e.beforeNo = r.no;
                var self = this; this.$nextTick(function () { self.$refs.esearch.focus(); });
            },
            move: function (lineId, beforeId) {
                var self = this;
                this.post(D(this.draftId, 'Move'), { lineId: lineId, beforeLineId: beforeId }).then(function () { self.reload(); }, function (x) { self.fail(x); });
            },
            moveBy: function (r, d) {
                if (!this.canDrag()) { oms.toast('ล้างคำค้นก่อนจึงย้ายแถวได้'); return; }
                var i = this.rows.indexOf(r);
                if (d < 0 && i > 0) this.move(r.id, this.beforeFor(i - 1, true));
                else if (d > 0 && i < this.rows.length - 1) this.move(r.id, this.beforeFor(i + 1, false));
            },
            // Draft line the moved row must sit in front of (server order = sequence) so that on screen it lands
            // just above (above=true) or just below rows[ti]. In "newest first" the screen is reversed sequence.
            beforeFor: function (ti, above) {
                var rows = this.rows, rev = this.order === 'new';
                if (above !== rev) return rows[ti].id;
                return rev ? (ti > 0 ? rows[ti - 1].id : this.prevPageLast()) : (rows[ti + 1] ? rows[ti + 1].id : this.nextPageFirst());
            },
            prevPageLast: function () {
                var prev = this.page > 1 && this.cache[this.key(this.page - 1)];
                return prev && prev.rows.length ? prev.rows[prev.rows.length - 1].id : null;   // null = end of the draft
            },
            dragStart: function (ev, r) {
                this.dragId = r.id;
                if (ev.dataTransfer) { ev.dataTransfer.effectAllowed = 'move'; try { ev.dataTransfer.setData('text/plain', String(r.id)); } catch (x) { } }
            },
            nextPageFirst: function () {
                var next = this.cache[this.key(this.page + 1)];
                return next && next.rows.length ? next.rows[0].id : null;   // null = end of the draft
            },
            drop: function (target) {
                var from = this.dragId; this.dragId = this.dragOverId = null;
                if (from == null || from === target.id || !this.canDrag()) return;
                var ti = this.rows.indexOf(target), fi = this.rows.findIndex(function (x) { return x.id === from; });
                // Dropped on a row: the dragged row takes its place (above it when moving up, below it when moving down).
                this.move(from, this.beforeFor(ti, !(fi >= 0 && fi < ti)));
            },
            offerUndo: function (msg, fn) {
                var self = this;
                clearTimeout(this._uT);
                this.undo = { msg: msg, fn: fn };
                this._uT = setTimeout(function () { self.undo = null; }, 8000);
            },
            doUndo: function () {
                var u2 = this.undo; this.undo = null;
                if (u2) u2.fn().then(function () { oms.toast('ย้อนกลับแล้ว'); }, function (x) { oms.toast(x.message); });
            },
            rowKey: function (ev, r) {
                if (this.edit) return;
                if (ev.altKey && (ev.key === 'ArrowUp' || ev.key === 'ArrowDown')) { ev.preventDefault(); this.moveBy(r, ev.key === 'ArrowUp' ? -1 : 1); }
                else if (ev.key === 'Delete') { ev.preventDefault(); this.del([r.id]); }
                else if ((ev.ctrlKey || ev.metaKey) && ev.key.toLowerCase() === 'd') { ev.preventDefault(); this.dup([r.id]); }
                else if (ev.key === 'Enter' || ev.key === 'F2') { ev.preventDefault(); this.startEdit(r, 'qty'); }
                else if (ev.key === ' ') { ev.preventDefault(); this.toggleSel(r.id, !this.isSel(r.id)); }
                else if (ev.key === 'ArrowDown' || ev.key === 'ArrowUp') {
                    ev.preventDefault();
                    var tr = ev.currentTarget[ev.key === 'ArrowDown' ? 'nextElementSibling' : 'previousElementSibling'];
                    while (tr && !tr.dataset.id) tr = tr[ev.key === 'ArrowDown' ? 'nextElementSibling' : 'previousElementSibling'];
                    if (tr) tr.focus();
                }
            },

            // ── in-cell edit (double-click a cell, or แก้ไข on the hover bar) ──
            isEdit: function (r, f) { return this.edit && this.edit.id === r.id && this.edit.f === f; },
            // Virtual kit: components follow their kit line; only lot can be set on a component, never on the kit.
            locked: function (r, f) {
                if (r.kind === 'Component') return f.indexOf('lot:') !== 0;
                return r.kind === 'Kit' && f.indexOf('lot:') === 0;
            },
            kitOf: function (r) { var p = r.parent; return this.rows.find(function (x) { return x.id === p; }); },
            startEdit: function (r, f) {
                var self = this;
                if (this.isEdit(r, f)) return;   // click inside the open editor
                if (this.locked(r, f)) { if (r.kind === 'Component' && f !== 'point') oms.toast('ชิ้นส่วนของชุดเสมือน แก้ที่บรรทัดชุดแทน'); return; }
                this.edit = { id: r.id, f: f, units: [] };
                this.editVal = f.indexOf('lot:') === 0 ? this.lotOf(r, f.slice(4)) : f === 'qty' ? r.qty : f === 'price' ? (r.price == null ? '' : r.price) : f === 'disc' ? r.disc : f === 'uom' ? (r.uomId || '') : (r.point || '');
                if (f === 'uom' && r.productId) this.unitsOf(r.productId).then(function (l) { if (self.edit && self.edit.id === r.id) self.edit.units = l; });
                this.$nextTick(function () {
                    var el = self._root.querySelector('[data-edit]');
                    if (el) { el.focus(); if (el.select) el.select(); }
                });
            },
            cancelEdit: function () {
                var id = this.edit && this.edit.id; this.edit = null;
                var self = this; this.$nextTick(function () { var tr = self._root.querySelector('tr[data-id="' + id + '"]'); if (tr) tr.focus(); });
            },
            // Tab / Shift+Tab: save this cell and open the next editable cell (wraps to the next / previous row).
            tabEdit: function (r, f, back) {
                var F = ['qty', 'uom'].concat(this.lotCols.map(function (c) { return 'lot:' + c.key; })).concat(['price', 'disc', 'point']), rows = this.rows, ri = rows.findIndex(function (x) { return x.id === r.id; }), fi = F.indexOf(f);
                var nr = null, nf = null;
                for (var k = 0; k < F.length * 2 && ri >= 0; k++) {
                    fi += back ? -1 : 1;
                    if (fi < 0) { fi = F.length - 1; ri--; } else if (fi >= F.length) { fi = 0; ri++; }
                    if (ri < 0 || ri >= rows.length) break;
                    if ((F[fi] === 'uom' || F[fi].indexOf('lot:') === 0) && !rows[ri].productId) continue;
                    if (this.locked(rows[ri], F[fi])) continue;
                    nr = rows[ri]; nf = F[fi]; break;
                }
                this.commitEdit(r.id, f, !!nr);
                if (nr) this.startEdit(nr, nf);
            },
            commitEdit: function (id, f, keepFocus) {
                var ed = this.edit; if (!ed) return;
                if (id != null && (ed.id !== id || ed.f !== f)) return;   // late blur from an editor that is already gone
                var r = this.rows.find(function (x) { return x.id === ed.id; }), v = this.editVal, patch = null;
                this.edit = null;
                if (!r) return;
                if (ed.f === 'qty') { if (!(+v > 0)) { oms.toast('จำนวนต้องมากกว่า 0'); return; } if (+v !== r.qty) patch = { quantity: +v }; }
                else if (ed.f === 'price') { if (v === '' || +v < 0) { oms.toast('ราคาต้องไม่ติดลบ'); return; } if (+v !== r.price) patch = { unitPrice: +v }; }
                else if (ed.f === 'disc') { if (+v < 0) { oms.toast('ส่วนลดต้องไม่ติดลบ'); return; } if (+v !== r.disc) patch = { lineDiscount: +v || 0 }; }
                else if (ed.f === 'uom') { if (v && v !== r.uomId) patch = { uomId: v }; }
                else if (ed.f.indexOf('lot:') === 0) {
                    var lk = ed.f.slice(4), lv = (v == null ? '' : String(v)).trim();
                    if (lv !== this.lotOf(r, lk)) { patch = { lot: {} }; patch.lot[lk] = lv; }
                    if (patch) delete this.cellErr[r.id + '|' + ed.f];
                }
                else if (ed.f === 'point') { if ((v || null) !== (r.point || null)) patch = v ? { deliveryPointId: v } : { clearDeliveryPoint: true }; }
                var label = ed.f.indexOf('lot:') === 0 ? 'แก้ Lot' : { qty: 'แก้จำนวน', price: 'แก้ราคา', disc: 'แก้ส่วนลด', uom: 'เปลี่ยนหน่วย', point: 'เปลี่ยนจุดส่ง' }[ed.f];
                if (patch) this.doEdit([r.id], patch, label);
                if (keepFocus) return;
                var self = this; this.$nextTick(function () { var tr = self._root.querySelector('tr[data-id="' + r.id + '"]'); if (tr) tr.focus(); });
            },

            // ── submit ───────────────────────────────────────────────────────
            submit: function () {
                var self = this;
                if (this.saving) return;
                if (!this.draftId || !this.totals.lines) { this.err = { Lines: 'เพิ่มสินค้าอย่างน้อย 1 รายการ' }; this.$refs.esearch.focus(); return; }
                this.saving = true; this.err = {}; this.formError = ''; this.problems = []; this.lineErr = {}; this.cellErr = {};
                var body = {
                    orderDate: this.h.orderDate || null, shipBy: this.h.shipBy || null, referenceNo: this.h.referenceNo,
                    recipientName: this.h.recipientName, recipientPhone: this.h.recipientPhone, postalCode: this.h.postalCode,
                    subDistrictId: this.h.subDistrictId || null, addressLine: this.h.addressLine, deliveryMethod: this.h.deliveryMethod,
                    paymentMethod: this.h.paymentMethod, shippingFee: +this.h.shippingFee || 0, orderDiscount: +this.h.orderDiscount || 0, note: this.h.note,
                };
                this._savedHeader = null; this.saveHeader();
                this.post(D(this.draftId, 'Submit'), body).then(function (res) {
                    self.saving = false;
                    if (!res.ok) {
                        res.problems.forEach(function (p) {
                            if (p.lineId != null) {
                                self.lineErr[p.lineId] = (self.lineErr[p.lineId] ? self.lineErr[p.lineId] + ' · ' : '') + p.message;
                                if (p.field && p.field.indexOf('lot:') === 0) self.cellErr[p.lineId + '|' + p.field] = p.message;
                            }
                            else self.err[p.field] = p.message;
                        });
                        // Problems with no field on screen (line on another page, delivery point) are listed in the alert.
                        var shown = ['OrderedAt', 'ShipByDeadline', 'RecipientName', 'RecipientPhone', 'PostalCode', 'SubDistrictId', 'AddressLine', 'PaymentMethod', 'Lines'];
                        if (res.problems.some(function (p) { return p.lineId == null && p.field && p.field !== 'Lines'; })) self.fold = false;
                        self.problems = res.problems.filter(function (p) { return p.lineNo != null || shown.indexOf(p.field) < 0; }).slice(0, 8);
                        self.formError = (res.orders.length ? 'สร้างแล้ว ' + res.orders.map(function (o) { return o.number; }).join(', ') + ' · ' : '')
                            + 'ยังบันทึกไม่ได้ · แก้ ' + res.problems.length + ' จุดที่ทำเครื่องหมายไว้';
                        if (res.orders.length) self.reload();
                        self.$nextTick(function () { var bad = self._root.querySelector('[aria-invalid=true]'); if (bad) { bad.focus(); if (bad.classList.contains('lotv')) { bad.click(); setTimeout(function () { var ed = self._root.querySelector('[data-edit]'); if (ed) ed.focus(); }, 60); } } });
                        return;
                    }
                    self.draftId = null; self.setUrl();
                    var nums = res.orders.map(function (o) { return o.number; }).join(', ');
                    if (cfg.mode === 'panel') {
                        oms.closeOver();
                        oms.toast('สร้าง ' + res.orders.length + ' ออเดอร์แล้ว: ' + nums);
                        htmx.trigger(document.body, 'omsChanged');
                        oms.openPanel(res.orders[0].id);
                    } else {
                        window.location.href = u.index + '?open=' + res.orders[0].id;
                    }
                }, function (x) { self.saving = false; self.formError = x.message; if (x.closed) self.fail(x); });
            },
        };
    }
})();
