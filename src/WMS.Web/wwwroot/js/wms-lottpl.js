// Lot attribute templates (Lot 1-10 per Storer). Built on wmsPage.listPane (wms-master.js).
// Fields: system keys ExpiryDate / ManufactureDate / SupplierLotNumber + Attr01..Attr10.
// Mode = at receive (Hidden / Optional / Required); OutboundMode = on order lines as allocation match criteria.
(function () {
    'use strict';
    var P = window.wmsPage = window.wmsPage || {};
    var str = function (v) { return v == null ? '' : String(v); };
    var nul = function (v) { return v === '' || v == null ? null : v; };
    var KEYS = [['ExpiryDate', 'วันหมดอายุ', 'Expiry date', 'Date', 'ช่องระบบ · ใช้กับ FEFO'], ['ManufactureDate', 'วันผลิต', 'Mfg date', 'Date', 'ช่องระบบ'],
        ['SupplierLotNumber', 'Lot ผู้ผลิต', 'Supplier lot', 'Text', 'ช่องระบบ']];
    for (var n = 1; n <= 10; n++) KEYS.push(['Attr' + (n < 10 ? '0' : '') + n, '', '', 'Text', 'Lottable' + (n < 10 ? '0' : '') + n]);
    var TYPES = [['Text', 'ข้อความ'], ['Number', 'ตัวเลข'], ['Date', 'วันที่'], ['List', 'รายการ']];
    var MODES = [['Hidden', 'ซ่อน'], ['Optional', 'ไม่บังคับ'], ['Required', 'บังคับ']];
    function keyLabel(k) { return /^Attr\d\d$/.test(k) ? 'Lot ' + (+k.slice(4)) : k; }
    function blankRows() {
        return KEYS.map(function (k, i) { return { key: k[0], label: '', labelEn: '', type: k[3], mode: 'Hidden', outMode: 'Hidden', list: '', pattern: '', max: '', search: false, sort: i + 1, sys: k[4], defLabel: k[1], defEn: k[2] }; });
    }

    window.lotTplPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.lottpl.full', dataUrl: '/Master/LotTemplates/Data', getUrl: '/Master/LotTemplates/Get/', histUrl: '/Master/LotTemplates/History/', saveUrl: '/Master/LotTemplates/Save', histTab: 2 });
        return Object.assign(base, {
            cfg: cfg, ownerF: '', types: TYPES, modes: MODES, keyLabel: keyLabel,
            init: function () {
                var self = this, u = new URLSearchParams(location.search);
                self.q = u.get('q') || '';
                P.ctx = function () { if (!self.open || !self.rec) return null; return self.isNew ? { rec: 'แม่แบบใหม่', isNew: true } : { rec: self.rec.code + ' · ' + self.rec.name }; };
                self.load().then(function () { if (u.get('id')) self.fetchRec(u.get('id')); else if (u.get('new')) self.add(); });
            },
            params: function () {
                var p = { page: this.page, size: this.size };
                if (this.q) p.q = this.q; if (this.status) p.status = this.status;
                if (this.ownerF === 'shared') p.shared = true; else if (this.ownerF) p.owner = this.ownerF;
                return p;
            },
            tabs: function () { var t = ['แม่แบบ', 'ช่องข้อมูล Lot']; if (!this.isNew) t.push('ประวัติ'); return t; },
            ownerOf: function (id) { return this.cfg.owners.find(function (o) { return o.id === id; }); },
            fromServer: function (j) {
                var t = j.template, rows = blankRows();
                (t.fields || []).forEach(function (f) {
                    var r = rows.find(function (x) { return x.key === f.fieldKey; }); if (!r) return;
                    Object.assign(r, { label: str(f.label), labelEn: str(f.labelEn), type: f.dataType, mode: f.mode, outMode: f.outboundMode || 'Hidden',
                        list: str(f.listValues), pattern: str(f.pattern), max: f.maxLength == null ? '' : String(f.maxLength), search: !!f.isSearchable, sort: f.sortOrder });
                });
                rows.sort(function (a, b) { return a.sort - b.sort; });
                return { id: t.id, code: str(t.code), name: str(t.name), description: str(t.description), isActive: !!t.isActive, ownerId: str(t.ownerId),
                    ownerDefault: !!j.isOwnerDefault, skuCount: t.skuCount || 0, storerDefaultCount: t.storerDefaultCount || 0, rows: rows };
            },
            payload: function () {
                var r = this.rec;
                return {
                    id: r.id || null, code: r.code.trim(), name: r.name.trim(), description: nul(r.description), isActive: r.isActive, ownerId: nul(r.ownerId),
                    ownerDefault: !!r.ownerId && r.ownerDefault,
                    fields: r.rows.filter(function (x) { return x.mode !== 'Hidden' || x.label.trim(); }).map(function (x, i) {
                        return { fieldKey: x.key, label: x.label.trim() || x.defLabel || keyLabel(x.key), labelEn: nul(x.labelEn.trim()), dataType: x.type,
                            mode: x.mode, outboundMode: x.mode === 'Hidden' ? 'Hidden' : x.outMode, listValues: x.type === 'List' ? nul(x.list.split('|').map(function (s) { return s.trim(); }).filter(Boolean).join('|')) : null,
                            pattern: x.type === 'Text' ? nul(x.pattern.trim()) : null, maxLength: x.type === 'Text' && x.max !== '' ? Number(x.max) : null, isSearchable: !!x.search, sortOrder: i + 1 };
                    })
                };
            },
            carry: function () { return { ownerId: this.rec.ownerId }; },
            add: function (carry) {
                var self = this;
                var go = function () {
                    var rows = blankRows();
                    rows[0].mode = 'Optional'; rows[0].label = 'วันหมดอายุ'; rows[0].labelEn = 'Expiry date';
                    self.startNew({ id: null, code: '', name: '', description: '', isActive: true, ownerId: (carry && carry.ownerId) || '', ownerDefault: true, skuCount: 0, storerDefaultCount: 0, rows: rows });
                };
                if (carry) return go();
                self.guard().then(function (y) { if (y) go(); });
            },
            setMode: function (x, m) { x.mode = m; if (m === 'Hidden') x.outMode = 'Hidden'; if (m !== 'Hidden' && !x.label.trim()) { x.label = x.defLabel || ''; x.labelEn = x.labelEn || x.defEn || ''; } },
            setOut: function (x, m) { if (x.mode !== 'Hidden') x.outMode = m; },
            fixedType: function (x) { return x.key === 'ExpiryDate' || x.key === 'ManufactureDate'; },
            move: function (i, d) { var r = this.rec.rows, j = i + d; if (j < 0 || j >= r.length) return; var t = r[i]; r.splice(i, 1); r.splice(j, 0, t); },
            onCount: function () { return this.rec ? this.rec.rows.filter(function (x) { return x.mode !== 'Hidden'; }).length : 0; },
            reqCount: function () { return this.rec ? this.rec.rows.filter(function (x) { return x.mode === 'Required'; }).length : 0; },
            outCount: function () { return this.rec ? this.rec.rows.filter(function (x) { return x.mode !== 'Hidden' && x.outMode !== 'Hidden'; }).length : 0; },
            subText: function () {
                var r = this.rec; if (!r) return '';
                var who = r.ownerId ? 'เจ้าของสินค้า ' + ((this.ownerOf(r.ownerId) || {}).code || '') + (r.ownerDefault ? ' (ค่าเริ่มต้น)' : '') : 'แม่แบบกลาง ใช้ได้ทุก Storer';
                return this.isNew ? who + ' · ร่างใหม่' : who + ' · ใช้กับ ' + r.skuCount + ' SKU · ค่าเริ่มต้นของ ' + r.storerDefaultCount + ' Storer';
            },
            sumInfo: function () { var r = this.rec; if (!r) return ''; return [r.code, r.name, r.ownerId ? (this.ownerOf(r.ownerId) || {}).code : 'ใช้ร่วม', r.isActive ? 'ใช้งาน' : 'ระงับ'].filter(Boolean).join(' · '); },
            sumFields: function () { return this.onCount() + ' ช่อง · บังคับตอนรับ ' + this.reqCount() + ' · ใช้ตอนสั่งออก ' + this.outCount(); },
            ownerText: function (r) { return r.ownerId ? r.ownerCode : ''; },
            validate: function () {
                var r = this.rec, e = {};
                if (!r.code.trim()) e.code = 1; if (!r.name.trim()) e.name = 1;
                r.rows.forEach(function (x, i) {
                    if (x.mode === 'Hidden') return;
                    if (!x.label.trim()) e['lb' + i] = 1;
                    if (x.type === 'List' && !x.list.split('|').some(function (s) { return s.trim(); })) e['ls' + i] = 1;
                    if (x.type === 'Text' && x.max !== '' && !(Number(x.max) >= 1 && Number(x.max) <= 100)) e['mx' + i] = 1;
                    if (x.type === 'Text' && x.pattern && x.max !== '' && Number(x.max) < x.pattern.length) e['mx' + i] = 1;
                });
                if (!r.rows.some(function (x) { return x.mode !== 'Hidden'; })) e.none = 1;
                this.errs = e; return Object.keys(e).length === 0;
            },
            firstBadTab: function () { var e = this.errs; if (e.code || e.name) return 0; return Object.keys(e).length ? 1 : -1; },
            tabIcon: function (i) {
                var e = this.errs, r = this.rec; if (!r) return '';
                if (i === 0) return e.code || e.name ? 'ti-alert-circle er' : '';
                if (i === 1) return Object.keys(e).some(function (k) { return /^(lb|ls|mx)\d|none/.test(k); }) ? 'ti-alert-circle er' : '';
                return '';
            },
            del: function () {
                var self = this;
                oms.ask({ title: 'ลบแม่แบบ ' + self.rec.code + '?', message: 'ลบได้เฉพาะแม่แบบที่ไม่มี Storer หรือ SKU ใช้อยู่', ok: 'ลบแม่แบบ', cancel: 'ยกเลิก', danger: true }).then(function (y) {
                    if (!y) return;
                    P.postJson('/Master/LotTemplates/Delete/' + self.rec.id, {}).then(function () { oms.toast('ลบ ' + self.rec.code + ' แล้ว'); self.orig = JSON.stringify(self.payload()); self.open = false; self.load(); })
                        .catch(function (e) { self.err = e.message; });
                });
            }
        });
    };
})();
