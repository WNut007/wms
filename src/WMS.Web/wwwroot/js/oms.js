// OMS client glue: theme + nav prefs, order list selection / panel, toast,
// resizable grid columns, and the omsOrderForm / omsSkuForm Alpine components.
// Loaded before Alpine (both deferred) so the store + component exist when
// Alpine starts.
(function () {
    'use strict';
    var save = function (k, v) { try { localStorage.setItem(k, v); } catch (e) { } };
    var load = function (k) { try { return localStorage.getItem(k); } catch (e) { return null; } };
    var csrf = function () { var m = document.querySelector('meta[name=csrf]'); return m ? m.content : ''; };

    var oms = window.oms = {
        setTheme: function (t) { document.documentElement.setAttribute('data-theme', t); save('wms.theme', t); },
        toggleNav: function () {
            var on = document.body.classList.toggle('nav-collapsed');
            save('wms.navCollapsed', on ? '1' : '0');
        },
        toast: function (msg) {
            var el = document.getElementById('omsToast');
            if (!el || !msg) return;
            el.textContent = msg; el.hidden = false;
            clearTimeout(el._t); el._t = setTimeout(function () { el.hidden = true; }, 4000);
        },

        // ── List selection + panel ──────────────────────────────────────
        toggle: function (id, on) {
            var s = Alpine.store('oms'), i = s.sel.indexOf(id);
            if (on && i < 0) s.sel.push(id);
            if (!on && i >= 0) s.sel.splice(i, 1);
        },
        selectPage: function (on) {
            document.querySelectorAll('#omsGrid tbody tr[data-id]').forEach(function (tr) { oms.toggle(tr.dataset.id, on); });
        },
        openPanel: function (id) {
            var host = document.getElementById('omsPanelHost');
            if (!host) return;
            htmx.ajax('GET', host.dataset.panelUrl.replace('00000000-0000-0000-0000-000000000000', id), { target: host, swap: 'innerHTML' });
        },
        closePanel: function () {
            var host = document.getElementById('omsPanelHost');
            if (host) host.innerHTML = '';
            Alpine.store('oms').open = null;
            oms.syncUrl();
        },
        step: function (id, dir) {
            var rows = Array.prototype.slice.call(document.querySelectorAll('#omsGrid tbody tr[data-id]'));
            var i = rows.findIndex(function (r) { return r.dataset.id === id; });
            var next = rows[i + dir];
            if (next) { oms.openPanel(next.dataset.id); next.scrollIntoView({ block: 'nearest' }); }
        },
        bulk: function (op) {
            var s = Alpine.store('oms');
            if (!s.sel.length) return;
            var reason = op === 'send' ? '' : window.prompt(op === 'cancel'
                ? 'เหตุผลที่ยกเลิก ' + s.sel.length + ' ออเดอร์ (อย่างน้อย 3 ตัวอักษร)'
                : 'เหตุผลที่พัก ' + s.sel.length + ' ออเดอร์ (ไม่บังคับ)', '');
            if (reason === null) return;
            if (op === 'cancel' && reason.trim().length < 3) { oms.toast('ระบุเหตุผลอย่างน้อย 3 ตัวอักษร'); return; }
            var form = document.getElementById('omsBulk');
            form.innerHTML = '';
            var add = function (n, v) { var i = document.createElement('input'); i.type = 'hidden'; i.name = n; i.value = v; form.appendChild(i); };
            add('op', op); add('reason', reason);
            s.sel.forEach(function (id) { add('ids', id); });
            form.addEventListener('htmx:afterRequest', function () { s.sel = []; }, { once: true });
            htmx.trigger(form, 'submit');
        },
        closeOver: function () { var o = document.getElementById('omsOver'); if (o) o.innerHTML = ''; },
        syncUrl: function () {
            var g = document.getElementById('omsGrid');
            if (!g || !g.dataset.url) return;
            var url = g.dataset.url, open = Alpine.store('oms').open;
            if (open) url += (url.indexOf('?') < 0 ? '?' : '&') + 'open=' + open;
            history.replaceState(null, '', url);
        },

        // Column resize: drag within 7px of a header's right edge.
        colResize: function () {
            var drag = null;
            var hit = function (e) {
                var th = e.target && e.target.closest && e.target.closest('.g thead th');
                if (!th || th.closest('.gs') || (th.classList.contains('fz') && !th.classList.contains('fzl'))) return null;
                return th.getBoundingClientRect().right - e.clientX <= 7 ? th : null;
            };
            document.addEventListener('mousemove', function (e) {
                if (drag) {
                    var w = Math.max(48, drag.w + e.clientX - drag.x);
                    drag.th.style.width = w + 'px';
                    drag.table.style.width = drag.tw + (w - drag.w) + 'px';
                    e.preventDefault(); return;
                }
                document.documentElement.style.cursor = hit(e) ? 'col-resize' : '';
            });
            document.addEventListener('mousedown', function (e) {
                var th = hit(e); if (!th) return;
                var table = th.closest('table');
                table.querySelectorAll('thead th').forEach(function (x) { x.style.width = x.getBoundingClientRect().width + 'px'; });
                var tw = table.getBoundingClientRect().width;
                table.style.width = tw + 'px'; table.style.minWidth = '100%';
                drag = { th: th, table: table, x: e.clientX, w: th.getBoundingClientRect().width, tw: tw };
                e.preventDefault(); e.stopPropagation();
            }, true);
            document.addEventListener('mouseup', function () { drag = null; });
        },
    };

    if (load('wms.navCollapsed') === '1') document.addEventListener('DOMContentLoaded', function () { document.body.classList.add('nav-collapsed'); });

    document.addEventListener('alpine:init', function () {
        Alpine.store('oms', { sel: [], open: null });
        Alpine.data('omsOrderForm', omsOrderForm);
        Alpine.data('omsSkuForm', omsSkuForm);
    });

    document.addEventListener('DOMContentLoaded', function () {
        oms.colResize();
        document.addEventListener('keydown', function (e) {
            if (e.key === '/' && !/INPUT|TEXTAREA|SELECT/.test(document.activeElement.tagName)) {
                var s = document.getElementById('omsTopSearch'); if (s) { e.preventDefault(); s.focus(); }
            }
        });
        document.body.addEventListener('omsToast', function (e) { oms.toast(e.detail.value); });
        document.body.addEventListener('htmx:beforeRequest', function (e) {
            var t = e.detail.target;
            if (t && t.id === 'omsPanelHost' && e.detail.requestConfig.verb === 'get') {
                t.innerHTML = '<div class="flt"><div class="flt-head"><span class="sk" style="width:40%"></span></div>'
                    + '<div class="flt-body" aria-busy="true" aria-label="กำลังโหลด"><div class="sk" style="width:60%"></div><div class="sk"></div>'
                    + '<div class="sk" style="width:85%"></div><div class="sk" style="width:40%;margin-top:10px"></div><div class="sk"></div><div class="sk" style="width:70%"></div></div></div>';
            }
        });
        document.body.addEventListener('htmx:afterSwap', function (e) {
            if (e.detail.target && (e.detail.target.id === 'omsGrid' || e.detail.target.id === 'omsPanelHost')) oms.syncUrl();
        });
        document.body.addEventListener('htmx:responseError', function (e) {
            oms.toast(e.detail.xhr.status === 403 ? 'ไม่มีสิทธิ์ทำรายการนี้' : 'ทำรายการไม่สำเร็จ (' + e.detail.xhr.status + ') ลองใหม่อีกครั้ง');
        });
    });

    // ── Order form ──────────────────────────────────────────────────────
    var uid = 0;
    function omsOrderForm(cfg) {
        return {
            cfg: cfg,
            h: { orderDate: cfg.today, shipBy: '', referenceNo: '', recipientName: '', recipientPhone: '', postalCode: '', subDistrictId: '',
                 addressLine: '', deliveryMethod: 'Carrier', paymentMethod: 'Prepaid', shippingFee: 0, orderDiscount: 0, note: '' },
            subs: [], district: '', province: '', zipBusy: false, zipLooked: '',
            lines: [], q: '', hits: [], hi: 0, busy: false, searched: false, seq: 0,
            err: {}, formError: '', saving: false, dragFrom: null, dragOver: null,

            init: function () {
                var self = this;
                window.addEventListener('beforeunload', function (e) { if (self.dirty()) { e.preventDefault(); e.returnValue = ''; } });
            },
            dirty: function () { return !this.saved && (this.lines.length > 0 || this.h.recipientName); },
            fmt: function (n) { return (Number(n) || 0).toLocaleString('th-TH', { minimumFractionDigits: 2, maximumFractionDigits: 2 }); },
            json: function (url) { return fetch(url, { headers: { Accept: 'application/json' } }).then(function (r) { return r.ok ? r.json() : []; }); },

            // Address: postal code first, then pick a sub-district.
            zipHelp: function () {
                if (this.zipBusy) return 'กำลังค้นหา…';
                if (this.h.postalCode.length === 5 && this.zipLooked === this.h.postalCode && !this.subs.length) return 'ไม่พบรหัสไปรษณีย์นี้';
                return this.subs.length ? 'พบ ' + this.subs.length + ' ตำบล' : '5 หลัก';
            },
            postalChanged: function () {
                var self = this, code = (this.h.postalCode || '').replace(/\D/g, '').slice(0, 5);
                this.h.postalCode = code;
                if (code.length !== 5) { this.subs = []; this.h.subDistrictId = ''; this.district = this.province = ''; return; }
                if (code === this.zipLooked) return;
                this.zipBusy = true;
                this.json(cfg.urls.postal.replace('__', code)).then(function (list) {
                    self.zipBusy = false; self.zipLooked = code; self.subs = list;
                    self.h.subDistrictId = list.length === 1 ? list[0].id : '';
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

            // Product search: server-side, Owner's products only.
            search: function () {
                var self = this, q = this.q.trim(), my = ++this.seq;
                if (!q) { this.hits = []; this.searched = false; return; }
                this.busy = true;
                this.json(cfg.urls.products + '?q=' + encodeURIComponent(q)).then(function (list) {
                    if (my !== self.seq) return;
                    self.busy = false; self.hits = list; self.hi = 0; self.searched = true;
                });
            },
            move: function (d) { if (this.hits.length) this.hi = (this.hi + d + this.hits.length) % this.hits.length; },
            pick: function (i) {
                var o = this.hits[i == null ? this.hi : i];
                if (!o) return;
                // A pack / bundle SKU has no product or UOM of its own: it is sent by code
                // and resolved through its SKU mapping on the server.
                var line = { uid: ++uid, productId: o.isSku ? null : o.id, code: o.code, name: o.name, isSku: !!o.isSku,
                             uomId: o.uomId || '', uoms: [{ id: o.uomId || '', code: o.uom, factor: 1, price: o.price }],
                             qty: 1, price: o.price == null ? 0 : o.price, discount: 0, err: {} };
                this.lines.push(line);
                this.q = ''; this.hits = []; this.searched = false;
                if (!line.isSku) this.loadUoms(line);
                var self = this;
                this.$nextTick(function () {
                    var rows = self.$root.querySelectorAll('.gs tbody tr:not(.pin)');
                    var qty = rows[rows.length - 1] && rows[rows.length - 1].querySelector('input[type=number]');
                    if (qty) { qty.focus(); qty.select(); }
                });
            },
            loadUoms: function (line) {
                this.json(cfg.urls.uoms.replace('00000000-0000-0000-0000-000000000000', line.productId)).then(function (list) {
                    if (list.length) line.uoms = list;
                });
            },
            uomChanged: function (l) {
                var u = l.uoms.find(function (x) { return x.id === l.uomId; });
                if (u && u.price != null) l.price = u.price;
            },
            lineTotal: function (l) { return Math.max(0, Math.round(((+l.qty || 0) * (+l.price || 0) - (+l.discount || 0)) * 100) / 100); },
            subtotal: function () { var self = this; return this.lines.reduce(function (s, l) { return s + self.lineTotal(l); }, 0); },
            sumQty: function () { return this.lines.reduce(function (s, l) { return s + (+l.qty || 0); }, 0).toLocaleString('th-TH'); },
            grand: function () { return Math.max(0, this.subtotal() + (+this.h.shippingFee || 0) - (+this.h.orderDiscount || 0)); },
            dup: function (i) { var c = JSON.parse(JSON.stringify(this.lines[i])); c.uid = ++uid; c.err = {}; this.lines.splice(i + 1, 0, c); },
            remove: function (i) { this.lines.splice(i, 1); },
            moveLine: function (i, d) {
                var j = i + d; if (j < 0 || j >= this.lines.length) return;
                var l = this.lines.splice(i, 1)[0]; this.lines.splice(j, 0, l);
            },
            drop: function (i) {
                if (this.dragFrom != null && this.dragFrom !== i) { var l = this.lines.splice(this.dragFrom, 1)[0]; this.lines.splice(i, 0, l); }
                this.dragFrom = this.dragOver = null;
            },

            cancel: function () {
                if (this.dirty() && !window.confirm('ทิ้งออเดอร์ที่คีย์ไว้?')) return;
                this.saved = true;
                if (cfg.mode === 'panel') oms.closeOver(); else window.location.href = cfg.urls.index;
            },
            submit: function () {
                var self = this;
                if (this.saving) return;
                this.saving = true; this.err = {}; this.formError = '';
                this.lines.forEach(function (l) { l.err = {}; });
                var body = {
                    orderDate: this.h.orderDate || null, shipBy: this.h.shipBy || null, referenceNo: this.h.referenceNo,
                    recipientName: this.h.recipientName, recipientPhone: this.h.recipientPhone, postalCode: this.h.postalCode,
                    subDistrictId: this.h.subDistrictId || null, addressLine: this.h.addressLine, deliveryMethod: this.h.deliveryMethod,
                    paymentMethod: this.h.paymentMethod, shippingFee: +this.h.shippingFee || 0, orderDiscount: +this.h.orderDiscount || 0, note: this.h.note,
                    lines: this.lines.map(function (l) {
                        return { productId: l.productId, productCode: l.code, uomId: l.uomId || null, quantity: +l.qty || 0,
                                 unitPrice: l.price === '' || l.price == null ? null : +l.price, lineDiscount: +l.discount || 0 };
                    }),
                };
                fetch(cfg.urls.create, { method: 'POST', headers: { 'Content-Type': 'application/json', Accept: 'application/json', RequestVerificationToken: csrf() }, body: JSON.stringify(body) })
                    .then(function (r) { if (!r.ok) throw new Error(r.status); return r.json(); })
                    .then(function (res) {
                        self.saving = false;
                        if (!res.ok) {
                            res.problems.filter(function (p) { return !p.warning; }).forEach(function (p) {
                                if (p.line != null && self.lines[p.line]) self.lines[p.line].err[p.field] = p.message;
                                else self.err[p.field] = p.message;
                            });
                            self.formError = 'ยังบันทึกไม่ได้ · แก้ ' + res.problems.filter(function (p) { return !p.warning; }).length + ' จุดที่ทำเครื่องหมายไว้';
                            var bad = self.$root.querySelector('[aria-invalid=true]'); if (bad) bad.focus();
                            return;
                        }
                        self.saved = true;
                        if (cfg.mode === 'panel') {
                            oms.closeOver();
                            oms.toast('สร้างออเดอร์ ' + res.number + ' แล้ว');
                            htmx.trigger(document.body, 'omsChanged');
                            oms.openPanel(res.id);
                        } else {
                            window.location.href = cfg.urls.index + '?open=' + res.id;
                        }
                    })
                    .catch(function (e) { self.saving = false; self.formError = 'บันทึกไม่สำเร็จ (' + e.message + ') ลองใหม่อีกครั้ง'; });
            },
        };
    }
    // ── SKU mapping editor (/Oms/Skus panel) ────────────────────────────
    // Single: one product + UOM + qty per unit sold. Bundle: components.
    function omsSkuForm(cfg) {
        var getJson = function (url) { return fetch(url, { headers: { Accept: 'application/json' } }).then(function (r) { return r.ok ? r.json() : []; }); };
        var uomsUrl = function (id) { return cfg.urls.uoms.replace('00000000-0000-0000-0000-000000000000', id); };
        var toRow = function (p) {
            return { uid: ++uid, id: p.id, code: p.code, name: p.name, uomId: p.uomId, qty: p.qty == null ? 1 : +p.qty, gift: !!p.gift,
                     uoms: [{ id: p.uomId, code: p.uomCode || p.uom || '', factor: 1 }] };
        };
        return {
            type: cfg.type,
            single: cfg.product ? toRow({ id: cfg.product.id, code: cfg.product.code, name: cfg.product.name, uomId: cfg.product.uomId, qty: cfg.qty }) : null,
            comps: (cfg.comps || []).map(toRow),
            q: '', hits: [], hi: 0, busy: false, searched: false, seq: 0, error: '', saving: false,

            init: function () {
                if (this.single) this.loadUoms(this.single);
                this.comps.forEach(this.loadUoms, this);
            },
            loadUoms: function (row) {
                var keep = row.uomId;
                getJson(uomsUrl(row.id)).then(function (list) {
                    if (!list.length) return;
                    row.uoms = list;
                    row.uomId = list.some(function (u) { return u.id === keep; }) ? keep : list[0].id;
                });
            },
            search: function () {
                var self = this, q = this.q.trim(), my = ++this.seq;
                if (!q) { this.hits = []; this.searched = false; return; }
                this.busy = true;
                getJson(cfg.urls.products + '?q=' + encodeURIComponent(q)).then(function (list) {
                    if (my !== self.seq) return;
                    self.busy = false; self.hi = 0; self.searched = true;
                    self.hits = list.filter(function (o) { return !o.isSku; });   // only warehouse products
                });
            },
            move: function (d) { if (this.hits.length) this.hi = (this.hi + d + this.hits.length) % this.hits.length; },
            pick: function (i) {
                var o = this.hits[i == null ? this.hi : i];
                if (!o) return;
                var row = toRow({ id: o.id, code: o.code, name: o.name, uomId: o.uomId, uom: o.uom, qty: 1 });
                if (this.type === 'Single') {
                    if (this.single) row.qty = this.single.qty;
                    this.single = row;
                } else {
                    var same = this.comps.find(function (c) { return c.id === o.id && c.uomId === o.uomId; });
                    if (same) same.qty = (+same.qty || 0) + 1; else this.comps.push(row);
                }
                this.loadUoms(row);
                this.q = ''; this.hits = []; this.searched = false;
            },
            save: function () {
                var self = this;
                if (this.saving) return;
                this.error = '';
                var body = { version: cfg.version, mappingType: this.type, components: [] };
                if (this.type === 'Single') {
                    if (!this.single) { this.error = 'เลือกสินค้าในคลัง'; return; }
                    body.productId = this.single.id; body.uomId = this.single.uomId; body.quantityPerUnit = +this.single.qty || 0;
                } else {
                    body.components = this.comps.map(function (c) { return { productId: c.id, uomId: c.uomId, quantity: +c.qty || 0, isGift: !!c.gift }; });
                }
                this.saving = true;
                fetch(cfg.urls.save, { method: 'POST', headers: { 'Content-Type': 'application/json', Accept: 'application/json', RequestVerificationToken: csrf() }, body: JSON.stringify(body) })
                    .then(function (r) { if (!r.ok) throw new Error(r.status); return r.json(); })
                    .then(function (res) {
                        self.saving = false;
                        if (!res.ok) { self.error = res.message; return; }
                        oms.toast(res.message);
                        htmx.trigger(document.body, 'omsChanged');
                        oms.openPanel(cfg.id);
                    })
                    .catch(function (e) { self.saving = false; self.error = 'บันทึกไม่สำเร็จ (' + e.message + ') ลองใหม่อีกครั้ง'; });
            },
        };
    }
})();
