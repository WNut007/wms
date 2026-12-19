// Serial scanning engine + panel (receive / pick, desktop and scan app).
// Save model (Nut007 2026-12-18): every scan goes to the server at once (chunks of up to 50 when scanning fast).
// Until the server answers, scans wait in a small outbox in localStorage, so a dropped network, a timed-out session
// or a reload loses nothing: the outbox is sent again (the server ignores a serial it already has on that line).
// The counter shows what the server has saved; "รอส่ง" = still in the outbox.
(function () {
    var CHUNK = 50, OUT = 'wms.sn.out.', DEV = 'wms.deviceId';
    var esc = function (s) { return String(s == null ? '' : s).replace(/[&<>"]/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]; }); };
    function deviceId() {
        var d = localStorage.getItem(DEV);
        if (!d) { d = 'web-' + Math.random().toString(36).slice(2, 10); localStorage.setItem(DEV, d); }
        return d;
    }
    function csrf() { var m = document.querySelector('meta[name=csrf]'); return m ? m.content : ''; }
    function setCsrf(t) { var m = document.querySelector('meta[name=csrf]'); if (m) m.content = t; }
    function post(url, body) {
        return fetch(url, {
            method: 'POST', credentials: 'same-origin',
            headers: { 'Content-Type': 'application/json', Accept: 'application/json', 'X-Requested-With': 'XMLHttpRequest', RequestVerificationToken: csrf() },
            body: JSON.stringify(body)
        });
    }
    // After a new sign-in the old anti-forgery token no longer matches the user: fetch a fresh one.
    function refreshCsrf() {
        return fetch('/Session/Csrf', { credentials: 'same-origin', headers: { 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (r) { if (r.status === 401) throw { auth: true }; return r.json(); })
            .then(function (j) { setCsrf(j.token); });
    }
    function load(key) { try { return JSON.parse(localStorage.getItem(OUT + key) || 'null'); } catch (e) { return null; } }
    function save(key, box) { if (box.items.length) localStorage.setItem(OUT + key, JSON.stringify(box)); else localStorage.removeItem(OUT + key); }

    var queues = {};
    // One queue per (document, line). state: count (server), pending (outbox), sending, offline, auth, error, rejects, warnings.
    function queue(opt) {
        if (queues[opt.key]) { var q0 = queues[opt.key]; q0.listeners.push(opt.onState); return q0; }
        var box = load(opt.key) || { url: opt.url, items: [] };
        box.url = opt.url || box.url;
        var q = {
            key: opt.key, listeners: [opt.onState], timer: null, wait: 1000, csrfTried: false,
            state: { count: opt.count || 0, pending: box.items.length, sending: false, offline: false, auth: false, error: '', rejects: [], warnings: [], saved: 0 },
            emit: function (ev, info) { var s = this.state; this.listeners.forEach(function (f) { if (f) f(s, ev, info); }); },
            add: function (list) {
                var seen = {}; box.items.forEach(function (x) { seen[x] = 1; });
                list.forEach(function (s) { s = String(s || '').trim(); if (s && !seen[s]) { seen[s] = 1; box.items.push(s); } });
                save(opt.key, box); this.state.pending = box.items.length; this.emit('add');
                this.kick(0);
            },
            kick: function (ms) { var self = this; clearTimeout(self.timer); self.timer = setTimeout(function () { self.flush(); }, ms); },
            flush: function () {
                var self = this, s = self.state;
                if (s.sending || s.auth || !box.items.length) return;
                var batch = box.items.slice(0, CHUNK);
                s.sending = true; self.emit('send');
                post(box.url, { serials: batch, deviceId: deviceId() }).then(function (r) {
                    if (r.status === 401) { s.auth = true; s.sending = false; self.emit('auth'); return; }
                    return r.json().catch(function () { return null; }).then(function (j) {
                        if (r.ok && j) {
                            box.items = box.items.slice(batch.length); save(opt.key, box);
                            s.count = j.count; s.pending = box.items.length; s.offline = false; s.error = ''; s.saved += j.saved || 0;
                            var bad = {}; (j.rejected || []).forEach(function (x) { bad[x.serialNo] = 1; s.rejects.unshift({ sn: x.serialNo, err: x.error, at: new Date() }); });
                            (j.warnings || []).forEach(function (w) { s.warnings.unshift(w); });
                            s.rejects = s.rejects.slice(0, 200); s.warnings = s.warnings.slice(0, 200);
                            self.wait = 1000; self.csrfTried = false;
                            s.sending = false; self.emit('saved', { batch: batch.filter(function (x) { return !bad[x]; }), rejected: j.rejected || [] });
                            if (box.items.length) self.kick(0);
                            return;
                        }
                        if (r.status === 400 && !j && !self.csrfTried) {       // anti-forgery token stale after re-login
                            self.csrfTried = true; s.sending = false;
                            return refreshCsrf().then(function () { self.kick(0); }, function (e) { if (e && e.auth) { s.auth = true; self.emit('auth'); } });
                        }
                        if (r.status >= 400 && r.status < 500 && j && j.error) {
                            // the line cannot take serials any more (posted / closed): keep them listed, stop sending
                            s.error = j.error; s.sending = false; self.emit('error'); return;
                        }
                        throw new Error('HTTP ' + r.status);
                    });
                }).catch(function () {
                    s.sending = false; s.offline = true; self.emit('offline');
                    self.wait = Math.min(self.wait * 2, 30000); self.kick(self.wait);
                });
            },
            // after signing in again (other tab) or when the network is back
            resume: function () { this.state.auth = false; this.state.error = ''; this.wait = 1000; this.csrfTried = false; this.kick(0); },
            clearPending: function () { box.items = []; save(opt.key, box); this.state.pending = 0; this.state.error = ''; this.emit('clear'); },
            pendingList: function () { return box.items.slice(); },
            detach: function (fn) { this.listeners = this.listeners.filter(function (f) { return f !== fn; }); }
        };
        queues[opt.key] = q;
        if (box.items.length) q.kick(300);
        return q;
    }

    // Outboxes left by a reload / crash are sent again as soon as any page with this script opens.
    function resumeAll() {
        for (var i = 0; i < localStorage.length; i++) {
            var k = localStorage.key(i);
            if (k && k.indexOf(OUT) === 0) { var key = k.slice(OUT.length), b = load(key); if (b && b.url && b.items.length) queue({ key: key, url: b.url }); }
        }
    }
    window.addEventListener('online', function () { Object.keys(queues).forEach(function (k) { queues[k].resume(); }); });
    document.addEventListener('DOMContentLoaded', resumeAll);

    // Desktop panel (Alpine component in _SerialPanel). Opened with window event 'sn-open' and detail:
    // { key, title, sub, need, url, listUrl, removeUrl, canEdit, hint, allowPaste, onCount(count), alt, altLabel }.
    window.snPanel = function () {
        return {
            open: false, d: {}, q: null, st: {}, rows: [], filter: '', scan: '', paste: '', mode: 'scan', loading: false, listen: null,
            init: function () {
                var self = this;
                window.addEventListener('sn-open', function (e) { self.show(e.detail); });
                window.addEventListener('keydown', function (e) {
                    if (!self.open || document.querySelector('.mdl')) return;   // a confirm dialog on top handles its own keys
                    if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); self.close(); }
                    if (e.key === 'F4') { e.preventDefault(); self.mode = self.mode === 'scan' ? 'paste' : 'scan'; self.focus(); }
                    if (e.key === 'F3' && self.d.alt) { e.preventDefault(); self.swap(); }
                }, true);
            },
            show: function (d) {
                var self = this;
                self.d = d; self.rows = []; self.filter = ''; self.scan = ''; self.paste = ''; self.mode = 'scan'; self.open = true;
                if (self.q && self.listen) self.q.detach(self.listen);
                self.listen = function (s, ev) {
                    self.st = Object.assign({}, s);
                    if (ev === 'saved') self.onSaved();
                    if (d.onCount) d.onCount(s.count, s.pending);
                };
                self.q = queue({ key: d.key, url: d.url, count: d.count || 0, onState: self.listen });
                self.st = Object.assign({}, self.q.state);
                self.reload();
                self.focus();
            },
            // d.alt = a second list of the same line (e.g. scrap vs used, kitting); F3 / the header button switches, d.alt.alt points back
            swap: function () { var a = this.d.alt; if (a) this.show(a); },
            savedTimer: null,
            onSaved: function () { var self = this; clearTimeout(self.savedTimer); self.savedTimer = setTimeout(function () { self.reload(true); }, 400); },
            reload: function (quiet) {
                var self = this; if (!self.d.listUrl) return;
                if (!quiet) self.loading = true;
                fetch(self.d.listUrl, { headers: { Accept: 'application/json', 'X-Requested-With': 'XMLHttpRequest' } })
                    .then(function (r) { if (r.status === 401) { self.st.auth = true; throw 0; } return r.json(); })
                    .then(function (j) { self.rows = j.rows || []; self.st.count = self.rows.length; if (self.d.onCount) self.d.onCount(self.rows.length, self.q ? self.q.state.pending : 0); })
                    .catch(function () { }).finally(function () { self.loading = false; });
            },
            focus: function () { var self = this; self.$nextTick(function () { var el = self.$refs[self.mode === 'scan' ? 'snIn' : 'snPaste']; if (el) el.focus(); }); },
            close: function () { this.open = false; if (this.d.onClose) this.d.onClose(); },
            add: function () {
                var v = this.scan.trim(); this.scan = '';
                if (!v || !this.d.canEdit) return;
                this.q.add([v]);
            },
            addPaste: function () {
                var list = this.paste.split(/[\r\n\t,;]+/).map(function (s) { return s.trim(); }).filter(Boolean);
                if (!list.length) return;
                this.q.add(list); this.paste = ''; this.mode = 'scan'; this.focus();
                if (window.oms) oms.toast('ส่ง ' + list.length + ' Serial เข้าคิวแล้ว');
            },
            remove: function (sn) {
                var self = this; if (!self.d.canEdit) return;
                fetch(self.d.removeUrl, {
                    method: 'POST', headers: { 'Content-Type': 'application/json', RequestVerificationToken: csrf(), 'X-Requested-With': 'XMLHttpRequest' },
                    body: JSON.stringify({ serials: sn ? [sn] : null })
                }).then(function (r) { return r.json(); }).then(function (j) { if (j.error) throw new Error(j.error); self.q.state.count = j.count; self.reload(true); })
                    .catch(function (e) { if (window.oms) oms.toast(e.message || 'ลบไม่สำเร็จ'); });
            },
            askRemove: function (sn) {
                var self = this; if (!self.d.canEdit) return;
                oms.ask({ title: 'ลบ Serial ' + sn + '?', message: 'Serial นี้จะถูกเอาออกจาก' + (self.d.oneByOne ? 'รายการหยิบ และกลับไปอยู่ในสต็อก' : 'บรรทัดนี้'), ok: 'ลบ', cancel: 'ไม่ลบ', danger: true })
                    .then(function (y) { if (y) self.remove(sn); self.focus(); });
            },
            removeAll: function () {
                var self = this;
                oms.ask({ title: 'ลบ Serial ทั้งหมดของบรรทัดนี้?', message: (self.st.count || 0) + ' Serial จะถูกลบ ต้องยิงใหม่', ok: 'ลบทั้งหมด', danger: true })
                    .then(function (y) { if (y) self.remove(null); });
            },
            relogin: function () { window.open('/Auth/Login', '_blank'); },
            resume: function () { if (this.q) this.q.resume(); },
            dropPending: function () {
                var self = this;
                oms.ask({ title: 'ทิ้ง Serial ที่ยังไม่ได้ส่ง?', message: (self.st.pending || 0) + ' Serial ในคิวจะถูกทิ้ง', ok: 'ทิ้ง', danger: true })
                    .then(function (y) { if (y) self.q.clearPending(); });
            },
            need: function () { return this.d.need == null ? null : this.d.need; },
            left: function () { var n = this.need(); return n == null ? null : Math.max(0, n - (this.st.count || 0) - (this.st.pending || 0)); },
            over: function () { var n = this.need(); return n == null ? 0 : Math.max(0, (this.st.count || 0) + (this.st.pending || 0) - n); },
            pct: function () { var n = this.need(); return n ? Math.min(100, Math.round((this.st.count || 0) / n * 100)) : 0; },
            shown: function () {
                var f = this.filter.trim().toUpperCase(), r = this.rows;
                if (f) r = r.filter(function (x) { return x.sn.toUpperCase().indexOf(f) >= 0; });
                return r.slice(0, 300);
            },
            pendingRows: function () { return this.q ? this.q.pendingList().slice(0, 100) : []; },
            when: function (d) { if (!d) return ''; var x = new Date(/Z$/.test(d) ? d : d + 'Z'); return x.toLocaleTimeString('th-TH', { hour: '2-digit', minute: '2-digit', second: '2-digit' }); },
            esc: esc
        };
    };

    window.WmsSerial = { queue: queue, deviceId: deviceId, resumeAll: resumeAll };
})();
