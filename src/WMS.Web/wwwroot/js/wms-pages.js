// Shared behaviour for WMS master / document pages (approved mockups 17-25).
//  - Every numbered section box (.of-sec > h2) collapses (click header / chevron, Alt+n) and maximizes
//    (ghost button, Alt+Enter; Esc restores). While maximized the header shows the record context.
//  - Collapsed state is remembered per section when the box has data-sec="page.key".
//  - F1 (or the keyboard icon) opens one cheat sheet per page: wmsPage.keys = [[group, [[key, text], ...]], ...].
//  - wmsPage.ctx = () => ({ rec: 'SKU-001 · name', isNew: false }) supplies the maximized-title context.
(function () {
    var esc = function (t) { return String(t == null ? '' : t).replace(/[&<>"]/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]; }); };
    var store = { get: function (k) { try { return localStorage.getItem(k); } catch (e) { return null; } }, set: function (k, v) { try { localStorage.setItem(k, v); } catch (e) { } } };

    var page = window.wmsPage = window.wmsPage || {};
    page.keys = page.keys || [];
    page.ctx = page.ctx || function () { return null; };

    function ctxHtml() {
        var c = page.ctx() || {};
        if (!c.rec) return '';
        return '<i class="ti ti-' + (c.isNew ? 'circle-plus' : 'file-text') + '"></i><b>' + esc(c.rec) + '</b>' +
            (c.isNew ? '<span class="chip warn">ใหม่ · ยังไม่บันทึก</span>' : '') +
            '<i class="ti ti-chevron-right" style="color:var(--text-muted)"></i>';
    }

    function setMax(sec, on) {
        var h = sec.querySelector(':scope>h2'), m = h.querySelector('.sec-mx');
        sec.classList.toggle('mx', on);
        if (on) {
            sec.classList.remove('col');
            var c = h.querySelector('.mx-ctx');
            if (!c) { c = document.createElement('span'); c.className = 'mx-ctx'; h.insertBefore(c, h.firstChild); }
            c.innerHTML = ctxHtml();
        }
        m.innerHTML = on ? '<i class="ti ti-minimize"></i>' : '<i class="ti ti-maximize"></i>';
        m.title = on ? 'ย่อกลับ  Esc' : 'ขยายเต็มจอ  Alt+Enter';
    }

    function setCol(sec, on) {
        sec.classList.toggle('col', on);
        if (sec.dataset.sec) store.set('wms.sec.' + sec.dataset.sec, on ? '1' : '0');
    }

    function initSec(sec) {
        var h = sec.querySelector(':scope>h2');
        if (!h || h.querySelector('.sec-tg')) return;
        if (!h.querySelector('.sec-sp')) { var sp = document.createElement('span'); sp.className = 'sec-sp'; h.appendChild(sp); }
        var hint = document.createElement('span'); hint.className = 'mx-hint'; hint.innerHTML = '<kbd>Esc</kbd> ย่อกลับ';
        var m = document.createElement('button'); m.type = 'button'; m.className = 'sec-mx'; m.title = 'ขยายเต็มจอ  Alt+Enter'; m.innerHTML = '<i class="ti ti-maximize"></i>';
        var t = document.createElement('button'); t.type = 'button'; t.className = 'sec-tg'; t.title = 'ย่อ / ขยาย  Alt+เลขกล่อง'; t.innerHTML = '<i class="ti ti-chevron-down"></i>';
        h.appendChild(hint); h.appendChild(m); h.appendChild(t);
        m.addEventListener('click', function (e) { e.stopPropagation(); setMax(sec, !sec.classList.contains('mx')); });
        h.addEventListener('click', function (e) {
            if (e.target.closest('a,input,select,textarea,.seg,.sec-mx,.bt,label')) return;
            if (sec.classList.contains('mx')) return;
            setCol(sec, !sec.classList.contains('col'));
        });
        if (sec.dataset.sec && store.get('wms.sec.' + sec.dataset.sec) === '1') sec.classList.add('col');
    }

    page.secInit = function (root) { (root || document).querySelectorAll('.of-sec').forEach(initSec); };
    // Sections that are currently on screen, in order (pane full mode or page body).
    function visibleSecs() {
        var dr = document.querySelector('.dr');
        var scope = dr && !dr.hidden ? dr : document;
        return Array.prototype.filter.call(scope.querySelectorAll('.of-sec'), function (s) { return s.offsetParent !== null || s.classList.contains('mx'); });
    }
    page.collapseAll = function (on) { visibleSecs().forEach(function (s) { if (!s.classList.contains('mx')) setCol(s, on); }); };
    page.restoreMax = function () { var any = false; document.querySelectorAll('.of-sec.mx').forEach(function (s) { setMax(s, false); any = true; }); return any; };
    page.maximize = function (sec) { if (sec) setMax(sec, true); };

    page.kbHelp = function () {
        if (document.querySelector('.kb')) return;
        var base = [['กล่อง', [['Alt+1..9', 'ย่อ / ขยายกล่องนั้น'], ['Alt+−', 'ย่อทุกกล่อง'], ['Alt+=', 'ขยายทุกกล่อง'], ['Alt+Enter', 'ขยายกล่องเต็มจอ'], ['Esc', 'ย่อกลับ']]]];
        var groups = page.keys.concat(base);
        var d = document.createElement('div'); d.className = 'kb';
        d.innerHTML = '<div role="dialog" aria-modal="true" aria-label="คีย์ลัด"><h3><i class="ti ti-keyboard"></i>คีย์ลัด · หน้านี้<span class="sp"></span><kbd>Esc</kbd></h3><div class="kg">' +
            groups.map(function (g) { return '<div><h4>' + esc(g[0]) + '</h4>' + g[1].map(function (r) { return '<div class="r"><span>' + esc(r[1]) + '</span><kbd>' + esc(r[0]) + '</kbd></div>'; }).join('') + '</div>'; }).join('') +
            '</div></div>';
        document.body.appendChild(d);
        d.addEventListener('mousedown', function (e) { if (e.target === d) d.remove(); });
    };

    // Capture phase so Esc on a maximized box / cheat sheet never also closes the pane underneath.
    document.addEventListener('keydown', function (e) {
        if (e.key === 'F1') { e.preventDefault(); page.kbHelp(); return; }
        if (e.key === 'Escape') {
            var kb = document.querySelector('.kb');
            if (kb) { kb.remove(); e.preventDefault(); e.stopImmediatePropagation(); return; }
            if (document.querySelector('.mdl, .pkm')) return;
            if (page.restoreMax()) { e.preventDefault(); e.stopImmediatePropagation(); }
            return;
        }
        if (!e.altKey || e.ctrlKey || e.metaKey) return;
        if (e.key === '-' || e.key === '−') { e.preventDefault(); page.collapseAll(true); return; }
        if (e.key === '=' || e.key === '+') { e.preventDefault(); page.collapseAll(false); return; }
        if (e.key === 'Enter') {
            var cur = document.activeElement && document.activeElement.closest && document.activeElement.closest('.of-sec');
            var list = visibleSecs();
            cur = cur || list.find(function (s) { return !s.classList.contains('col'); }) || list[0];
            if (cur) { e.preventDefault(); setMax(cur, !cur.classList.contains('mx')); }
            return;
        }
        var n = /^Digit([1-9])$/.exec(e.code);
        if (n) {
            var s = visibleSecs()[+n[1] - 1];
            if (s && !s.classList.contains('mx')) { e.preventDefault(); setCol(s, !s.classList.contains('col')); }
        }
    }, true);

    // Alpine renders sections after load and re-renders on record switch: wire up anything new.
    var pending = false;
    var mo = new MutationObserver(function () {
        if (pending) return; pending = true;
        requestAnimationFrame(function () { pending = false; page.secInit(); });
    });
    document.addEventListener('DOMContentLoaded', function () { page.secInit(); mo.observe(document.body, { childList: true, subtree: true }); });

    // Small fetch helpers: JSON + CSRF, busy-state after 150 ms (QMS loading rule).
    page.csrf = function () { var m = document.querySelector('meta[name=csrf]'); return m ? m.content : ''; };
    page.getJson = function (url) {
        return fetch(url, { headers: { Accept: 'application/json' } }).then(function (r) {
            if (!r.ok) throw new Error(r.status === 403 ? 'ไม่มีสิทธิ์ดูข้อมูลนี้' : 'โหลดไม่สำเร็จ (' + r.status + ')');
            return r.json();
        });
    };
    page.postJson = function (url, body) {
        return fetch(url, {
            method: 'POST', headers: { 'Content-Type': 'application/json', RequestVerificationToken: page.csrf() },
            body: JSON.stringify(body)
        }).then(function (r) {
            return r.json().catch(function () { return {}; }).then(function (j) {
                if (!r.ok) {
                    var e = new Error(j.error || (j.confirm ? 'ต้องยืนยันก่อนบันทึก' : r.status === 403 ? 'ไม่มีสิทธิ์ทำรายการนี้' : 'บันทึกไม่สำเร็จ (' + r.status + ')'));
                    e.status = r.status; e.data = j; throw e;
                }
                return j;
            });
        });
    };
    // Runs fn(true) once the promise has been pending 150 ms, fn(false) when it settles.
    page.slow = function (promise, fn) {
        var t = setTimeout(function () { fn(true); }, 150);
        var done = function () { clearTimeout(t); fn(false); };
        promise.then(done, done);
        return promise;
    };
    // Serial rules got stricter while stock without serials is on hand: ask what to do with those units.
    // Resolves 'Exempt' | 'Scan' | null (back to editing). In-app dialog, never confirm().
    page.askSerialLegacy = function (qty) {
        return new Promise(function (done) {
            var back = document.activeElement, wrap = document.createElement('div');
            wrap.className = 'mdl';
            wrap.innerHTML = '<div class="mdl-box" role="alertdialog" aria-modal="true" style="width:520px">' +
                '<div class="mdl-h"><i class="ti ti-barcode" aria-hidden="true"></i><b>มีสต็อกเดิมที่ยังไม่มี Serial</b></div>' +
                '<div class="mdl-b"><p>ตอนนี้มีของในคลัง <b>' + esc(Number(qty).toLocaleString()) + '</b> ชิ้นที่รับเข้ามาก่อนเปิดบังคับ Serial จะจัดการของชุดนี้อย่างไร</p>' +
                '<div style="display:grid;gap:8px;margin-top:10px">' +
                '<button type="button" class="bt" style="height:auto;padding:8px 10px;text-align:left;justify-content:flex-start" data-v="Exempt"><span><b>ยกเว้นของเดิม</b> <small class="mut">(แนะนำ)</small><br><small class="mut">ตอนหยิบ ถ้ายิงเจอ Serial ที่ไม่เคยรับเข้า ระบบเตือนแล้วลงทะเบียนให้ ไม่บล็อกงาน</small></span></button>' +
                '<button type="button" class="bt" style="height:auto;padding:8px 10px;text-align:left;justify-content:flex-start" data-v="Scan"><span><b>ยิง Serial ของเดิมให้ครบก่อน</b><br><small class="mut">ตรวจเข้มทันที ของเดิมจะหยิบไม่ได้จนกว่าจะยิงลงทะเบียน Serial ครบ</small></span></button>' +
                '</div></div><div class="mdl-f"><button type="button" class="bt" data-x>กลับไปแก้</button></div></div>';
            document.body.appendChild(wrap);
            var finish = function (v) { document.removeEventListener('keydown', key, true); wrap.remove(); if (back && back.focus) back.focus(); done(v); };
            var key = function (e) { if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); finish(null); } };
            document.addEventListener('keydown', key, true);
            wrap.querySelectorAll('[data-v]').forEach(function (b) { b.onclick = function () { finish(b.getAttribute('data-v')); }; });
            wrap.querySelector('[data-x]').onclick = function () { finish(null); };
            wrap.addEventListener('mousedown', function (e) { if (e.target === wrap) finish(null); });
            wrap.querySelector('[data-v]').focus();
        });
    };
    page.esc = esc;
})();
