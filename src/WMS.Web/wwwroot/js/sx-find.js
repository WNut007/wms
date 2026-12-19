// Shared OMS / WMS left-menu filter (like QMS): typing hides non-matching items, opens their groups and
// highlights the match. Enter opens the selected item, arrows move, Esc clears. Hidden while the menu is collapsed.
(function () {
    var input = document.getElementById('sxFind'), nav = document.getElementById('sxNav');
    if (!input || !nav) return;
    var count = input.parentElement.querySelector('.nf-count');
    var items = [].slice.call(nav.querySelectorAll('a.sx-item'));
    items.forEach(function (a) { var l = a.querySelector('.lbl'); l.dataset.txt = l.textContent; });
    var esc = function (s) { return s.replace(/[&<>"]/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]; }); };
    var groupOf = function (a) { var g = a.closest('.sx-group'); return g ? g.querySelector('.sx-gbtn .lbl').textContent.toLowerCase() : ''; };
    var hay = function (a) { return (a.querySelector('.lbl').dataset.txt + ' ' + (a.title || '') + ' ' + (a.getAttribute('href') || '')).toLowerCase(); };
    var hits = [], sel = 0;
    function apply() {
        var q = input.value.trim().toLowerCase();
        nav.classList.toggle('filtering', !!q);
        nav.querySelectorAll('.nf-msg').forEach(function (e) { e.remove(); });
        hits = [];
        // item names first; only when none match, a group name lists that whole group
        var direct = !q || items.some(function (a) { return hay(a).indexOf(q) >= 0; });
        items.forEach(function (a) {
            var l = a.querySelector('.lbl'), t = l.dataset.txt;
            var hit = !q || (direct ? hay(a).indexOf(q) >= 0 : groupOf(a).indexOf(q) >= 0);
            a.classList.toggle('nf-hide', !hit);
            var i = q ? t.toLowerCase().indexOf(q) : -1;
            l.innerHTML = i >= 0 ? esc(t.slice(0, i)) + '<mark>' + esc(t.slice(i, i + q.length)) + '</mark>' + esc(t.slice(i + q.length)) : esc(t);
            if (hit && q) hits.push(a);
        });
        nav.querySelectorAll('.sx-group').forEach(function (g) { g.classList.toggle('nf-hide', !!q && !g.querySelector('a.sx-item:not(.nf-hide)')); });
        nav.querySelectorAll('.sx-cap').forEach(function (cap) {
            var e = cap.nextElementSibling, any = false;
            while (e && !e.classList.contains('sx-cap')) { if (e.matches('.sx-group:not(.nf-hide), a.sx-item:not(.nf-hide)')) any = true; e = e.nextElementSibling; }
            cap.classList.toggle('nf-hide', !!q && !any);
        });
        count.hidden = !q; count.classList.toggle('zero', !hits.length); count.textContent = hits.length;
        if (q) {
            var m = document.createElement('div');
            if (hits.length) { m.className = 'nf-msg'; m.textContent = 'Enter เปิด · ↑↓ เลือก · Esc ล้าง'; }
            else { m.className = 'nf-msg empty'; m.innerHTML = 'ไม่พบเมนู “<b>' + esc(input.value.trim()) + '</b>”<br>' + (nav.dataset.findHint || 'ลองคำอื่น') + ''; }
            nav.prepend(m);
        }
        sel = 0; mark();
    }
    function mark() { items.forEach(function (a) { a.classList.remove('nf-on'); }); var a = hits[sel]; if (a) { a.classList.add('nf-on'); a.scrollIntoView({ block: 'nearest' }); } }
    input.addEventListener('input', apply);
    input.addEventListener('keydown', function (e) {
        if (e.key === 'ArrowDown' || e.key === 'ArrowUp') { if (hits.length) { sel = (sel + (e.key === 'ArrowDown' ? 1 : hits.length - 1)) % hits.length; mark(); } e.preventDefault(); }
        else if (e.key === 'Enter') { if (hits[sel]) location.href = hits[sel].href; e.preventDefault(); }
        else if (e.key === 'Escape') { input.value = ''; apply(); input.blur(); }
    });
})();
