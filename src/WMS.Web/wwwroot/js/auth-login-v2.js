/* Shared login page behaviour (2026-12-13).
   - TH/EN switch (data-i18n / data-i18n-ph / data-i18n-title, choice kept in localStorage)
   - password form over fetch: same JSON contract as AuthController.Login
     (ok | must_change | format_invalid | auth_failed | locked | rate_limited)
   - badge flow: scanner (keyboard wedge types into the focused field + Enter) or camera QR
     (BarcodeDetector where the browser has it) → POST /Auth/Badge → PIN → POST /Auth/BadgePin
   Works without this script too: the password form then posts normally. */
(function () {
    'use strict';
    var page = document.getElementById('sl-page');
    if (!page) return;
    var $ = function (sel, root) { return (root || page).querySelector(sel); };
    var $$ = function (sel, root) { return Array.prototype.slice.call((root || page).querySelectorAll(sel)); };

    // ── i18n ────────────────────────────────────────────────────────────
    var EN = {
        wmsName: 'Warehouse Management System', omsName: 'Order Management System',
        welcome: 'Welcome back', subWms: 'Sign in to start work in the warehouse', subOms: 'Sign in to manage orders from every channel',
        ws: 'Workspace code', wsPh: 'e.g. SHIPCODE-BKK', id: 'Email or employee ID', idPh: 'Enter your email or employee ID',
        scanTitle: 'Scan employee badge', pw: 'Password', showPw: 'Show password', remember: 'Keep me signed in on this device',
        forgot: 'Forgot password?', signIn: 'Sign in', or: 'or', scanBtn: 'Scan employee badge to sign in',
        help: 'Need help?', contactAdmin: 'Contact your administrator', usePw: 'Use password instead',
        badgeTitle: 'Tap or scan your badge', badgeHint: 'Tap your badge on the RFID reader or scan the barcode/QR on it. You will be signed in automatically.',
        change: 'Change', badgeCode: 'Badge code (the scanner fills this in)', badgePh: 'Waiting for scan…', ready: 'Ready to scan',
        reading: 'Reading badge…', readOk: 'Badge read', cam: 'Scan QR with camera', camStop: 'Stop camera', notMe: 'Not me', hello: 'Hello',
        pinTitle: 'Enter your PIN', pinHint: 'To confirm the badge is yours', forgotPin: 'Forgot your PIN?', contactLead: 'Ask your supervisor or administrator',
        status: 'All systems operational', signingIn: 'Signing in…',
        eInvalid: 'Incorrect email/employee ID or password', eRate: 'Too many attempts. Please wait a minute and try again.',
        eLocked: 'Account temporarily locked after repeated wrong attempts', eNet: 'Could not reach the server. Check your connection and try again.',
        eWs: 'Workspace not found. Check the code.', eWsNeeded: 'Enter the workspace code to sign in with an employee ID',
        eIdNeeded: 'Enter your email or employee ID', ePwNeeded: 'Enter your password', eBadge: 'Badge not found in this workspace. Scan again or use your password.',
        eNoPin: 'This badge has no PIN yet. Contact your administrator.', ePin: 'Wrong PIN', eExpired: 'Time ran out. Please scan your badge again.',
        left1: 'attempt left', leftN: 'attempts left', tryIn: 'Try again in', forgotInfo: 'Ask your administrator to reset your password (Users → Reset password).',
        noCam: 'Camera QR scanning is not supported in this browser', email: 'Email',
        eOmsEmail: 'OMS sign-in uses your email address only'
    };
    var TH = {
        eInvalid: 'อีเมล/รหัสพนักงาน หรือรหัสผ่านไม่ถูกต้อง', eRate: 'ลองเข้าระบบบ่อยเกินไป กรุณารอสักครู่แล้วลองใหม่',
        eLocked: 'บัญชีถูกล็อกชั่วคราว เพราะใส่รหัสผิดหลายครั้ง', eNet: 'ติดต่อเซิร์ฟเวอร์ไม่ได้ ตรวจสอบอินเทอร์เน็ตแล้วลองใหม่',
        eWs: 'ไม่พบพื้นที่ทำงานนี้ ตรวจสอบรหัสอีกครั้ง', eWsNeeded: 'ใส่รหัสพื้นที่ทำงานเมื่อเข้าด้วยรหัสพนักงาน',
        eIdNeeded: 'กรุณาใส่อีเมลหรือรหัสพนักงาน', ePwNeeded: 'กรุณาใส่รหัสผ่าน', eBadge: 'ไม่พบบัตรนี้ในพื้นที่ทำงาน ลองสแกนใหม่ หรือใช้รหัสผ่านแทน',
        eNoPin: 'บัตรนี้ยังไม่ได้ตั้ง PIN ติดต่อผู้ดูแลระบบ', ePin: 'PIN ไม่ถูกต้อง', eExpired: 'หมดเวลายืนยัน กรุณาสแกนบัตรอีกครั้ง',
        left1: 'ครั้ง', leftN: 'ครั้ง', leftPre: 'เหลืออีก', tryIn: 'ลองใหม่ได้ในอีก', reading: 'กำลังอ่านบัตร…', readOk: 'อ่านบัตรสำเร็จ',
        camStop: 'ปิดกล้อง', cam: 'ใช้กล้องสแกน QR', signingIn: 'กำลังเข้าสู่ระบบ…', ready: 'พร้อมรับการสแกน',
        forgotInfo: 'ให้ผู้ดูแลระบบรีเซ็ตรหัสผ่านให้ (เมนูผู้ใช้ → รีเซ็ตรหัสผ่าน)', noCam: 'เบราว์เซอร์นี้ยังสแกน QR ด้วยกล้องไม่ได้',
        eOmsEmail: 'เข้าระบบ OMS ด้วยอีเมลเท่านั้น'
    };
    var thDefaults = {};
    $$('[data-i18n]').forEach(function (el) { thDefaults[el.getAttribute('data-i18n')] = el.textContent; });
    $$('[data-i18n-ph]').forEach(function (el) { thDefaults[el.getAttribute('data-i18n-ph')] = el.getAttribute('placeholder'); });
    $$('[data-i18n-title]').forEach(function (el) { thDefaults[el.getAttribute('data-i18n-title')] = el.getAttribute('title'); });
    var lang = 'th';
    try { lang = localStorage.getItem('sl.lang') === 'en' ? 'en' : 'th'; } catch (e) { /* private mode */ }
    function tr(key) { return lang === 'en' ? (EN[key] || key) : (TH[key] || thDefaults[key] || EN[key] || key); }
    function applyLang(l) {
        lang = l;
        try { localStorage.setItem('sl.lang', l); } catch (e) { /* ignore */ }
        document.documentElement.lang = l;
        $$('[data-lang]').forEach(function (b) { b.classList.toggle('on', b.getAttribute('data-lang') === l); });
        $$('[data-i18n]').forEach(function (el) { el.textContent = tr(el.getAttribute('data-i18n')); });
        $$('[data-i18n-ph]').forEach(function (el) { el.setAttribute('placeholder', tr(el.getAttribute('data-i18n-ph'))); });
        $$('[data-i18n-title]').forEach(function (el) { el.setAttribute('title', tr(el.getAttribute('data-i18n-title'))); });
    }
    $$('[data-lang]').forEach(function (b) { b.addEventListener('click', function () { applyLang(b.getAttribute('data-lang')); }); });
    if (lang === 'en') applyLang('en');

    // ── helpers ─────────────────────────────────────────────────────────
    function banner(slot, text, opts) {
        opts = opts || {};
        slot.innerHTML = '';
        if (!text) return;
        var d = document.createElement('div');
        d.className = 'sl-banner' + (opts.warn ? ' warn' : '');
        var i = document.createElement('i'); i.className = 'ti ' + (opts.icon || 'ti-alert-triangle'); d.appendChild(i);
        var s = document.createElement('span'); s.textContent = text; d.appendChild(s);
        if (typeof opts.left === 'number') {
            var chip = document.createElement('span'); chip.className = 'chip';
            chip.textContent = lang === 'en' ? opts.left + ' ' + (opts.left === 1 ? EN.left1 : EN.leftN) : TH.leftPre + ' ' + opts.left + ' ' + TH.leftN;
            s.appendChild(chip);
        }
        if (opts.until) {
            var cd = document.createElement('span'); cd.className = 'chip'; s.appendChild(cd);
            var end = new Date(opts.until).getTime();
            var tick = function () {
                var ms = end - Date.now();
                if (ms <= 0) { slot.innerHTML = ''; return; }
                var m = Math.floor(ms / 60000), sec = Math.ceil((ms % 60000) / 1000);
                cd.textContent = tr('tryIn') + ' ' + (m ? m + (lang === 'en' ? ' min ' : ' นาที ') : '') + sec + (lang === 'en' ? ' sec' : ' วินาที');
                setTimeout(tick, 1000);
            };
            tick();
        }
        slot.appendChild(d);
    }
    function busy(btn, on) { if (!btn) return; btn.classList.toggle('busy', on); btn.disabled = on; }
    function token() { var t = $('input[name="__RequestVerificationToken"]'); return t ? t.value : ''; }
    function post(url, data) {
        var fd = data instanceof FormData ? data : new FormData();
        if (!(data instanceof FormData)) Object.keys(data).forEach(function (k) { fd.append(k, data[k] == null ? '' : data[k]); });
        if (!fd.has('__RequestVerificationToken')) fd.append('__RequestVerificationToken', token());
        return fetch(url, { method: 'POST', body: fd, credentials: 'same-origin', headers: { 'Accept': 'application/json', 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (r) { if (!r.ok && r.status !== 400) throw new Error(String(r.status)); return r.json(); });
    }
    var app = ($('input[name="App"]') || {}).value || 'wms';

    // ── views ───────────────────────────────────────────────────────────
    var views = { pw: $('[data-view="pw"]'), badge: $('[data-view="badge"]'), pin: $('[data-view="pin"]') };
    function show(name) {
        Object.keys(views).forEach(function (k) { views[k].classList.toggle('sl-hide', k !== name); });
        if (name !== 'badge') stopCamera();
        if (name === 'badge') enterBadge();
        if (name === 'pin') setTimeout(function () { pinInput.focus(); }, 30);
    }

    // ── password form ───────────────────────────────────────────────────
    var form = $('#sl-form'), pwBanner = $('[data-view="pw"] [data-banner]'), submit = $('[data-submit]', form);
    function fieldErr(name, msg) {
        var f = $('[data-field="' + name + '"]', form); if (!f) return;
        f.classList.toggle('err', !!msg); if (msg) f.classList.remove('sl-hide');
        var m = $('[data-msg]', f); if (m) m.textContent = msg || '';
    }
    $$('input', form).forEach(function (inp) { inp.addEventListener('input', function () { fieldErr(inp.name, ''); }); });
    $('[data-toggle-pw]').addEventListener('click', function () {
        var p = $('#Password'); var showIt = p.type === 'password'; p.type = showIt ? 'text' : 'password';
        this.querySelector('i').className = 'ti ' + (showIt ? 'ti-eye-off' : 'ti-eye');
    });
    $('[data-forgot]').addEventListener('click', function (e) { e.preventDefault(); banner(pwBanner, tr('forgotInfo'), { warn: true, icon: 'ti-info-circle' }); });
    var wsInput = $('#Workspace'), idInput = $('#Email'), wsField = $('[data-ws-field]');
    // select-v2: the workspace field opens only for an employee code (WMS). An email picks the
    // company on the next page.
    // Opens when the ID field is left holding an employee code (not while typing, so an email
    // being typed doesn't flash the field open before its '@').
    function syncWs(open) {
        var v = idInput.value.trim(), need = app !== 'oms' && v.length > 0 && v.indexOf('@') < 0;
        if (!need && !wsField.classList.contains('err')) wsField.classList.add('sl-hide');
        if (need && open) wsField.classList.remove('sl-hide');
    }
    idInput.addEventListener('input', function () { wsField.classList.remove('err'); syncWs(false); });
    idInput.addEventListener('change', function () { syncWs(true); });
    idInput.addEventListener('blur', function () { syncWs(true); });
    syncWs(true);
    idInput.focus();

    form.addEventListener('submit', function (e) {
        e.preventDefault();
        banner(pwBanner, '');
        var id = idInput.value.trim(), pw = $('#Password').value, ws = wsInput.value.trim();
        var bad = false;
        if (!id) { fieldErr('Email', tr('eIdNeeded')); bad = true; }
        else if (app === 'oms' && id.indexOf('@') < 0) { fieldErr('Email', tr('eOmsEmail')); bad = true; }
        else if (id.indexOf('@') < 0 && !ws) { fieldErr('Workspace', tr('eWsNeeded')); bad = true; }
        if (!pw) { fieldErr('Password', tr('ePwNeeded')); bad = true; }
        if (bad) return;
        busy(submit, true);
        post(form.action, new FormData(form)).then(function (j) {
            switch (j.status) {
                case 'ok': case 'must_change': window.location.href = j.redirectUrl || '/'; return;
                case 'format_invalid':
                    var f = (j.field || '').replace(/^.*\./, '');
                    var msg = f === 'Workspace' ? (id.indexOf('@') < 0 && !ws ? tr('eWsNeeded') : tr('eWs')) : (j.message || tr('eInvalid'));
                    if (f === 'Workspace' || f === 'Email' || f === 'Password') fieldErr(f, msg); else banner(pwBanner, msg);
                    break;
                case 'locked': banner(pwBanner, tr('eLocked'), { icon: 'ti-lock', until: j.lockoutUntil }); break;
                case 'rate_limited': banner(pwBanner, tr('eRate'), { icon: 'ti-hourglass' }); break;
                default:
                    banner(pwBanner, tr('eInvalid'), { left: typeof j.attemptsRemaining === 'number' ? j.attemptsRemaining : undefined });
                    $('#Password').value = ''; $('#Password').focus();
            }
            busy(submit, false);
        }).catch(function () { banner(pwBanner, tr('eNet'), { icon: 'ti-wifi-off' }); busy(submit, false); });
    });

    // ── badge ───────────────────────────────────────────────────────────
    var badgeForm = $('#sl-badge'), badgeBanner = $('[data-badge-banner]'), badgeInput = $('#sl-badge-code');
    var badgeWsInput = $('#sl-badge-ws'), wsShow = $('[data-badge-ws-show]'), wsEdit = $('[data-badge-ws-edit]');
    var ready = $('[data-ready]'), readyText = $('[data-ready] span'), beam = $('[data-beam]'), ok = $('[data-ok]'), pulse = $('[data-pulse]');
    function badgeState(state) { // idle | reading | ok
        ready.classList.toggle('busy', state === 'reading');
        readyText.textContent = tr(state === 'reading' ? 'reading' : state === 'ok' ? 'readOk' : 'ready');
        beam.classList.toggle('sl-hide', state === 'ok'); pulse.classList.toggle('sl-hide', state === 'ok'); ok.classList.toggle('sl-hide', state !== 'ok');
    }
    function enterBadge() {
        var ws = (wsInput.value || badgeWsInput.value).trim().toUpperCase();
        badgeWsInput.value = ws;
        $('[data-ws-code]').textContent = ws;
        wsShow.classList.toggle('sl-hide', !ws); wsEdit.classList.toggle('sl-hide', !!ws);
        badgeInput.value = ''; badgeState('idle'); banner(badgeBanner, '');
        setTimeout(function () { (ws ? badgeInput : badgeWsInput).focus(); }, 30);
    }
    $('[data-ws-change]').addEventListener('click', function () { wsShow.classList.add('sl-hide'); wsEdit.classList.remove('sl-hide'); badgeWsInput.focus(); badgeWsInput.select(); });
    badgeWsInput.addEventListener('keydown', function (e) { if (e.key === 'Enter') { e.preventDefault(); badgeInput.focus(); } });
    // Keep the scanner's keystrokes landing in the badge field.
    views.badge.addEventListener('click', function (e) {
        if (!e.target.closest('input, button, a, video')) (badgeWsInput.value.trim() ? badgeInput : badgeWsInput).focus();
    });
    $$('[data-go-badge]').forEach(function (b) { b.addEventListener('click', function () { show('badge'); }); });
    $$('[data-go-pw]').forEach(function (b) { b.addEventListener('click', function () { show('pw'); }); });

    var who = null;
    function sendBadge(code) {
        var ws = badgeWsInput.value.trim();
        if (!ws) { banner(badgeBanner, tr('eWsNeeded')); badgeWsInput.focus(); return; }
        if (!code) { badgeInput.focus(); return; }
        badgeState('reading'); banner(badgeBanner, '');
        post('/Auth/Badge', { workspace: ws, badge: code, app: app }).then(function (j) {
            if (j.status === 'pin') {
                who = j; badgeState('ok'); stopCamera();
                wsInput.value = ws;
                setTimeout(function () { openPin(j); }, 650);
                return;
            }
            badgeState('idle'); badgeInput.value = ''; badgeInput.focus();
            var map = { workspace: 'eWs', no_pin: 'eNoPin', locked: 'eLocked', rate_limited: 'eRate' };
            banner(badgeBanner, tr(map[j.code] || 'eBadge'), { icon: j.code === 'locked' ? 'ti-lock' : 'ti-alert-triangle', until: j.lockoutUntil });
            if (j.code === 'workspace') { wsShow.classList.add('sl-hide'); wsEdit.classList.remove('sl-hide'); badgeWsInput.focus(); }
        }).catch(function () { badgeState('idle'); banner(badgeBanner, tr('eNet'), { icon: 'ti-wifi-off' }); });
    }
    badgeForm.addEventListener('submit', function (e) { e.preventDefault(); sendBadge(badgeInput.value.trim()); });

    // Camera QR (BarcodeDetector: Chrome / Edge / Android). Hidden where unsupported.
    var camBtn = $('[data-cam]'), video = $('[data-video]'), stream = null, detector = null, scanning = false;
    if ('BarcodeDetector' in window && navigator.mediaDevices && navigator.mediaDevices.getUserMedia) camBtn.classList.remove('sl-hide');
    function stopCamera() {
        scanning = false;
        if (stream) { stream.getTracks().forEach(function (t) { t.stop(); }); stream = null; }
        video.classList.add('sl-hide'); $('[data-stage]').classList.remove('sl-hide');
        if (camBtn) camBtn.querySelector('span').textContent = tr('cam');
    }
    camBtn.addEventListener('click', function () {
        if (stream) { stopCamera(); return; }
        try { detector = new window.BarcodeDetector({ formats: ['qr_code', 'code_128', 'code_39', 'ean_13'] }); }
        catch (e) { banner(badgeBanner, tr('noCam'), { warn: true }); return; }
        navigator.mediaDevices.getUserMedia({ video: { facingMode: 'environment' } }).then(function (s) {
            stream = s; video.srcObject = s; video.play();
            video.classList.remove('sl-hide'); $('[data-stage]').classList.add('sl-hide');
            camBtn.querySelector('span').textContent = tr('camStop');
            scanning = true;
            var loop = function () {
                if (!scanning) return;
                detector.detect(video).then(function (codes) {
                    if (codes.length && scanning) { scanning = false; badgeInput.value = codes[0].rawValue; sendBadge(codes[0].rawValue); }
                    else setTimeout(loop, 250);
                }).catch(function () { setTimeout(loop, 400); });
            };
            loop();
        }).catch(function () { banner(badgeBanner, tr('noCam'), { warn: true }); });
    });

    // ── PIN ─────────────────────────────────────────────────────────────
    var pinForm = $('#sl-pin'), pinInput = $('[data-pin-input]'), pinBoxes = $('[data-pin-boxes]'), pinBtn = $('[data-pin-submit]'), pinBanner = $('[data-pin-banner]');
    function paintPin() {
        var v = pinInput.value.replace(/\D/g, '').slice(0, 6);
        if (v !== pinInput.value) pinInput.value = v;
        var need = Math.max(4, v.length + (v.length >= 4 && v.length < 6 ? 1 : 0));
        var spans = $$('span', pinBoxes);
        while (spans.length < need) { var s = document.createElement('span'); pinBoxes.insertBefore(s, pinInput); spans.push(s); }
        while (spans.length > need) { pinBoxes.removeChild(spans.pop()); }
        spans.forEach(function (s, i) { s.textContent = i < v.length ? '●' : ''; s.classList.toggle('on', i === Math.min(v.length, need - 1)); });
        pinBtn.disabled = v.length < 4;
        pinBoxes.classList.remove('err');
    }
    pinInput.addEventListener('input', paintPin);
    function openPin(j) {
        $('[data-who-initials]').textContent = j.initials || '';
        $('[data-who-name]').textContent = j.name || '';
        $('[data-who-code]').textContent = j.employeeCode || '';
        pinInput.value = ''; paintPin(); banner(pinBanner, '');
        show('pin');
    }
    pinForm.addEventListener('submit', function (e) {
        e.preventDefault();
        if (pinInput.value.length < 4) return;
        busy(pinBtn, true);
        post('/Auth/BadgePin', { pin: pinInput.value }).then(function (j) {
            if (j.status === 'ok') { pinBtn.querySelector('[data-i18n]').textContent = tr('signingIn'); window.location.href = j.redirectUrl || '/'; return; }
            busy(pinBtn, false);
            pinInput.value = ''; paintPin(); pinBoxes.classList.add('err'); pinInput.focus();
            if (j.code === 'expired') { show('badge'); banner(badgeBanner, tr('eExpired'), { warn: true }); return; }
            if (j.code === 'locked') { banner(pinBanner, tr('eLocked'), { icon: 'ti-lock', until: j.lockoutUntil }); pinBtn.disabled = true; return; }
            if (j.code === 'rate_limited') { banner(pinBanner, tr('eRate'), { icon: 'ti-hourglass' }); return; }
            banner(pinBanner, tr('ePin'), { left: typeof j.attemptsLeft === 'number' ? j.attemptsLeft : undefined });
        }).catch(function () { busy(pinBtn, false); banner(pinBanner, tr('eNet'), { icon: 'ti-wifi-off' }); });
    });

    // ?badge=1 opens straight on the scan screen (for a fixed scanner kiosk bookmark).
    if (/[?&]badge=1\b/.test(location.search)) show('badge');
})();
