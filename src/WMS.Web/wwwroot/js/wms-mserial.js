// Scan app: serial scanning (MobileSerialController). Three screens in one page, addressed by the URL hash so the
// device's back button works:  (none) work list  ·  #R/{id} or #W/{id} lines of a document  ·  #R/{id}/{line} scanning.
// Scans go through WmsSerial.queue (wms-serial.js): saved on the server at once, kept in localStorage until then.
(function () {
    function getJson(u) {
        return fetch(u, { credentials: 'same-origin', headers: { Accept: 'application/json', 'X-Requested-With': 'XMLHttpRequest' } })
            .then(function (r) {
                if (r.status === 401) throw new Error('หมดเวลาล็อกอิน · ล็อกอินใหม่แล้วกลับมาหน้านี้');
                return r.json().catch(function () { return {}; }).then(function (j) { if (!r.ok) throw new Error(j.error || ('HTTP ' + r.status)); return j; });
            });
    }
    function postJson(u, b) {
        var m = document.querySelector('meta[name=csrf]');
        return fetch(u, { method: 'POST', credentials: 'same-origin', headers: { 'Content-Type': 'application/json', Accept: 'application/json', 'X-Requested-With': 'XMLHttpRequest', RequestVerificationToken: m ? m.content : '' }, body: JSON.stringify(b) })
            .then(function (r) { return r.json().catch(function () { return {}; }).then(function (j) { if (!r.ok) throw new Error(j.error || ('HTTP ' + r.status)); return j; }); });
    }
    window.mSerial = function () {
        return {
            view: 'list', docs: [], doc: null, line: null, loading: false, err: '', toastMsg: '', code: '',
            rows: [], st: {}, q: null, del: null, listen: null, last: null, timer: null,
            init: function () {
                var self = this;
                window.addEventListener('hashchange', function () { self.route(); });
                window.addEventListener('keydown', function (e) { self.key(e); });
                self.route();
            },
            // ---------- navigation ----------
            route: function () {
                var h = location.hash.replace(/^#/, '').split('/');
                if (!h[0]) return this.showList();
                var self = this, kind = h[0], id = h[1], key = h[2];
                var go = function () { if (key) self.showScan(key); else self.showDoc(); };
                if (self.doc && self.doc.kind === kind && self.doc.id === id) return go();
                self.loadDoc(kind, id).then(go);
            },
            nav: function (h) { if (location.hash === h || (!h && !location.hash)) this.route(); else location.hash = h; },
            showList: function () {
                var self = this; self.stopQueue(); self.view = 'list'; self.doc = null; self.line = null; self.loading = true; self.err = '';
                getJson('/M/Serial/Data').then(function (j) { self.docs = j.docs || []; })
                    .catch(function (e) { self.err = e.message; }).finally(function () { self.loading = false; self.focus(); });
            },
            loadDoc: function (kind, id) {
                var self = this; self.loading = true; self.err = '';
                return getJson('/M/Serial/' + kind + '/' + id).then(function (j) { self.doc = j; })
                    .catch(function (e) { self.err = e.message; self.doc = null; self.view = 'list'; throw e; })
                    .finally(function () { self.loading = false; });
            },
            showDoc: function () { this.stopQueue(); this.view = 'doc'; this.line = null; this.focus(); },
            refreshDoc: function () { var self = this; if (!self.doc) return; self.loadDoc(self.doc.kind, self.doc.id).catch(function () { }); },
            open: function (d) { this.nav('#' + d.kind + '/' + d.id); },
            openLine: function (l) { this.nav('#' + this.doc.kind + '/' + this.doc.id + '/' + l.key); },
            back: function () {
                if (this.view === 'scan') { this.refreshDoc(); this.nav('#' + this.doc.kind + '/' + this.doc.id); }
                else if (this.view === 'doc') this.nav('');
                else location.href = '/M';
            },
            // ---------- scanning ----------
            showScan: function (key) {
                var self = this, l = (self.doc.lines || []).filter(function (x) { return String(x.key) === key; })[0];
                if (!l) { self.toast('ไม่พบบรรทัดนี้แล้ว'); return self.nav('#' + self.doc.kind + '/' + self.doc.id); }
                self.stopQueue(); self.line = l; self.view = 'scan'; self.rows = []; self.last = null; self.code = '';
                self.listen = function (s, ev, info) {
                    self.st = Object.assign({}, s); l.have = s.count;
                    if (ev === 'saved') {
                        if (info && info.rejected && info.rejected.length) {
                            var r = info.rejected[info.rejected.length - 1];
                            self.last = { bad: true, sn: r.serialNo, msg: r.error };
                            if (navigator.vibrate) navigator.vibrate([120, 60, 120]);
                        } else if (info && info.batch && info.batch.length) {
                            self.last = { bad: false, sn: info.batch[info.batch.length - 1], msg: '' };
                        }
                        clearTimeout(self.timer); self.timer = setTimeout(function () { self.loadRows(); }, 300);
                    }
                };
                self.q = WmsSerial.queue({ key: (self.doc.kind === 'R' ? 'rc:' : 'pk:') + l.key, url: l.url, count: l.have, onState: self.listen });
                self.st = Object.assign({}, self.q.state);
                self.loadRows(); self.focus();
            },
            stopQueue: function () { if (this.q && this.listen) this.q.detach(this.listen); this.q = null; this.listen = null; },
            loadRows: function () {
                var self = this, l = self.line; if (!l) return;
                getJson(l.listUrl).then(function (j) {
                    if (self.line !== l) return;
                    self.rows = (j.rows || []).slice().sort(function (a, b) { return a.at < b.at ? 1 : -1; });
                    l.have = self.rows.length; self.st.count = self.rows.length;
                }).catch(function () { });
            },
            scan: function () {
                var v = this.code.trim(); this.code = '';
                if (this.view === 'list') { if (v) this.find(v); return; }
                if (this.view === 'doc') { if (v) this.findLine(v); return; }
                if (this.del) return;
                if (!v) { this.next(); return; }
                if (this.full()) { this.last = { bad: true, sn: v, msg: 'ครบจำนวนแล้ว ' + this.line.need + ' ตัว · ไม่ได้ส่ง' }; if (navigator.vibrate) navigator.vibrate([120, 60, 120]); return; }
                this.q.add([v]);
            },
            find: function (no) {
                var self = this, d = self.docs.filter(function (x) { return x.no.toUpperCase() === no.toUpperCase(); })[0];
                if (d) return self.open(d);
                getJson('/M/Serial/Find?no=' + encodeURIComponent(no)).then(function (j) { self.open(j); }).catch(function (e) { self.toast(e.message); });
            },
            findLine: function (v) {
                var u = v.toUpperCase(), ls = (this.doc.lines || []).filter(function (l) { return l.code.toUpperCase() === u || l.loc.toUpperCase() === u; });
                var open = ls.filter(function (l) { return l.have < l.need; });
                if (ls.length) this.openLine(open[0] || ls[0]); else this.toast('ไม่พบ SKU / ช่อง ' + v + ' ในงานนี้');
            },
            full: function () { return this.line && this.line.need > 0 && (this.st.count || 0) + (this.st.pending || 0) >= this.line.need; },
            left: function () { return this.line ? Math.max(0, this.line.need - (this.st.count || 0) - (this.st.pending || 0)) : 0; },
            pct: function (h, n) { return n ? Math.min(100, Math.round(h / n * 100)) : 0; },
            canNext: function () { return !this.line.required || (this.st.count || 0) >= this.line.need; },
            next: function () {
                if (!this.canNext()) { this.toast('ยังยิงไม่ครบ ขาดอีก ' + this.left() + ' ตัว'); return; }
                var ls = this.doc.lines, i = ls.indexOf(this.line), n = null;
                for (var k = 1; k <= ls.length; k++) { var x = ls[(i + k) % ls.length]; if (x !== this.line && x.have < x.need) { n = x; break; } }
                if (n) { this.toast('บรรทัด ' + this.line.code + ' ครบแล้ว'); this.openLine(n); }
                else { this.toast('ยิง Serial ครบทุกบรรทัดของ ' + this.doc.no + ' แล้ว'); this.back(); }
            },
            // Nut007 2026-12-18: remove one serial at a time, always after a confirm (in-app sheet, not confirm()).
            undo: function () { if (this.rows[0]) this.askDel(this.rows[0].sn); },
            askDel: function (sn) { this.del = { sn: sn, busy: false }; },
            cancelDel: function () { this.del = null; this.focus(); },
            doDel: function () {
                var self = this, d = self.del; if (!d || d.busy) return;
                d.busy = true;
                postJson(self.line.removeUrl, { serials: [d.sn] }).then(function (j) {
                    self.q.state.count = j.count; self.st.count = j.count; self.line.have = j.count;
                    self.last = { bad: false, undo: true, sn: d.sn, msg: '' }; self.loadRows();
                }).catch(function (e) { self.last = { bad: true, sn: d.sn, msg: e.message }; })
                    .finally(function () { self.del = null; self.focus(); });
            },
            resume: function () { if (this.q) this.q.resume(); },
            // ---------- doc totals ----------
            docHave: function () { return (this.doc ? this.doc.lines : []).reduce(function (a, l) { return a + Math.min(l.have, l.need); }, 0); },
            docNeed: function () { return (this.doc ? this.doc.lines : []).reduce(function (a, l) { return a + l.need; }, 0); },
            docDone: function () { return (this.doc ? this.doc.lines : []).filter(function (l) { return l.have >= l.need; }).length; },
            lineIdx: function () { return this.doc && this.line ? this.doc.lines.indexOf(this.line) + 1 : 0; },
            kindText: function (k) { return k === 'R' ? 'รับเข้า' : 'หยิบ'; },
            checkText: function (c) { return ({ Strict: 'ต้องเป็น Serial ที่รับเข้าและอยู่ในคลัง', Warn: 'Serial ที่ไม่เคยรับเข้าจะเตือน' })[c] || ''; },
            when: function (d) { if (!d) return ''; var x = new Date(/Z$/.test(d) ? d : d + 'Z'); return x.toLocaleTimeString('th-TH', { hour: '2-digit', minute: '2-digit', second: '2-digit' }); },
            ago: function (d) { var x = new Date(/Z$/.test(d) ? d : d + 'Z'); return x.toLocaleDateString('th-TH', { day: 'numeric', month: 'short' }) + ' ' + x.toLocaleTimeString('th-TH', { hour: '2-digit', minute: '2-digit' }); },
            toast: function (m) { var self = this; self.toastMsg = m; clearTimeout(self.tt); self.tt = setTimeout(function () { self.toastMsg = ''; }, 2600); },
            focus: function () { var self = this; self.$nextTick(function () { if (self.$refs.scan) self.$refs.scan.focus(); }); },
            key: function (e) {
                if (this.del) {
                    if (e.key === 'Enter') { e.preventDefault(); this.doDel(); }
                    else if (e.key === 'Escape' || e.key === 'F3') { e.preventDefault(); this.cancelDel(); }
                    return;
                }
                if (e.key === 'F3') { e.preventDefault(); this.back(); }
                else if (e.key === 'F4' && this.view === 'scan') { e.preventDefault(); this.undo(); }
                else if (e.key === 'F5') { e.preventDefault(); if (this.view === 'list') this.showList(); else if (this.view === 'doc') this.refreshDoc(); else this.loadRows(); }
            },
        };
    };
})();
