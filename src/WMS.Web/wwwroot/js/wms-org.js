// องค์กรและสิทธิ์ (approved mockups/org-users-roles): org chart, users with scoped roles, roles with the 6-flag matrix.
// Built on wmsPage.listPane (wms-master.js): list -> non-modal pane -> full form, dirty guard, Ctrl+S, Alt+↑/↓, F11.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var str = function (v) { return v == null ? '' : String(v); };
    var nul = function (v) { return v === '' || v == null ? null : v; };
    var day = function (d) { return d ? String(d).slice(0, 10) : ''; };
    var when = function (d) { if (!d) return ''; var x = new Date(/Z$|[+-]\d\d:\d\d$/.test(d) ? d : d + 'Z'); return x.toLocaleString('th-TH', { day: '2-digit', month: '2-digit', year: '2-digit', hour: '2-digit', minute: '2-digit' }); };
    var ago = function (d) {
        if (!d) return 'ยังไม่เคย';
        var x = new Date(/Z$|[+-]\d\d:\d\d$/.test(d) ? d : d + 'Z'), m = Math.round((Date.now() - x) / 60000);
        if (m < 1) return 'เมื่อสักครู่'; if (m < 60) return m + ' นาทีที่แล้ว';
        var h = Math.round(m / 60); if (h < 24) return h + ' ชม.ที่แล้ว';
        var dd = Math.round(h / 24); return dd < 31 ? dd + ' วันที่แล้ว' : x.toLocaleDateString('th-TH', { day: 'numeric', month: 'short', year: '2-digit' });
    };
    var TYPES = { Company: 'บริษัท', Branch: 'สาขา', Warehouse: 'คลัง', Department: 'แผนก' };
    var TICON = { Company: 'ti-building-skyscraper', Branch: 'ti-building', Warehouse: 'ti-building-warehouse', Department: 'ti-users-group' };
    var CHILD = { Company: ['Branch', 'Warehouse', 'Department'], Branch: ['Warehouse', 'Department'], Warehouse: ['Department'], Department: ['Department'] };
    var KEYS = function (extra) {
        return [['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิด'], ['N', 'เพิ่ม']]],
            ['แผง', [['Ctrl+1..5', 'สลับแท็บ / ไปที่กล่อง'], ['F11', 'เต็มจอ ↔ แผงข้าง'], ['Alt+←', 'ฟอร์มเต็ม: ปิดกลับไปหน้ารายการ'], ['Alt+↑ / Alt+↓', 'รายการก่อนหน้า / ถัดไป'], ['Ctrl+S', 'บันทึก'], ['Esc', 'ปิด (ถามก่อนถ้ายังไม่บันทึก)']]]].concat(extra || []);
    };

    // units ordered as a tree (depth first, siblings by SortOrder then Code), each with its depth
    function treeSort(units) {
        var kids = {}, ids = {};
        units.forEach(function (u) { ids[u.id] = 1; });
        units.forEach(function (u) { var k = u.parentId && ids[u.parentId] ? u.parentId : ''; (kids[k] = kids[k] || []).push(u); });
        var out = [];
        var walk = function (k) {
            (kids[k] || []).sort(function (a, b) { return a.sortOrder - b.sortOrder || a.code.localeCompare(b.code); })
                .forEach(function (u) { out.push(u); walk(u.id); });
        };
        walk('');
        return out;
    }
    var indent = function (u) { return '\u2003'.repeat(Math.max(0, u.depth)) + u.name; };

    // ================= ผังองค์กร =================
    window.orgUnitsPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.org.full', dataUrl: '/Org/Units/Data', getUrl: '/Org/Units/Get/', histUrl: '/Org/Units/History/', saveUrl: '/Org/Units/Save', histTab: 3 });
        var baseLoad = base.load, baseKey = base.listKey;
        return Object.assign(base, {
            cfg: cfg, all: [], fold: {}, size: 1000, TYPES: TYPES, TICON: TICON,
            init: function () {
                var self = this, u = new URLSearchParams(location.search);
                try { self.fold = JSON.parse(localStorage.getItem('wms.org.fold') || '{}'); } catch (e) { self.fold = {}; }
                P.keys = KEYS([['ผัง', [['← / →', 'ย่อ / ขยายหน่วยงานที่เลือก'], ['A', 'เพิ่มหน่วยงานย่อยใต้แถวที่เลือก']]]]);
                P.ctx = function () { if (!self.open || !self.rec) return null; return self.isNew ? { rec: 'หน่วยงานใหม่', isNew: true } : { rec: self.rec.code + ' · ' + self.rec.name }; };
                self.load().then(function () { if (u.get('id')) self.fetchRec(u.get('id')); });
            },
            params: function () { var p = {}; if (this.q) p.q = this.q; if (this.status) p.status = this.status; return p; },
            load: function (keepId) {
                var self = this;
                return baseLoad.call(self, keepId).then(function () { self.all = self.rows; self.refold(); });
            },
            hidden: function (r) {
                if (this.q) return false;
                var f = this.fold;
                return this.all.some(function (c) { return f[c.id] && c.id !== r.id && r.nodePath.indexOf(c.nodePath) === 0; });
            },
            refold: function () {
                var self = this, id = self.rec && self.rec.id;
                var keep = self.selIdx >= 0 && self.rows[self.selIdx] ? self.rows[self.selIdx].id : id;
                self.rows = self.all.filter(function (r) { return !self.hidden(r); });
                self.total = self.rows.length;
                self.selIdx = keep ? self.rows.findIndex(function (r) { return r.id === keep; }) : -1;
                localStorage.setItem('wms.org.fold', JSON.stringify(self.fold));
            },
            toggle: function (r, open) { this.fold[r.id] = open === undefined ? !this.fold[r.id] : !open; this.refold(); },
            foldAll: function (on) { var self = this; self.fold = {}; if (on) self.all.forEach(function (r) { if (r.childCount && r.depth > 0) self.fold[r.id] = true; }); self.refold(); },
            listKey: function (e) {
                var self = this, t = e.target, typing = t && /^(INPUT|SELECT|TEXTAREA)$/.test(t.tagName);
                if (!self.open && !typing && !document.querySelector('.mdl, .kb') && self.selIdx >= 0) {
                    var r = self.rows[self.selIdx];
                    if (e.key === 'ArrowLeft' && r.childCount && !self.fold[r.id]) { e.preventDefault(); self.toggle(r, false); return; }
                    if (e.key === 'ArrowRight' && r.childCount && self.fold[r.id]) { e.preventDefault(); self.toggle(r, true); return; }
                    if (e.key === 'a' || e.key === 'A') { e.preventDefault(); self.add(r); return; }
                }
                baseKey.call(self, e);
            },
            tabs: function () { var t = ['ข้อมูลหน่วยงาน', 'คนในหน่วยงาน', 'หน่วยงานย่อย']; if (!this.isNew) t.push('ประวัติ'); return t; },
            unitOf: function (id) { return this.all.find(function (u) { return u.id === id; }); },
            statusLabel: function (on) { return on ? 'ใช้งาน' : 'ปิดใช้งาน'; },
            drTitle: function () { var r = this.rec; return !r ? '' : this.isNew ? 'เพิ่มหน่วยงาน' : r.code + ' · ' + r.name; },
            readOnly: function () { return false; },
            // parents this unit may sit under: right type, not itself, not below itself
            parentOpts: function () {
                var r = this.rec; if (!r) return [];
                var me = r.id && this.unitOf(r.id);
                return treeSort(this.all).filter(function (u) {
                    if (me && (u.id === me.id || u.nodePath.indexOf(me.nodePath) === 0)) return false;
                    return (CHILD[u.unitType] || []).indexOf(r.unitType) >= 0;
                });
            },
            typeOpts: function () {
                var r = this.rec; if (!r) return [];
                if (r.unitType === 'Company') return ['Company'];
                var p = this.unitOf(r.parentId);
                return p ? CHILD[p.unitType] : ['Branch', 'Warehouse', 'Department'];
            },
            freeWarehouses: function () {
                var self = this, r = self.rec;
                return self.cfg.warehouses.filter(function (w) { return !self.all.some(function (u) { return u.warehouseId === w.id && (!r || u.id !== r.id); }); });
            },
            kids: function () { var r = this.rec; return r && r.id ? treeSort(this.all).filter(function (u) { return u.parentId === r.id; }) : []; },
            fromServer: function (d) {
                var h = d.header;
                return {
                    id: h.id, parentId: str(h.parentId), unitType: h.unitType, code: str(h.code), name: str(h.name), nameEn: str(h.nameEn),
                    warehouseId: str(h.warehouseId), warehouseCode: h.warehouseCode, managerUserId: str(h.managerUserId), taxBranchCode: str(h.taxBranchCode),
                    sortOrder: h.sortOrder || 0, isActive: !!h.isActive, depth: h.depth, userCount: h.userCount, updatedAt: h.updatedAt || h.createdAt,
                    members: d.members || []
                };
            },
            payload: function () {
                var r = this.rec;
                return {
                    id: r.id || null, parentId: nul(r.parentId), unitType: r.unitType, code: r.code.trim(), name: r.name.trim(), nameEn: nul(r.nameEn),
                    warehouseId: r.unitType === 'Warehouse' ? nul(r.warehouseId) : null, managerUserId: nul(r.managerUserId), taxBranchCode: nul(r.taxBranchCode),
                    sortOrder: Number(r.sortOrder) || 0, isActive: r.isActive
                };
            },
            carry: function () { return { parentId: this.rec.parentId, unitType: this.rec.unitType }; },
            // arg: a unit row (add under it) or a carry object { parentId, unitType } from "save and add another"
            add: function (arg) {
                var self = this, carry = arg && !arg.id ? arg : null;
                var p = carry ? self.unitOf(carry.parentId) : (arg && arg.id ? arg : (self.selIdx >= 0 ? self.rows[self.selIdx] : self.all[0]));
                var go = function () {
                    var ok = p ? CHILD[p.unitType] : ['Department'];
                    var t = carry && ok.indexOf(carry.unitType) >= 0 ? carry.unitType : ok.indexOf('Department') >= 0 ? 'Department' : ok[0];
                    self.startNew({ id: null, parentId: p ? p.id : '', unitType: t, code: '', name: '', nameEn: '', warehouseId: '', managerUserId: '', taxBranchCode: '', sortOrder: 0, isActive: true, members: [], userCount: 0 });
                };
                if (carry) return go();
                self.guard().then(function (y) { if (y) go(); });
            },
            afterOpen: function () { },
            subText: function () {
                var r = this.rec; if (!r) return '';
                var p = this.unitOf(r.parentId);
                var s = TYPES[r.unitType] + (p ? ' · ภายใต้ ' + p.name : '');
                return this.isNew ? s + ' · ร่างใหม่' : s + ' · ' + (r.userCount || 0) + ' คน' + (r.updatedAt ? ' · แก้ล่าสุด ' + when(r.updatedAt) : '');
            },
            sumInfo: function () { var r = this.rec; return r ? [r.code, TYPES[r.unitType], this.statusLabel(r.isActive)].filter(Boolean).join(' · ') : ''; },
            validate: function () {
                var r = this.rec, e = {};
                if (!r.code.trim()) e.code = 1; if (!r.name.trim()) e.name = 1;
                if (r.unitType !== 'Company' && !r.parentId) e.parent = 1;
                if (r.unitType === 'Warehouse' && !r.warehouseId) e.wh = 1;
                this.errs = e; return !Object.keys(e).length;
            },
            firstBadTab: function () { return Object.keys(this.errs).length ? 0 : -1; },
            tabIcon: function (i) { var e = this.errs; if (i === 0 && Object.keys(e).length) return 'ti-alert-circle er'; return ''; },
            canDelete: function () { var r = this.rec; return r && !this.isNew && r.parentId && !r.warehouseId; },
            remove: function () {
                var self = this, r = self.rec;
                oms.ask({ title: 'ลบหน่วยงาน?', message: 'ลบ ' + r.code + ' · ' + r.name + ' ออกจากผังองค์กร ลบแล้วเรียกคืนไม่ได้', ok: 'ลบหน่วยงาน', danger: true }).then(function (y) {
                    if (!y) return;
                    P.postJson('/Org/Units/Delete/' + r.id, {}).then(function () {
                        oms.toast('ลบ ' + r.code + ' แล้ว');
                        self.orig = JSON.stringify(self.payload()); self.open = false; self.stale = true; self.load();
                    }).catch(function (e) { self.err = e.message; });
                });
            }
        });
    };

    // ================= ผู้ใช้ =================
    window.orgUsersPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.ousr.full', dataUrl: '/Org/Users/Data', getUrl: '/Org/Users/Get/', histUrl: '/Org/Users/History/', saveUrl: '/Org/Users/Save', histTab: 4 });
        cfg.units = treeSort(cfg.units);
        var blankEnt = function () { return { roleId: '', scope: '', from: '', to: '' }; };
        return Object.assign(base, {
            cfg: cfg, unit: '', role: '', type: '', ent: blankEnt(), ownerQ: '', tempPw: '', TYPES: TYPES, ago: ago,
            FILTERS: ['q', 'status', 'unit', 'role', 'type'],
            init: function () {
                var self = this, u = new URLSearchParams(location.search);
                self.q = u.get('q') || '';
                P.keys = KEYS([['บทบาท', [['Enter', 'เพิ่มบทบาทจากแถวบนสุด']]]]);
                P.ctx = function () { if (!self.open || !self.rec) return null; return self.isNew ? { rec: 'ผู้ใช้ใหม่', isNew: true } : { rec: self.rec.code }; };
                self.load().then(function () { if (u.get('id')) self.fetchRec(u.get('id')); else if (u.get('new')) self.add(); });
            },
            params: function () {
                var p = { page: this.page, size: this.size };
                if (this.q) p.q = this.q; if (this.status) p.status = this.status; if (this.unit) p.unit = this.unit;
                if (this.role) p.role = this.role; if (this.type) p.type = this.type;
                return p;
            },
            tabs: function () { var t = ['ข้อมูลผู้ใช้', 'บทบาทและขอบเขต', 'Storer', 'การเข้าระบบ']; if (!this.isNew) t.push('ประวัติ'); return t; },
            unitOf: function (id) { return this.cfg.units.find(function (u) { return u.id === id; }); },
            roleOf: function (id) { return this.cfg.roles.find(function (r) { return r.id === id; }); },
            ownerOf: function (id) { return this.cfg.owners.find(function (o) { return o.id === id; }); },
            indent: indent,
            drTitle: function () { var r = this.rec; return !r ? '' : this.isNew ? 'เพิ่มผู้ใช้' : (r.fullName || r.email); },
            readOnly: function () { return false; },
            statusLabel: function (s) { return ({ Active: 'ใช้งาน', Storer: 'ลูกค้า', Locked: 'ถูกล็อก', Inactive: 'ปิดใช้งาน' })[s] || s; },
            statusCls: function (s) { return ({ Active: 'ok', Storer: 'info', Locked: 'warn', Inactive: 'mute' })[s] || ''; },
            initials: function (r) { var n = (r.fullName || r.email || '?').split(/[^\p{L}\p{N}]+/u).filter(Boolean); if (!n.length) n = ['?']; return (n[0][0] + (n[1] ? n[1][0] : '')).toUpperCase(); },
            ownersText: function (r) { return r.userType !== 'Storer' && r.allOwners ? '—' : r.allOwners ? 'ทุก Storer' : (r.ownerCodes || '—'); },
            fromServer: function (d) {
                var h = d.header;
                return {
                    id: h.id, code: h.fullName || h.email, email: str(h.email), fullName: str(h.fullName), position: str(h.position), employeeCode: str(h.employeeCode),
                    homeOrgUnitId: str(h.homeOrgUnitId), userType: h.userType || 'Staff', allOwners: !!h.allOwners, isActive: !!h.isActive, password: '',
                    ownerIds: (d.ownerIds || []).slice(),
                    roles: (d.roles || []).map(function (r) { return { roleId: r.roleId, scope: str(r.scopeOrgUnitId), from: day(r.validFrom), to: day(r.validTo) }; }),
                    lastLoginAt: h.lastLoginAt, lockedUntil: h.lockedUntil, failed: h.failedLoginAttempts, mustChange: h.mustChangePassword,
                    hasBadge: h.hasBadge, hasPin: h.hasPin, updatedAt: h.updatedAt || h.createdAt, effective: d.effective || []
                };
            },
            payload: function () {
                var r = this.rec;
                return {
                    id: r.id || null, email: r.email.trim(), fullName: nul(r.fullName.trim()), position: nul(r.position.trim()), employeeCode: nul(r.employeeCode.trim()),
                    homeOrgUnitId: r.userType === 'Storer' ? null : nul(r.homeOrgUnitId), userType: r.userType, allOwners: r.allOwners,
                    ownerIds: r.allOwners ? [] : r.ownerIds.slice().sort(), isActive: r.isActive,
                    roles: r.roles.map(function (x) { return { roleId: x.roleId, scopeOrgUnitId: r.userType === 'Storer' ? null : nul(x.scope), validFrom: nul(x.from), validTo: nul(x.to) }; }),
                    password: r.id ? null : nul(r.password)
                };
            },
            carry: function () { return { homeOrgUnitId: this.rec.homeOrgUnitId, userType: this.rec.userType, roles: this.rec.roles.map(function (x) { return Object.assign({}, x); }) }; },
            add: function (carry) {
                var self = this;
                var go = function () {
                    self.tempPw = '';
                    self.startNew({
                        id: null, code: '', email: '', fullName: '', position: '', employeeCode: '', homeOrgUnitId: (carry && carry.homeOrgUnitId) || self.unit || '',
                        userType: (carry && carry.userType) || 'Staff', allOwners: true, ownerIds: [], isActive: true, password: '',
                        roles: (carry && carry.roles) || [], effective: []
                    });
                };
                if (carry) return go();
                self.guard().then(function (y) { if (y) go(); });
            },
            afterOpen: function () { this.ent = blankEnt(); this.ownerQ = ''; if (this.rec && !this.isNew) this.tempPw = this._keepPw || ''; this._keepPw = ''; },
            // own save: a new user may come back with a generated password (shown once, on the sign-in tab)
            save: function (andNew) {
                var self = this;
                if (self.saving || !self.rec) return;
                if (!self.validate()) { self.err = 'กรอกช่องที่มีกรอบแดงให้ครบ'; var t = self.firstBadTab(); if (t >= 0) self.goTab(t); if (self.errStart) self.errStart(); return; }
                self.saving = true; self.err = '';
                var name = self.rec.fullName || self.rec.email;
                P.postJson('/Org/Users/Save', self.payload()).then(function (j) {
                    oms.toast('บันทึก ' + name + ' แล้ว');
                    if (andNew && !j.tempPassword) { self.orig = JSON.stringify(self.payload()); self.load(); self.add(self.carry()); return; }
                    self._keepPw = j.tempPassword || '';
                    if (j.tempPassword) self.tab = 3;
                    self.load(j.id); self.fetchRec(j.id);
                }).catch(function (e) { self.err = e.message; }).finally(function () { self.saving = false; });
            },
            subText: function () {
                var r = this.rec; if (!r) return '';
                var u = this.unitOf(r.homeOrgUnitId);
                var s = (r.userType === 'Storer' ? 'ผู้ใช้ฝั่งลูกค้า (Storer)' : (r.position || 'พนักงาน')) + (u ? ' · ' + u.name : '');
                return this.isNew ? s + ' · ร่างใหม่' : s + ' · เข้าใช้ล่าสุด ' + ago(r.lastLoginAt);
            },
            sumInfo: function () { var r = this.rec; return r ? [r.email, r.employeeCode, r.isActive ? 'ใช้งาน' : 'ปิดใช้งาน'].filter(Boolean).join(' · ') : ''; },
            sumRoles: function () { var self = this; return self.rec ? self.rec.roles.length + ' บทบาท' : ''; },
            sumOwners: function () { var r = this.rec; return !r ? '' : r.allOwners ? 'ทุก Storer' : r.ownerIds.length + ' ราย'; },
            scopeName: function (id) { var u = id && this.unitOf(id); return u ? TYPES[u.unitType] + ' · ' + u.name : 'ทั้งบริษัท'; },
            addRole: function () {
                var self = this, e = self.ent;
                if (!e.roleId) { self.err = 'เลือกบทบาท'; return; }
                if (self.rec.roles.some(function (x) { return x.roleId === e.roleId && x.scope === e.scope; })) { self.err = 'บทบาทนี้ในขอบเขตนี้มีอยู่แล้ว'; return; }
                if (e.from && e.to && e.to < e.from) { self.err = 'วันหมดอายุต้องไม่ก่อนวันเริ่ม'; return; }
                self.err = '';
                self.rec.roles.push(Object.assign({}, e));
                self.ent = blankEnt();
                self.$nextTick(function () { var f = self.$refs.entRole; if (f) f.focus(); });
            },
            delRole: function (i) {
                var self = this, x = self.rec.roles[i], r = self.roleOf(x.roleId);
                oms.ask({ title: 'เอาบทบาทออก?', message: 'เอา ' + (r ? r.name : '') + ' (' + self.scopeName(x.scope) + ') ออกจากผู้ใช้นี้ · มีผลเมื่อกดบันทึก', ok: 'เอาออก', danger: true })
                    .then(function (y) { if (y) self.rec.roles.splice(i, 1); });
            },
            roleExpired: function (x) { return x.to && x.to < new Date().toISOString().slice(0, 10); },
            ownerList: function () {
                var q = (this.ownerQ || '').toLowerCase();
                return this.cfg.owners.filter(function (o) { return !q || (o.code + ' ' + o.name).toLowerCase().indexOf(q) >= 0; });
            },
            hasOwner: function (id) { return this.rec.ownerIds.indexOf(id) >= 0; },
            flipOwner: function (id) { var a = this.rec.ownerIds, i = a.indexOf(id); if (i >= 0) a.splice(i, 1); else a.push(id); },
            validate: function () {
                var r = this.rec, e = {};
                if (!/^[^@\s]+@[^@\s]+\.[^@\s]+$/.test(r.email.trim())) e.email = 1;
                if (!r.fullName.trim()) e.fullName = 1;
                if (!r.allOwners && !r.ownerIds.length) e.owners = 1;
                if (!r.id && r.password && (r.password.length < 8 || !/[A-Z]/.test(r.password) || !/[a-z]/.test(r.password) || !/\d/.test(r.password))) e.password = 1;
                this.errs = e; return !Object.keys(e).length;
            },
            firstBadTab: function () { var e = this.errs; if (e.email || e.fullName) return 0; if (e.owners) return 2; if (e.password) return 3; return -1; },
            tabIcon: function (i) {
                var e = this.errs, r = this.rec; if (!r) return '';
                if (i === 0) return e.email || e.fullName ? 'ti-alert-circle er' : (r.email && r.fullName ? 'ti-circle-check ok' : '');
                if (i === 1) return r.roles.length ? 'ti-circle-check ok' : '';
                if (i === 2) return e.owners ? 'ti-alert-circle er' : '';
                if (i === 3) return e.password ? 'ti-alert-circle er' : '';
                return '';
            },
            locked: function () { var r = this.rec; return r && r.lockedUntil && new Date(r.lockedUntil + (/Z$/.test(r.lockedUntil) ? '' : 'Z')) > new Date(); },
            unlock: function () {
                var self = this;
                P.postJson('/Org/Users/Unlock/' + self.rec.id, {}).then(function () { oms.toast('ปลดล็อกแล้ว'); self.fetchRec(self.rec.id); self.load(); }).catch(function (e) { self.err = e.message; });
            },
            resetPw: function () {
                var self = this, r = self.rec;
                oms.ask({ title: 'ตั้งรหัสผ่านชั่วคราว?', message: 'สร้างรหัสผ่านชั่วคราวใหม่ให้ ' + (r.fullName || r.email) + ' รหัสเดิมใช้ไม่ได้ทันที และต้องเปลี่ยนรหัสเมื่อเข้าระบบครั้งแรก', ok: 'สร้างรหัสใหม่', danger: true }).then(function (y) {
                    if (!y) return;
                    P.postJson('/Org/Users/ResetPassword/' + r.id, {}).then(function (j) { self.tempPw = j.tempPassword; oms.toast('สร้างรหัสผ่านชั่วคราวแล้ว'); }).catch(function (e) { self.err = e.message; });
                });
            },
            copyPw: function () { var self = this; if (navigator.clipboard) navigator.clipboard.writeText(self.tempPw).then(function () { oms.toast('คัดลอกรหัสผ่านแล้ว'); }); },
            effGroups: function () {
                var g = {}, out = [];
                (this.rec.effective || []).forEach(function (p) { if (!g[p.module]) { g[p.module] = []; out.push({ m: p.module, rows: g[p.module] }); } g[p.module].push(p); });
                return out;
            },
            modName: function (m) { return P.orgModName(m); }
        });
    };

    var MODS = { master: 'ข้อมูลหลัก', inventory: 'สต็อก', inbound: 'งานขาเข้า', outbound: 'งานขาออก', counts: 'ตรวจนับ', reports: 'รายงาน', security: 'องค์กรและสิทธิ์', oms: 'OMS', billing: 'ค่าบริการ', dashboard: 'แดชบอร์ด' };
    P.orgModName = function (m) { return MODS[String(m || '').toLowerCase()] || m; };
    var modGroup = function (p) { var m = String(p.module || '').toLowerCase(); return m.indexOf('oms') === 0 || /^OMS\./.test(p.code) ? 'oms' : m === 'security' || m === 'reports' ? 'sys' : 'wms'; };
    var FLAGS = [['view', 'ดู'], ['add', 'สร้าง'], ['edit', 'แก้ไข'], ['approve', 'อนุมัติ'], ['delete', 'ลบ'], ['export', 'ส่งออก']];

    // ================= บทบาทและสิทธิ์ =================
    window.orgRolesPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.orole.full', dataUrl: '/Org/Roles/Data', getUrl: '/Org/Roles/Get/', histUrl: '/Org/Roles/History/', saveUrl: '/Org/Roles/Save', histTab: 3 });
        var baseSave = base.save;
        return Object.assign(base, {
            cfg: cfg, mod: '', copyFrom: '', FLAGS: FLAGS, modName: P.orgModName,
            init: function () {
                var self = this, u = new URLSearchParams(location.search);
                P.keys = KEYS([['สิทธิ์', [['คลิกหัวคอลัมน์', 'เลือก / ยกเลิกทั้งคอลัมน์'], ['คลิกชื่อกลุ่ม', 'เลือก / ยกเลิกทั้งกลุ่ม']]]]);
                P.ctx = function () { if (!self.open || !self.rec) return null; return self.isNew ? { rec: 'บทบาทใหม่', isNew: true } : { rec: self.rec.code + ' · ' + self.rec.name }; };
                self.load().then(function () { if (u.get('id')) self.fetchRec(u.get('id')); });
            },
            params: function () { var p = { page: this.page, size: this.size }; if (this.q) p.q = this.q; if (this.status) p.status = this.status; return p; },
            tabs: function () { var t = ['ข้อมูลบทบาท', 'สิทธิ์', 'ผู้ใช้']; if (!this.isNew) t.push('ประวัติ'); return t; },
            ro: function () { return !!(this.rec && this.rec.isSystemRole); },
            readOnly: function () { return this.ro(); },
            drTitle: function () { var r = this.rec; return !r ? '' : this.isNew ? 'สร้างบทบาท' : r.name; },
            fromServer: function (d) {
                var r = d.role;
                return {
                    id: r.id, code: str(r.code), name: str(r.name), description: str(r.description), isActive: !!r.isActive, isSystemRole: !!r.isSystemRole,
                    userCount: r.userCount, updatedAt: r.updatedAt || r.createdAt, users: d.users || [],
                    perms: d.perms.map(function (p) { return Object.assign({}, p); })
                };
            },
            payload: function () {
                var r = this.rec;
                return {
                    id: r.id || null, code: r.code.trim().toUpperCase(), name: r.name.trim(), description: nul(r.description), isActive: r.isActive,
                    perms: r.perms.filter(function (p) { return p.view || p.add || p.edit || p.approve || p.delete || p.export; })
                        .map(function (p) { return { functionId: p.functionId, view: !!p.view, add: !!p.add, edit: !!p.edit, approve: !!p.approve, delete: !!p.delete, export: !!p.export }; })
                };
            },
            carry: function () { return null; },
            newRole: function (src) {
                var self = this;
                return P.getJson('/Org/Roles/Blank').then(function (blank) {
                    if (src) blank.forEach(function (p) { var s = src.perms.find(function (x) { return x.functionId === p.functionId; }); if (s) FLAGS.forEach(function (f) { p[f[0]] = !!s[f[0]]; }); });
                    self.startNew({
                        id: null, code: src ? (src.code + '_COPY').slice(0, 50) : '', name: src ? src.name + ' (สำเนา)' : '', description: src ? src.description : '',
                        isActive: true, isSystemRole: false, userCount: 0, users: [], perms: blank
                    });
                    if (src) self.tab = 1;
                });
            },
            add: function () { var self = this; self.guard().then(function (y) { if (y) self.newRole(null); }); },
            duplicate: function () { var self = this, src = JSON.parse(JSON.stringify(self.rec)); self.guard().then(function (y) { if (y) self.newRole(src); }); },
            afterOpen: function () { this.copyFrom = ''; },
            subText: function () {
                var r = this.rec; if (!r) return '';
                var s = r.isSystemRole ? 'บทบาทของระบบ · แก้ไขไม่ได้' : 'บทบาทที่สร้างเอง';
                return this.isNew ? s + ' · ร่างใหม่' : s + ' · ' + r.userCount + ' คน' + (r.updatedAt ? ' · แก้ล่าสุด ' + when(r.updatedAt) : '');
            },
            sumInfo: function () { var r = this.rec; return r ? [r.code, r.isActive ? 'ใช้งาน' : 'ปิดใช้งาน'].filter(Boolean).join(' · ') : ''; },
            sumPerms: function () { var r = this.rec; return r ? r.perms.filter(function (p) { return p.view; }).length + ' / ' + r.perms.length + ' เมนู' : ''; },
            shown: function () { var m = this.mod; return this.rec ? this.rec.perms.filter(function (p) { return !m || modGroup(p) === m; }) : []; },
            groups: function () {
                var g = {}, out = [];
                this.shown().forEach(function (p) { if (!g[p.module]) { g[p.module] = []; out.push({ m: p.module, rows: g[p.module] }); } g[p.module].push(p); });
                return out;
            },
            // group header rows + function rows, flat (one <tr> per item for x-for)
            permRows: function () {
                var out = [];
                this.groups().forEach(function (g) { out.push({ k: 'g:' + g.m, g: g }); g.rows.forEach(function (p) { out.push({ k: p.functionId, p: p }); }); });
                return out;
            },
            // tri-state: 'on' | 'some' | ''
            colState: function (rows, f) {
                var n = rows.filter(function (p) { return p[f]; }).length;
                return n === 0 ? '' : n === rows.length ? 'on' : 'some';
            },
            rowsState: function (rows) {
                var all = 0, on = 0;
                rows.forEach(function (p) { FLAGS.forEach(function (f) { all++; if (p[f[0]]) on++; }); });
                return on === 0 ? '' : on === all ? 'on' : 'some';
            },
            setFlag: function (p, f, v) {
                if (this.ro()) return;
                p[f] = v;
                if (f === 'view' && !v) FLAGS.forEach(function (x) { p[x[0]] = false; });   // no view = nothing else
                if (f !== 'view' && v) p.view = true;                                          // anything else needs view
            },
            setCol: function (rows, f) { var self = this, v = self.colState(rows, f) !== 'on'; rows.forEach(function (p) { self.setFlag(p, f, v); }); },
            setRows: function (rows) { var self = this, v = self.rowsState(rows) !== 'on'; rows.forEach(function (p) { FLAGS.forEach(function (f) { self.setFlag(p, f[0], v); }); }); },
            doCopy: function () {
                var self = this, id = self.copyFrom; if (!id) return;
                var src = self.cfg.roles.find(function (r) { return r.id === id; });
                oms.ask({ title: 'คัดลอกสิทธิ์?', message: 'แทนที่สิทธิ์ทั้งหมดของบทบาทนี้ด้วยสิทธิ์ของ ' + (src ? src.name : '') + ' (มีผลเมื่อกดบันทึก)', ok: 'คัดลอกสิทธิ์' }).then(function (y) {
                    if (!y) { self.copyFrom = ''; return; }
                    P.getJson('/Org/Roles/Get/' + id).then(function (d) {
                        self.rec.perms.forEach(function (p) { var s = d.perms.find(function (x) { return x.functionId === p.functionId; }); FLAGS.forEach(function (f) { p[f[0]] = !!(s && s[f[0]]); }); });
                        self.copyFrom = ''; oms.toast('คัดลอกสิทธิ์จาก ' + d.role.name + ' แล้ว');
                    }).catch(function (e) { oms.toast(e.message); });
                });
            },
            validate: function () {
                var r = this.rec, e = {};
                if (!/^[A-Za-z0-9_\-]{2,50}$/.test(r.code.trim())) e.code = 1; if (!r.name.trim()) e.name = 1;
                this.errs = e; return !Object.keys(e).length;
            },
            firstBadTab: function () { return Object.keys(this.errs).length ? 0 : -1; },
            tabIcon: function (i) { var e = this.errs; if (i === 0 && Object.keys(e).length) return 'ti-alert-circle er'; return ''; },
            save: function (andNew) { if (this.ro()) { this.err = 'บทบาทของระบบแก้ไขไม่ได้ ใช้ "คัดลอกเป็นบทบาทใหม่"'; return; } return baseSave.call(this, andNew); },
            remove: function () {
                var self = this, r = self.rec;
                oms.ask({ title: 'ลบบทบาท?', message: 'ลบบทบาท ' + r.name + ' และสิทธิ์ทั้งหมดของบทบาทนี้ ลบแล้วเรียกคืนไม่ได้', ok: 'ลบบทบาท', danger: true }).then(function (y) {
                    if (!y) return;
                    P.postJson('/Org/Roles/Delete/' + r.id, {}).then(function () {
                        oms.toast('ลบบทบาท ' + r.name + ' แล้ว');
                        self.orig = JSON.stringify(self.payload()); self.open = false; self.stale = true; self.load();
                    }).catch(function (e) { self.err = e.message; });
                });
            }
        });
    };
})();
