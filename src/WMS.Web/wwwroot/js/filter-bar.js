/*
 * Shared filter-row behaviour for every OMS + WMS list page (.filters / .flts).
 * Nut007 rule: a filter row never wraps to a second line at any width.
 *
 * 1. Date range = ONE compact control (.drp) instead of two date inputs:
 *      <div class="drp" data-label="สั่งเมื่อ" data-from="from" data-to="to" [data-presets="0,7,30,m,pm,all"]>
 *        <input type="hidden" name="from" value="yyyy-mm-dd"> <input type="hidden" name="to" value="yyyy-mm-dd">
 *      </div>
 *    The button + popover (presets, custom from/to) is built here. On apply the hidden inputs get the
 *    new values and fire input + change (htmx forms and Alpine x-model both pick that up).
 *    Pages that only want a preset (days) can bind x-model on a hidden input named by data-days.
 *
 * 2. Fit: when the row is too narrow, in this order:
 *      a. the result-count hint (.hint) hides,
 *      b. action buttons with text (.bt:not(.pri), .rb) go icon-only (text in tooltip),
 *      c. filters move (rightmost first, never [data-keep]) into a "ตัวกรอง +N" popover in the row.
 *    The search box shrinks to its min-width before any of this (plain flex). Add / primary buttons never hide.
 *    Moved nodes stay inside the same form / Alpine scope, so bindings and htmx submit keep working.
 */
(function () {
    'use strict';
    var TH_M = ['ม.ค.', 'ก.พ.', 'มี.ค.', 'เม.ย.', 'พ.ค.', 'มิ.ย.', 'ก.ค.', 'ส.ค.', 'ก.ย.', 'ต.ค.', 'พ.ย.', 'ธ.ค.'];
    var PRESET = {
        '0': 'วันนี้', '1': 'เมื่อวาน', '7': '7 วันล่าสุด', '14': '14 วันล่าสุด', '30': '30 วันล่าสุด', '90': '90 วันล่าสุด',
        'm': 'เดือนนี้', 'pm': 'เดือนก่อน', 'all': 'ทั้งหมด'
    };
    function iso(d) { return d.getFullYear() + '-' + String(d.getMonth() + 1).padStart(2, '0') + '-' + String(d.getDate()).padStart(2, '0'); }
    function parse(s) { if (!s) return null; var p = s.split('-'); return p.length === 3 ? new Date(+p[0], +p[1] - 1, +p[2]) : null; }
    function short(d) { return d.getDate() + ' ' + TH_M[d.getMonth()]; }
    function range(key) {
        var t = new Date(); t.setHours(0, 0, 0, 0);
        var d = function (n) { var x = new Date(t); x.setDate(x.getDate() - n); return x; };
        switch (key) {
            case '0': return [t, t];
            case '1': return [d(1), d(1)];
            case 'm': return [new Date(t.getFullYear(), t.getMonth(), 1), t];
            case 'pm': return [new Date(t.getFullYear(), t.getMonth() - 1, 1), new Date(t.getFullYear(), t.getMonth(), 0)];
            case 'all': return [null, null];
            default: return [d(+key - 1), t];
        }
    }
    function el(tag, cls, html) { var e = document.createElement(tag); if (cls) e.className = cls; if (html != null) e.innerHTML = html; return e; }
    function fire(inp) {
        inp.dispatchEvent(new Event('input', { bubbles: true }));
        inp.dispatchEvent(new Event('change', { bubbles: true }));
    }
    function closeAll(except) {
        document.querySelectorAll('.drp.open, .fmore.open').forEach(function (x) { if (x !== except && !x.contains(except)) x.classList.remove('open'); });
    }

    /* ---------- date range ---------- */
    function initDrp(box) {
        if (box._drp) return; box._drp = true;
        var fIn = box.querySelector('input[name="' + (box.dataset.from || 'from') + '"]');
        var tIn = box.querySelector('input[name="' + (box.dataset.to || 'to') + '"]');
        var dIn = box.dataset.days ? box.querySelector('[data-role="days"]') : null;   // preset-only pages (days)
        var keys = (box.dataset.presets || (dIn ? '0,7,14,30,90' : '0,1,7,30,m,pm,all')).split(',');
        var label = box.dataset.label || 'วันที่';
        var btn = el('button', 'f drp-b', '<i class="ti ti-calendar" aria-hidden="true"></i><span class="drp-l"></span><b class="drp-v"></b>');
        btn.type = 'button'; btn.setAttribute('aria-haspopup', 'dialog');
        var pop = el('div', 'drp-p'); pop.setAttribute('role', 'dialog'); pop.setAttribute('aria-label', label);
        var list = el('div', 'drp-ps');
        keys.forEach(function (k) {
            var b = el('button', 'drp-o', PRESET[k] || k); b.type = 'button'; b.dataset.k = k;
            b.addEventListener('click', function () { apply(k); });
            list.appendChild(b);
        });
        pop.appendChild(list);
        var cf, ct;
        if (!dIn) {
            var cu = el('div', 'drp-c', '<div class="drp-h">กำหนดเอง</div>');
            var row = el('div', 'drp-r');
            cf = el('input', 'f mono'); cf.type = 'date'; cf.setAttribute('aria-label', label + ' ตั้งแต่');
            ct = el('input', 'f mono'); ct.type = 'date'; ct.setAttribute('aria-label', label + ' ถึง');
            row.appendChild(cf); row.appendChild(el('span', 'drp-to', 'ถึง')); row.appendChild(ct);
            cu.appendChild(row);
            var act = el('div', 'drp-a');
            var clr = el('button', 'bt', 'ล้าง'); clr.type = 'button';
            var ok = el('button', 'bt pri', 'ใช้ช่วงนี้'); ok.type = 'button';
            clr.addEventListener('click', function () { apply('all'); });
            ok.addEventListener('click', function () { set(cf.value, ct.value); });
            cf.addEventListener('change', function () { if (ct.value && cf.value > ct.value) ct.value = cf.value; ct.min = cf.value; });
            // the popover's own date boxes must not reach the form (htmx/Alpine would search on every keystroke)
            [cf, ct].forEach(function (i) { ['input', 'change', 'keyup'].forEach(function (n) { i.addEventListener(n, function (e) { e.stopPropagation(); }); }); });
            act.appendChild(clr); act.appendChild(ok); cu.appendChild(act);
            pop.appendChild(cu);
        }
        box.appendChild(btn); box.appendChild(pop);

        function show() {
            btn.querySelector('.drp-l').textContent = label + ':';
            var v, on = false;
            if (dIn) { v = PRESET[dIn.value] || (dIn.value ? dIn.value + ' วัน' : PRESET[keys[0]]); on = true; }
            else {
                var a = parse(fIn.value), b = parse(tIn.value);
                var k = matchKey(fIn.value, tIn.value);
                if (k) v = PRESET[k];
                else if (a && b) v = (a.getFullYear() === b.getFullYear() ? short(a) : short(a) + ' ' + (a.getFullYear() + 543) % 100) + ' – ' + short(b);
                else if (a) v = 'ตั้งแต่ ' + short(a);
                else if (b) v = 'ถึง ' + short(b);
                on = !!(a || b);
            }
            btn.querySelector('.drp-v').textContent = v;
            btn.classList.toggle('on', on && !dIn);
            btn.title = label + ': ' + v;
            list.querySelectorAll('.drp-o').forEach(function (o) {
                o.classList.toggle('sel', dIn ? o.dataset.k === dIn.value : o.dataset.k === (matchKey(fIn.value, tIn.value) || (!fIn.value && !tIn.value ? 'all' : '')));
            });
        }
        function matchKey(f, t) {
            if (!f && !t) return 'all';
            for (var i = 0; i < keys.length; i++) {
                var r = range(keys[i]);
                if (r[0] && iso(r[0]) === f && iso(r[1]) === t) return keys[i];
            }
            return null;
        }
        function set(f, t) {
            if (f && t && f > t) { var x = f; f = t; t = x; }
            var ch = fIn.value !== (f || '') || tIn.value !== (t || '');
            fIn.value = f || ''; tIn.value = t || '';
            box.classList.remove('open'); show();
            if (ch) { fire(fIn); fire(tIn); }
            btn.focus();
        }
        function apply(k) {
            if (dIn) { box.classList.remove('open'); if (dIn.value !== k) { dIn.value = k; fire(dIn); } show(); btn.focus(); return; }
            var r = range(k); set(r[0] ? iso(r[0]) : '', r[1] ? iso(r[1]) : '');
        }
        btn.addEventListener('click', function () {
            var o = !box.classList.contains('open'); closeAll(box); box.classList.toggle('open', o);
            if (o) {
                if (cf) { cf.value = fIn.value; ct.value = tIn.value; ct.min = cf.value; }
                placePop(box, pop);
                var s = list.querySelector('.sel') || list.firstChild; if (s) s.focus();
            }
        });
        pop.addEventListener('keydown', function (e) {
            if (e.key === 'Escape') { e.stopPropagation(); box.classList.remove('open'); btn.focus(); }
            if ((e.key === 'ArrowDown' || e.key === 'ArrowUp') && e.target.classList.contains('drp-o')) {
                e.preventDefault(); var n = e.key === 'ArrowDown' ? e.target.nextElementSibling : e.target.previousElementSibling; if (n) n.focus();
            }
            if (e.key === 'Enter' && (e.target === cf || e.target === ct)) { e.preventDefault(); set(cf.value, ct.value); }
        });
        // external value change (e.g. "ล้างตัวกรอง" resets inputs, Alpine model change) -> refresh label
        [fIn, tIn, dIn].forEach(function (i) { if (i) i.addEventListener('drp:sync', show); });
        box._drpShow = show;
        show();
    }
    function placePop(anchor, pop) {
        pop.style.left = ''; pop.style.right = '';
        var r = anchor.getBoundingClientRect();
        var w = pop.offsetWidth || 300;
        if (r.left + w > window.innerWidth - 8) { pop.style.left = 'auto'; pop.style.right = '0'; }
    }

    /* ---------- fit: one row, never wrap ---------- */
    function isFilter(k) {
        if (k.matches('[data-keep], .q, input[type=search], .sp, .hint, .sel, .div, .fmore, [role=tablist], .seg')) return false;
        if (k.matches('.bt, .rb, a.bt, button')) return false;
        return k.matches('select.f, .drp, label, .f, [data-filter]');
    }
    function overflowing(row) {
        var lim = row.getBoundingClientRect().right - parseFloat(getComputedStyle(row).paddingRight) + 0.5;
        for (var i = 0; i < row.children.length; i++) {
            var k = row.children[i];
            if (k.offsetParent === null || k.classList.contains('fmore-hold')) continue;
            if (k.getBoundingClientRect().right > lim) return true;
        }
        return false;
    }
    function initRow(row) {
        if (row._fit) { fit(row); return; } row._fit = true;
        row.classList.add('fb');
        var more = el('div', 'fmore', '<button type="button" class="f fmore-b" aria-haspopup="dialog"><i class="ti ti-adjustments-horizontal" aria-hidden="true"></i><span>ตัวกรอง</span><b class="fmore-n"></b></button><div class="fmore-p" role="dialog" aria-label="ตัวกรองเพิ่มเติม"></div>');
        var mb = more.firstChild, mp = more.lastChild;
        mb.addEventListener('click', function () {
            var o = !more.classList.contains('open'); closeAll(more); more.classList.toggle('open', o);
            if (o) { placePop(more, mp); var f = mp.querySelector('select, input, button'); if (f) f.focus(); }
        });
        mp.addEventListener('keydown', function (e) { if (e.key === 'Escape') { e.stopPropagation(); more.classList.remove('open'); mb.focus(); } });
        row._more = more; row._moved = [];
        var t; var ro = new ResizeObserver(function () { cancelAnimationFrame(t); t = requestAnimationFrame(function () { fit(row); }); });
        ro.observe(row); row.querySelectorAll('.hint').forEach(function (h) { ro.observe(h); });   // hint text changes after data loads
        row.addEventListener('change', function () { countActive(row); });
        fit(row);
    }
    function restore(row) {
        row._moved.forEach(function (m) { m.ph.parentNode.insertBefore(m.node, m.ph); m.ph.remove(); });
        row._moved = [];
        if (row._more.parentNode) row._more.remove();
        row.classList.remove('fb-nohint', 'fb-ico');
    }
    function fit(row) {
        if (row.offsetParent === null) return;
        var wasOpen = row._more.classList.contains('open');
        restore(row);
        if (!overflowing(row)) return;
        row.classList.add('fb-nohint'); if (!overflowing(row)) return;
        row.classList.add('fb-ico'); if (!overflowing(row)) return;
        var filters = Array.prototype.filter.call(row.children, isFilter);
        if (!filters.length) return;
        // "ตัวกรอง" button sits where the last filter was
        var last = filters[filters.length - 1];
        last.parentNode.insertBefore(row._more, last.nextSibling);
        var mp = row._more.lastChild;
        for (var i = filters.length - 1; i >= 0 && overflowing(row); i--) {
            var n = filters[i];
            var ph = document.createComment('fmore'); n.parentNode.insertBefore(ph, n);
            mp.insertBefore(n, mp.firstChild);
            row._moved.push({ node: n, ph: ph });
        }
        if (!row._moved.length) row._more.remove();
        // relax: give the buttons their text back if it fits now
        row.classList.remove('fb-ico'); if (overflowing(row)) row.classList.add('fb-ico');
        // relax: put back filters while they still fit (last moved = leftmost)
        while (row._moved.length) {
            var m = row._moved.pop(); m.ph.parentNode.insertBefore(m.node, m.ph); m.ph.remove();
            if (!row._moved.length) row._more.remove();
            if (overflowing(row)) {
                var ph2 = document.createComment('fmore'); m.node.parentNode.insertBefore(ph2, m.node);
                if (!row._moved.length) ph2.parentNode.insertBefore(row._more, m.node);
                mp.insertBefore(m.node, mp.firstChild); row._moved.push({ node: m.node, ph: ph2 });
                break;
            }
        }
        row._more.classList.toggle('open', wasOpen && row._moved.length > 0);
        countActive(row);
    }
    function active(n) {
        if (n.matches('.drp')) { var b = n.querySelector('.drp-b'); return b && b.classList.contains('on'); }
        if (n.matches('select')) return n.selectedIndex > 0;
        var c = n.querySelector && n.querySelector('input[type=checkbox]'); if (c) return c.checked;
        var s = n.matches('select, input') ? n : n.querySelector('select, input:not([type=hidden])');
        if (!s) return false; return s.tagName === 'SELECT' ? s.selectedIndex > 0 : !!s.value;
    }
    function countActive(row) {
        if (!row._moved || !row._moved.length) return;
        var a = row._moved.filter(function (m) { return active(m.node); }).length;
        var nb = row._more.querySelector('.fmore-n');
        nb.textContent = '+' + row._moved.length;
        row._more.querySelector('.fmore-b').classList.toggle('on', a > 0);
        row._more.querySelector('.fmore-b').title = row._moved.length + ' ตัวกรองซ่อนอยู่' + (a ? ' · ใช้อยู่ ' + a : '');
    }

    /* ---------- wire up ---------- */
    function scan(root) {
        (root || document).querySelectorAll('.drp').forEach(initDrp);
        (root || document).querySelectorAll('.filters, .flts').forEach(function (r) {
            if (r.closest('[data-nofit]')) return;
            // icon-only mode needs the button text in a tooltip
            r.querySelectorAll('.bt, .rb').forEach(function (b) { if (!b.title && b.textContent.trim()) b.title = b.textContent.trim().replace(/\s+/g, ' '); });
            initRow(r);
        });
    }
    document.addEventListener('click', function (e) {
        if (!e.target.closest('.drp, .fmore')) closeAll(null);
    });
    window.omsFilterBar = { scan: scan, refresh: function (box) { if (box && box._drpShow) box._drpShow(); } };
    function boot() { scan(document); }
    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', boot); else boot();
    // htmx swaps re-render server-side filter rows (OMS lists)
    document.addEventListener('htmx:afterSettle', function (e) { scan(e.target); });
    // Alpine fills x-model values (days presets) and x-show text after this script booted: redraw labels + refit
    document.addEventListener('alpine:initialized', function () {
        document.querySelectorAll('.drp').forEach(function (b) { if (b._drpShow) b._drpShow(); });
        scan();
    });
})();
