// ADR-022: API clients & keys page (list -> pane). Built on wmsPage.listPane from wms-master.js.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var str = function (v) { return v == null ? '' : String(v); };
    var nul = function (v) { return v === '' || v == null ? null : v; };
    var when = function (d) { if (!d) return ''; var x = new Date(/Z$|[+-]\d\d:\d\d$/.test(d) ? d : d + 'Z'); return x.toLocaleString('th-TH', { day: '2-digit', month: '2-digit', year: '2-digit', hour: '2-digit', minute: '2-digit' }); };
    var ago = function (d) {
        if (!d) return 'ยังไม่เคยเรียก';
        var s = (Date.now() - new Date(/Z$/.test(d) ? d : d + 'Z').getTime()) / 1000;
        if (s < 60) return 'ใช้ล่าสุดเมื่อสักครู่'; if (s < 3600) return 'ใช้ล่าสุด ' + Math.floor(s / 60) + ' นาทีที่แล้ว';
        if (s < 86400) return 'ใช้ล่าสุด ' + Math.floor(s / 3600) + ' ชม.ที่แล้ว'; return 'ใช้ล่าสุด ' + when(d);
    };

    window.apiClientsPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.ac.full', dataUrl: '/Integration/ApiClients/Data', getUrl: '/Integration/ApiClients/Get/', histUrl: '/Integration/ApiClients/History/', saveUrl: '/Integration/ApiClients/Save', histTab: 5 });
        P.histResolve = function (f, v) {
            if (f === 'OwnerId') { var o = cfg.owners.find(function (x) { return x.id.toUpperCase() === String(v).toUpperCase(); }); return o ? o.code : v; }
            return null;
        };
        return Object.assign(base, {
            cfg: cfg, when: when, keys: [], keysLoading: false, calls: [], callsLoading: false,
            dlg: '', issue: { environment: 'live', name: '', expires: '' }, issued: null, issuing: false, issueErr: '', copied: false,
            init: function () {
                var self = this, u = new URLSearchParams(location.search);
                P.ctx = function () { if (!self.open || !self.rec) return null; return self.isNew ? { rec: 'ผู้เชื่อมต่อใหม่', isNew: true } : { rec: self.rec.code + ' · ' + self.rec.name }; };
                self.load().then(function () { if (u.get('id')) self.fetchRec(u.get('id')); else if (u.get('new')) self.add(); });
            },
            params: function () { var p = { page: this.page, size: this.size }; if (this.q) p.q = this.q; if (this.status) p.status = this.status; return p; },
            tabs: function () { var t = ['ทั่วไป', 'Storer & สิทธิ์', 'API key', 'ความปลอดภัย']; if (!this.isNew) t.push('การเรียกล่าสุด', 'ประวัติ'); return t; },
            ownerOf: function (id) { return this.cfg.owners.find(function (o) { return o.id === id; }) || { code: '?', name: '' }; },
            freeOwners: function () { var r = this.rec; return this.cfg.owners.filter(function (o) { return r.ownerIds.indexOf(o.id) < 0; }); },
            scopeGroups: function () { var g = []; this.cfg.scopes.forEach(function (s) { if (g.indexOf(s.group) < 0) g.push(s.group); }); return g; },
            lastCall: ago,
            scopeSummary: function (s) { var n = (s || '').split(' ').filter(Boolean); return n.length ? n.map(function (x) { return x.replace(/^wms:/, ''); }).join(' · ') : 'ยังไม่ให้สิทธิ์'; },
            keySummary: function (r) { var a = []; if (r.liveKeys) a.push('live ' + r.liveKeys); if (r.testKeys) a.push('test ' + r.testKeys); return a.join(' · ') || '—'; },
            fromServer: function (d) {
                return {
                    id: d.id, code: str(d.code), name: str(d.name), status: d.status || 'Active', scopes: (d.scopes || []).slice(),
                    ownerIds: (d.ownerIds || []).slice(), rateLimitPerMin: str(d.rateLimitPerMin), ipAllowlist: str(d.ipAllowlist),
                    contactName: str(d.contactName), contactEmail: str(d.contactEmail), notes: str(d.notes),
                    lastCallAt: d.lastCallAt, updatedAt: d.updatedAt || d.createdAt, createdAt: d.createdAt
                };
            },
            payload: function () {
                var r = this.rec;
                return {
                    id: r.id || null, code: r.code.trim(), name: r.name.trim(), status: r.status, scopes: r.scopes.slice().sort(),
                    ownerIds: r.ownerIds.slice(), rateLimitPerMin: Number(r.rateLimitPerMin) || 0, ipAllowlist: nul(r.ipAllowlist.trim()),
                    contactName: nul(r.contactName.trim()), contactEmail: nul(r.contactEmail.trim()), notes: nul(r.notes.trim())
                };
            },
            carry: function () { return {}; },
            add: function () {
                var self = this;
                self.guard().then(function (y) {
                    if (!y) return;
                    self.startNew({
                        id: null, code: '', name: '', status: 'Active', scopes: ['wms:inventory:read', 'wms:products:read'],
                        ownerIds: self.cfg.owners.length === 1 ? [self.cfg.owners[0].id] : [], rateLimitPerMin: '600', ipAllowlist: '',
                        contactName: '', contactEmail: '', notes: ''
                    });
                });
            },
            afterOpen: function () { this.keys = []; this.calls = []; if (!this.isNew) { this.loadKeys(); this.loadCalls(); } },
            loadKeys: function () {
                var self = this; self.keysLoading = true;
                return P.getJson('/Integration/ApiClients/Keys/' + self.rec.id).then(function (j) { self.keys = j; })
                    .catch(function () { self.keys = []; }).finally(function () { self.keysLoading = false; });
            },
            loadCalls: function () {
                var self = this; self.callsLoading = true;
                P.getJson('/Integration/ApiClients/Calls/' + self.rec.id).then(function (j) { self.calls = j; })
                    .catch(function () { self.calls = []; }).finally(function () { self.callsLoading = false; });
            },
            subText: function () {
                var r = this.rec; if (!r) return '';
                if (this.isNew) return 'ร่างใหม่ · บันทึกแล้วออก API key ได้';
                return r.code + ' · ' + ago(r.lastCallAt) + (r.updatedAt ? ' · แก้ล่าสุด ' + when(r.updatedAt) : '');
            },
            sumInfo: function () { var r = this.rec; return r ? [r.code, r.name, r.status === 'Active' ? 'ใช้งาน' : 'ระงับ'].filter(Boolean).join(' · ') : ''; },
            sumScope: function () { var self = this, r = self.rec; if (!r) return ''; return r.ownerIds.map(function (id) { return self.ownerOf(id).code; }).join(', ') + ' · ' + r.scopes.length + ' สิทธิ์'; },
            sumSec: function () { var r = this.rec; if (!r) return ''; return r.rateLimitPerMin + ' ครั้ง/นาที · ' + (r.ipAllowlist.trim() ? 'จำกัด IP' : 'ทุก IP'); },
            validate: function () {
                var r = this.rec, e = {};
                if (!/^[A-Z0-9][A-Z0-9_-]{1,29}$/.test(r.code.trim())) e.code = 1;
                if (!r.name.trim()) e.name = 1;
                if (!r.ownerIds.length) e.owners = 1;
                var n = Number(r.rateLimitPerMin); if (!(n >= 1 && n <= 100000)) e.rate = 1;
                if (r.contactEmail.trim() && r.contactEmail.indexOf('@') < 0) e.email = 1;
                this.errs = e; return Object.keys(e).length === 0;
            },
            firstBadTab: function () { var e = this.errs; if (e.code || e.name || e.email) return 0; if (e.owners) return 1; if (e.rate || e.ip) return 3; return -1; },
            tabIcon: function (i) {
                var e = this.errs, r = this.rec; if (!r) return '';
                if (i === 0) return e.code || e.name || e.email ? 'ti-alert-circle er' : (r.code && r.name ? 'ti-circle-check ok' : '');
                if (i === 1) return e.owners ? 'ti-alert-circle er' : (r.ownerIds.length && r.scopes.length ? 'ti-circle-check ok' : '');
                if (i === 2) return this.keys.some(function (k) { return k.status === 'Active'; }) ? 'ti-circle-check ok' : '';
                if (i === 3) return e.rate || e.ip ? 'ti-alert-circle er' : '';
                return '';
            },
            openIssue: function (env) {
                var self = this;
                if (self.dirty()) { oms.toast('บันทึกการแก้ไขก่อนออก key'); return; }
                self.issue = { environment: env, name: '', expires: '' }; self.issued = null; self.issueErr = ''; self.copied = false; self.dlg = 'issue';
                self.$nextTick(function () { var f = self.$refs.issueName; if (f) f.focus(); });
            },
            doIssue: function () {
                var self = this, days = Number(self.issue.expires || 0);
                self.issuing = true; self.issueErr = '';
                P.postJson('/Integration/ApiClients/IssueKey', {
                    clientId: self.rec.id, environment: self.issue.environment, name: nul(self.issue.name.trim()),
                    expiresAt: days ? new Date(Date.now() + days * 86400000).toISOString() : null
                }).then(function (j) { self.issued = j; self.loadKeys(); self.load(); })
                  .catch(function (e) { self.issueErr = e.message; }).finally(function () { self.issuing = false; });
            },
            copyKey: function () {
                var self = this, t = self.issued && self.issued.fullKey; if (!t) return;
                var done = function () { self.copied = true; };
                if (navigator.clipboard && window.isSecureContext) navigator.clipboard.writeText(t).then(done);
                else { var a = document.createElement('textarea'); a.value = t; document.body.appendChild(a); a.select(); document.execCommand('copy'); a.remove(); done(); }
            },
            closeIssue: function () {
                var self = this;
                if (self.issued && !self.copied) {
                    oms.ask({ title: 'ปิดโดยยังไม่คัดลอก?', message: 'key นี้จะดูอีกไม่ได้ ถ้ายังไม่ได้เก็บไว้ต้องเพิกถอนแล้วออกใหม่', ok: 'ปิด', cancel: 'กลับไปคัดลอก', danger: true })
                        .then(function (y) { if (y) { self.dlg = ''; self.issued = null; } });
                    return;
                }
                self.dlg = ''; self.issued = null;
            },
            revoke: function (k) {
                var self = this;
                oms.ask({ title: 'เพิกถอน key?', message: 'เพิกถอน ' + k.masked + ' · ระบบที่ใช้ key นี้จะเรียก API ไม่ได้ภายใน 1 นาที และย้อนคืนไม่ได้', ok: 'เพิกถอน', cancel: 'ยกเลิก', danger: true })
                    .then(function (y) {
                        if (!y) return;
                        P.postJson('/Integration/ApiClients/RevokeKey', { clientId: self.rec.id, keyId: k.id })
                            .then(function () { oms.toast('เพิกถอน key แล้ว'); self.loadKeys(); self.load(); })
                            .catch(function (e) { oms.toast(e.message); });
                    });
            }
        });
    };
})();
