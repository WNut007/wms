// Top bar indicator for allocation rounds still queued / running in this warehouse (Nut007).
// Polls every 20s, every 3s while a round is live; pages call wmsRunPill.kick() right after starting one.
(function () {
    var el = document.getElementById('wmsRunPill');
    if (!el) return;
    var t = null, txt = el.querySelector('.t'), was = false;
    function next(ms) { clearTimeout(t); t = setTimeout(poll, ms); }
    function poll() {
        if (document.hidden) { next(20000); return; }
        fetch('/Outbound/Orders/Rounds/Live', { headers: { Accept: 'application/json' }, credentials: 'same-origin' })
            .then(function (r) { return r.ok ? r.json() : { items: [] }; })
            .then(function (j) {
                var live = (j.items || []).filter(function (x) { return x.status === 'Running' || x.status === 'Queued'; });
                // pages listen for this to refresh their lists once background rounds have finished
                if (!live.length) { el.hidden = true; if (was) document.dispatchEvent(new CustomEvent('wms:rounds-done')); was = false; next(20000); return; }
                was = true;
                var run = live.filter(function (x) { return x.status === 'Running'; })[0] || live[0];
                var pct = Math.round(run.done * 100 / Math.max(1, run.total));
                txt.textContent = (run.status === 'Running' ? 'กำลังจัดสรร ' + run.no + ' · ' + pct + '%' : 'รอคิว ' + run.no) + (live.length > 1 ? ' (+' + (live.length - 1) + ')' : '');
                el.href = '/Outbound/Orders/Rounds?id=' + run.id;
                el.style.setProperty('--p', pct + '%');
                el.classList.toggle('q', run.status !== 'Running');
                el.hidden = false; next(3000);
            })
            .catch(function () { next(30000); });
    }
    window.wmsRunPill = { kick: function () { next(300); } };
    document.addEventListener('visibilitychange', function () { if (!document.hidden) next(200); });
    next(800);
})();
