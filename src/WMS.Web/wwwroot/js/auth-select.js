// Login v2 select page (2026-12-13): search + highlight, group chips with live counts,
// company dropdown, ↑↓/Enter, "/" to search, barcode scan (exact code + Enter), TH/EN.
(function () {
    'use strict';
    var page = document.getElementById('sl-page');
    if (!page) return;
    var $ = function (s, r) { return (r || page).querySelector(s); };
    var $$ = function (s, r) { return Array.prototype.slice.call((r || page).querySelectorAll(s)); };
    var oms = page.getAttribute('data-mode') === 'oms';

    // ── i18n (shares sl.lang with the login page) ───────────────────────
    var EN = {
        wmsName: 'Warehouse Management System', omsName: 'Order Management System',
        step: 'Signed in · last step', titleWms: 'Choose company and warehouse', titleOms: 'Choose company and owner',
        notYou: 'Not you?', recent: 'Recently used · one click to enter', secWs: 'Workspace (company)',
        tapChange: 'tap to change', wsSearch: 'Search companies', wsSingle: 'Only one company, selected', wsBadge: 'From your badge',
        secWh: 'Warehouse', secOw: 'Owner / brand', qWh: 'Search warehouse code, name or city', qOw: 'Search code, brand or shop',
        all: 'All', pending: 'Has pending orders', noPending: 'Nothing pending', hMove: 'move', hEnter: 'enter warehouse', hPick: 'select',
        hScan: 'Warehouse barcodes can be scanned', hOne: 'Skipped automatically when there is only one owner',
        status: 'All systems operational', noMatch: 'Nothing matches', unitWh: 'warehouses', unitOw: 'owners'
    };
    var thDefaults = {};
    $$('[data-i18n]').forEach(function (el) { thDefaults[el.getAttribute('data-i18n')] = el.textContent; });
    $$('[data-i18n-ph]').forEach(function (el) { thDefaults[el.getAttribute('data-i18n-ph')] = el.getAttribute('placeholder'); });
    var TH = { noMatch: 'ไม่พบรายการที่ตรงกับ' };
    var lang = 'th';
    try { lang = localStorage.getItem('sl.lang') === 'en' ? 'en' : 'th'; } catch (e) { /* private mode */ }
    function tr(k) { return lang === 'en' ? (EN[k] || thDefaults[k] || k) : (TH[k] || thDefaults[k] || k); }
    function applyLang(l) {
        lang = l;
        try { localStorage.setItem('sl.lang', l); } catch (e) { /* ignore */ }
        document.documentElement.lang = l;
        $$('[data-lang]').forEach(function (b) { b.classList.toggle('on', b.getAttribute('data-lang') === l); });
        $$('[data-i18n]').forEach(function (el) { el.textContent = tr(el.getAttribute('data-i18n')); });
        $$('[data-i18n-ph]').forEach(function (el) { el.setAttribute('placeholder', tr(el.getAttribute('data-i18n-ph'))); });
        render();
    }
    $$('[data-lang]').forEach(function (b) { b.addEventListener('click', function () { applyLang(b.getAttribute('data-lang')); }); });

    // ── company dropdown ────────────────────────────────────────────────
    var wsBox = $('[data-ws]'), wsToggle = $('[data-ws-toggle]'), wsQ = $('[data-ws-q]');
    if (wsToggle) {
        wsToggle.addEventListener('click', function (e) {
            e.stopPropagation();
            wsBox.classList.toggle('open');
            if (wsBox.classList.contains('open') && wsQ) setTimeout(function () { wsQ.focus(); }, 20);
        });
        document.addEventListener('click', function (e) { if (!wsBox.contains(e.target)) wsBox.classList.remove('open'); });
        document.addEventListener('keydown', function (e) { if (e.key === 'Escape') wsBox.classList.remove('open'); });
        if (wsQ) wsQ.addEventListener('input', function () {
            var v = wsQ.value.trim().toLowerCase();
            $$('.it', wsBox).forEach(function (it) { it.hidden = v && it.getAttribute('data-h').indexOf(v) < 0; });
        });
    }

    // ── list: search, chips, highlight, keyboard ────────────────────────
    var q = $('[data-q]'), chips = $('[data-chips]'), list = $('[data-list]');
    var rows = $$('[data-row]', list), groups = $$('.sw-g', list);
    var empty = $('[data-empty]'), emptyText = $('[data-empty-text]'), countEl = $('[data-count]');
    var region = '', kb = 0;
    $$('[data-hl]', list).forEach(function (el) { el.setAttribute('data-raw', el.textContent); });

    function esc(s) { return s.replace(/[&<>"]/g, function (ch) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[ch]; }); }
    function hl(raw, v) {
        if (!v) return esc(raw);
        var i = raw.toLowerCase().indexOf(v);
        if (i < 0) return esc(raw);
        return esc(raw.slice(0, i)) + '<mark>' + esc(raw.slice(i, i + v.length)) + '</mark>' + esc(raw.slice(i + v.length));
    }
    function matchesText(r, v) { return !v || r.getAttribute('data-h').indexOf(v) >= 0; }
    function matchesChip(r, chip) {
        if (!chip) return true;
        if (chip === 'pend') return r.getAttribute('data-p') === '1';
        return r.getAttribute('data-g') === chip;
    }
    function visible() { return rows.filter(function (r) { return !r.hidden; }); }

    function render() {
        if (!list) return;
        var v = (q && q.value || '').trim().toLowerCase();
        $$('button', chips).forEach(function (b) {
            var chip = b.getAttribute('data-r');
            var n = rows.filter(function (r) { return matchesText(r, v) && matchesChip(r, chip); }).length;
            $('[data-n]', b).textContent = n;
            b.classList.toggle('on', chip === region);
        });
        rows.forEach(function (r) {
            r.hidden = !(matchesText(r, v) && matchesChip(r, region));
            $$('[data-hl]', r).forEach(function (el) { el.innerHTML = hl(el.getAttribute('data-raw'), v); });
        });
        groups.forEach(function (g) {
            var key = g.getAttribute('data-g');
            var n = rows.filter(function (r) { return !r.hidden && r.getAttribute('data-g') === key; }).length;
            g.hidden = n === 0;
            g.querySelector('span').textContent = n;
        });
        var vis = visible();
        if (kb >= vis.length) kb = Math.max(0, vis.length - 1);
        rows.forEach(function (r) { r.classList.remove('kb'); });
        if (vis[kb]) vis[kb].classList.add('kb');
        if (countEl) countEl.textContent = vis.length + ' ' + (lang === 'en' ? tr(oms ? 'unitOw' : 'unitWh') : countEl.getAttribute('data-unit'));
        if (rows.length > 0) {
            empty.hidden = vis.length > 0;
            emptyText.textContent = vis.length ? '' : tr('noMatch') + ' “' + (q ? q.value : '') + '”';
        }
    }
    if (chips) chips.addEventListener('click', function (e) {
        var b = e.target.closest('button'); if (!b) return;
        region = b.getAttribute('data-r'); kb = 0; render();
    });
    if (q) q.addEventListener('input', function () { kb = 0; render(); });

    function moveKb(d) {
        var vis = visible(); if (!vis.length) return;
        kb = (kb + d + vis.length) % vis.length;
        rows.forEach(function (r) { r.classList.remove('kb'); });
        vis[kb].classList.add('kb');
        vis[kb].scrollIntoView({ block: 'nearest' });
    }
    document.addEventListener('keydown', function (e) {
        if (wsBox && wsBox.classList.contains('open')) return;
        var typing = e.target && /INPUT|TEXTAREA/.test(e.target.tagName);
        if (e.key === '/' && !typing) { e.preventDefault(); if (q) q.focus(); return; }
        if (e.key === 'ArrowDown') { e.preventDefault(); moveKb(1); return; }
        if (e.key === 'ArrowUp') { e.preventDefault(); moveKb(-1); return; }
        if (e.key === 'Enter' && e.target !== q && e.target.closest && e.target.closest('button, a')) return;
        if (e.key === 'Enter' && (e.target === q || !typing)) {
            e.preventDefault();
            // Barcode scanners type the code then Enter: an exact code wins over the highlighted row.
            var v = (q && q.value || '').trim().toLowerCase();
            var exact = v && rows.filter(function (r) { return r.getAttribute('data-code') === v; })[0];
            var target = exact || visible()[kb];
            if (target) target.click();
        }
    });

    applyLang(lang);
    if (q && rows.length > 0) q.focus();
})();
