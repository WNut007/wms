// OMS client glue: theme + nav prefs, order list selection / panel, toast,
// resizable grid columns, and the omsSkuForm Alpine component.
// Loaded before Alpine (both deferred) so the store + component exist when
// Alpine starts.
(function () {
    'use strict';
    var save = function (k, v) { try { localStorage.setItem(k, v); } catch (e) { } };
    var load = function (k) { try { return localStorage.getItem(k); } catch (e) { return null; } };
    var csrf = function () { var m = document.querySelector('meta[name=csrf]'); return m ? m.content : ''; };


    // ── In-app modal dialog (replaces window.confirm / window.prompt) ─────────
    // oms.ask({ title, message, ok, cancel, danger, input: { label, placeholder, value, min, maxLength } })
    // resolves to false/null on cancel, true on OK, or the typed text when an input is asked for.
    var esc = function (t) { return String(t == null ? '' : t).replace(/[&<>"]/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]; }); };
    function ask(o) {
        o = o || {};
        return new Promise(function (done) {
            var back = document.activeElement, inp = o.input;
            var wrap = document.createElement('div');
            wrap.className = 'mdl';
            wrap.innerHTML =
                '<div class="mdl-box" role="alertdialog" aria-modal="true" aria-labelledby="mdlT" aria-describedby="mdlM">' +
                '<div class="mdl-h"><i class="ti ' + (o.danger ? 'ti-alert-triangle' : 'ti-help-circle') + '" aria-hidden="true"></i><b id="mdlT">' + esc(o.title || 'ยืนยัน') + '</b></div>' +
                '<div class="mdl-b"><p id="mdlM">' + esc(o.message || '') + '</p>' +
                (inp ? '<label class="fld"><span>' + esc(inp.label || '') + '</span><textarea class="f" rows="2" maxlength="' + (inp.maxLength || 500) + '" placeholder="' + esc(inp.placeholder || '') + '">' + esc(inp.value || '') + '</textarea><small class="mdl-err" hidden></small></label>' : '') +
                '</div><div class="mdl-f"><button type="button" class="bt" data-x>' + esc(o.cancel || 'ยกเลิก') + '</button>' +
                '<button type="button" class="bt ' + (o.danger ? 'pri dan-pri' : 'pri') + '" data-ok>' + esc(o.ok || 'ยืนยัน') + '</button></div></div>';
            document.body.appendChild(wrap);
            var ta = wrap.querySelector('textarea'), err = wrap.querySelector('.mdl-err'), okB = wrap.querySelector('[data-ok]');
            var finish = function (v) { document.removeEventListener('keydown', key, true); wrap.remove(); if (back && back.focus) back.focus(); done(v); };
            var ok = function () {
                if (!ta) return finish(true);
                var v = ta.value.trim();
                if (inp.min && v.length < inp.min) { err.textContent = 'อย่างน้อย ' + inp.min + ' ตัวอักษร'; err.hidden = false; ta.focus(); return; }
                finish(v);
            };
            var key = function (e) {
                if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); finish(ta ? null : false); }
                else if (e.key === 'Enter' && (!ta || !e.shiftKey)) { e.preventDefault(); e.stopPropagation(); ok(); }
                else if (e.key === 'Tab') {   // keep focus inside the dialog
                    var f = Array.prototype.slice.call(wrap.querySelectorAll('textarea,button'));
                    var i = f.indexOf(document.activeElement);
                    if (e.shiftKey && i <= 0) { e.preventDefault(); f[f.length - 1].focus(); }
                    else if (!e.shiftKey && i === f.length - 1) { e.preventDefault(); f[0].focus(); }
                }
            };
            document.addEventListener('keydown', key, true);
            wrap.addEventListener('mousedown', function (e) { if (e.target === wrap) finish(ta ? null : false); });
            wrap.querySelector('[data-x]').onclick = function () { finish(ta ? null : false); };
            okB.onclick = ok;
            (ta || okB).focus();
        });
    }

    // <form data-confirm="ข้อความ" data-confirm-ok="ลบ" data-confirm-danger> asks in the modal before it submits.
    document.addEventListener('submit', function (e) {
        var f = e.target;
        if (!f || !f.dataset || f.dataset.confirm == null || f._confirmed) return;
        e.preventDefault(); e.stopImmediatePropagation();
        var by = e.submitter;
        ask({ title: f.dataset.confirmTitle, message: f.dataset.confirm, ok: f.dataset.confirmOk, danger: f.hasAttribute('data-confirm-danger') })
            .then(function (yes) {
                if (!yes) return;
                f._confirmed = true;
                if (f.requestSubmit) f.requestSubmit(by && by.form === f ? by : undefined); else f.submit();
                setTimeout(function () { f._confirmed = false; }, 0);
            });
    }, true);

    // Table loading skeleton split per column (Nut007 2026-12-17): fills a <tr class="skr"> with one cell per
    // header column, bar width varies per row, numeric columns right-aligned, checkbox column a small square.
    window.omsSkelRow = function (tr) {
        var table = tr.closest('table'), ths = table ? table.querySelectorAll('thead tr:last-child th') : [];
        var n = ths.length || 1, row = [].indexOf.call(tr.parentNode.children, tr), html = '';
        for (var c = 0; c < n; c++) {
            var th = ths[c], cls = th ? th.className : '', w;
            if (th && (th.querySelector('input[type=checkbox]') || /\bck\b|\bsel\b/.test(cls))) w = '14px';
            else if (th && !th.textContent.trim()) w = '0';
            else w = (45 + ((row * 7 + c * 13) % 45)) + '%';
            var num = /\bnum\b|\bn\b/.test(cls);
            html += '<td' + (num ? ' class="num"' : '') + '>' + (w === '0' ? '' : '<span class="skel" style="width:' + w + (num ? ';margin-left:auto' : '') + '"></span>') + '</td>';
        }
        tr.innerHTML = html;
    };
    var oms = window.oms = {
        ask: ask,
        confirm: function (message, o) { o = o || {}; o.message = message; return ask(o); },
        setTheme: function (t) { document.documentElement.setAttribute('data-theme', t); save('wms.theme', t); },
        toggleNav: function () {
            var on = document.body.classList.toggle('nav-collapsed');
            save('wms.navCollapsed', on ? '1' : '0');
        },
        // o = { href, link }: optional link after the text (e.g. "ดูรอบนี้"); stays longer.
        toast: function (msg, o) {
            var el = document.getElementById('omsToast');
            if (!el || !msg) return;
            el.textContent = msg; el.hidden = false;
            if (o && o.href) {
                var a = document.createElement('a');
                a.href = o.href; a.textContent = o.link || 'เปิด'; a.className = 'toast-lnk';
                el.appendChild(document.createTextNode(' · ')); el.appendChild(a);
            }
            clearTimeout(el._t); el._t = setTimeout(function () { el.hidden = true; }, o && o.href ? 9000 : 4000);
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
            // source = the pane, so only the pane shows it is busy (not the whole page/grid).
            htmx.ajax('GET', host.dataset.panelUrl.replace('00000000-0000-0000-0000-000000000000', id), { source: host, target: host, swap: 'innerHTML' });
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
            var n = s.sel.length;
            var go = function (reason) {
                var form = document.getElementById('omsBulk');
                form.innerHTML = '';
                var add = function (k, v) { var i = document.createElement('input'); i.type = 'hidden'; i.name = k; i.value = v; form.appendChild(i); };
                add('op', op); add('reason', reason);
                s.sel.forEach(function (id) { add('ids', id); });
                form.addEventListener('htmx:afterRequest', function () { s.sel = []; }, { once: true });
                htmx.trigger(form, 'submit');
            };
            if (op === 'send') { go(''); return; }
            ask(op === 'cancel'
                ? { title: 'ยกเลิก ' + n + ' ออเดอร์', message: 'ออเดอร์ที่ยกเลิกแล้วจะไม่ถูกส่งเข้าคลัง', ok: 'ยกเลิกออเดอร์', cancel: 'ไม่ยกเลิก', danger: true,
                    input: { label: 'เหตุผล', placeholder: 'อย่างน้อย 3 ตัวอักษร', min: 3 } }
                : { title: 'พัก ' + n + ' ออเดอร์', message: 'ออเดอร์ที่พักไว้จะยังไม่ถูกส่งเข้าคลังจนกว่าจะปลดพัก', ok: 'พักออเดอร์',
                    input: { label: 'เหตุผล (ไม่บังคับ)' } })
                .then(function (reason) { if (reason != null && reason !== false) go(reason); });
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
            if (!t || t.id !== 'omsPanelHost') return;
            // A pane is already open (next/prev order, row click, action): keep it where it is and only
            // show a loading state; the new data swaps in without the slide-in animation.
            var cur = t.querySelector(':scope > .flt');
            t.dataset.keep = cur ? '1' : '';
            if (cur) { cur.classList.add('loading'); cur.setAttribute('aria-busy', 'true'); return; }
            if (e.detail.requestConfig.verb === 'get') {
                t.innerHTML = '<div class="flt"><div class="flt-head"><span class="sk" style="width:40%"></span></div>'
                    + '<div class="flt-body" aria-busy="true" aria-label="กำลังโหลด"><div class="sk" style="width:60%"></div><div class="sk"></div>'
                    + '<div class="sk" style="width:85%"></div><div class="sk" style="width:40%;margin-top:10px"></div><div class="sk"></div><div class="sk" style="width:70%"></div></div></div>';
            }
        });
        document.body.addEventListener('htmx:afterSwap', function (e) {
            if (e.detail.target && e.detail.target.id === 'omsPanelHost' && e.detail.target.dataset.keep === '1') {
                var f = e.detail.target.querySelector(':scope > .flt');
                if (f) f.classList.remove('slide');
            }
            if (e.detail.target && (e.detail.target.id === 'omsGrid' || e.detail.target.id === 'omsPanelHost')) setTimeout(oms.syncUrl); // after Alpine's x-init sets $store.oms.open
        });
        document.body.addEventListener('htmx:afterRequest', function (e) {
            var t = e.detail.target;
            if (t && t.id === 'omsPanelHost') {
                var f = t.querySelector(':scope > .flt.loading');
                if (f) { f.classList.remove('loading'); f.removeAttribute('aria-busy'); }
            }
        });
        document.body.addEventListener('htmx:responseError', function (e) {
            oms.toast(e.detail.xhr.status === 403 ? 'ไม่มีสิทธิ์ทำรายการนี้' : 'ทำรายการไม่สำเร็จ (' + e.detail.xhr.status + ') ลองใหม่อีกครั้ง');
        });
    });

    // The order form (omsOrderForm) lives in oms-orderform.js.
    var uid = 0;
    // ── SKU mapping editor (/Oms/Skus panel) ────────────────────────────
    // Single: one product + UOM + qty per unit sold. Bundle: components.
    function omsSkuForm(cfg) {
        var getJson = function (url) { return fetch(url, { headers: { Accept: 'application/json' } }).then(function (r) { return r.ok ? r.json() : []; }); };
        var uomsUrl = function (id) { return cfg.urls.uoms.replace('00000000-0000-0000-0000-000000000000', id); };
        var toRow = function (p) {
            return { uid: ++uid, id: p.id, code: p.code, name: p.name, nameEn: p.nameEn || null, uomId: p.uomId, qty: p.qty == null ? 1 : +p.qty, gift: !!p.gift,
                     uoms: [{ id: p.uomId, code: p.uomCode || p.uom || '', factor: 1 }] };
        };
        return {
            type: cfg.type,
            single: cfg.product ? toRow({ id: cfg.product.id, code: cfg.product.code, name: cfg.product.name, nameEn: cfg.product.nameEn, uomId: cfg.product.uomId, qty: cfg.qty }) : null,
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
                var row = toRow({ id: o.id, code: o.code, name: o.name, nameEn: o.nameEn, uomId: o.uomId, uom: o.uom, qty: 1 });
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
