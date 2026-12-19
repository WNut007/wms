// Phones (≤900px): collapse the top brand banner to one bar while the user is typing, so the
// form isn't pushed under the keyboard (owner-approved 2026-12-13, mockups/login/mobile-banner).
// Login + select page, OMS + WMS.
(function () {
    'use strict';
    var page = document.getElementById('sl-page');
    if (!page) return;
    var left = page.querySelector('.sl-left');
    var mq = window.matchMedia('(max-width: 900px)');
    var acted = false, tapInside = 0;
    function isField(t) {
        return t && /INPUT|SELECT|TEXTAREA/.test(t.tagName) && t.type !== 'checkbox' && t.type !== 'hidden';
    }
    function compact() { if (mq.matches) page.classList.add('sl-compact'); }
    // Autofocus on load opens no keyboard on a phone → only collapse after a real tap or key.
    document.addEventListener('pointerdown', function (e) {
        acted = true;
        if (left.contains(e.target)) tapInside = Date.now();
    }, true);
    document.addEventListener('keydown', function () { acted = true; }, true);
    left.addEventListener('focusin', function (e) { if (acted && isField(e.target)) compact(); });
    left.addEventListener('click', function (e) { if (isField(e.target)) compact(); }); // tap on the already-focused field
    left.addEventListener('focusout', function () {
        // A tap on a row / button inside the form also blurs the field: expanding then would move
        // the page under the finger and the tap would land on something else.
        if (Date.now() - tapInside < 600) return;
        setTimeout(function () {
            var a = document.activeElement;
            var filled = Array.prototype.some.call(left.querySelectorAll('input:not([type=hidden]):not([type=checkbox])'),
                function (i) { return i.value.trim(); });
            if (!(isField(a) && left.contains(a)) && !filled) page.classList.remove('sl-compact');
        }, 60);
    });
    mq.addEventListener('change', function (e) { if (!e.matches) page.classList.remove('sl-compact'); });
})();
