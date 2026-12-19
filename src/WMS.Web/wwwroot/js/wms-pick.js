// Pick jobs page: list -> pane like every WMS list page. Data + actions: OutboundPicksController.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var fmt = function (n) { return n == null || n === '' ? '' : Number(n).toLocaleString('en-US', { maximumFractionDigits: 4 }); };
    var utc = function (d) { return new Date(/Z$|[+-]\d\d:\d\d$/.test(d) ? d : d + 'Z'); };
    var dd = function (d) { if (!d) return ''; var x = utc(d); return ('0' + x.getDate()).slice(-2) + '/' + ('0' + (x.getMonth() + 1)).slice(-2); };
    var hm = function (d) { return d ? utc(d).toLocaleTimeString('th-TH', { hour: '2-digit', minute: '2-digit' }) : ''; };
    var ST = { Pending: ['รอหยิบ', 'mute'], InProgress: ['กำลังหยิบ', 'info'], PartiallyPicked: ['หยิบไม่ครบ', 'warn'], Picked: ['หยิบครบ', 'ok'], Cancelled: ['ยกเลิก', 'mute'] };
    var LN = { Pending: ['รอหยิบ', 'mute'], Picked: ['หยิบแล้ว', 'ok'], Short: ['ขาด', 'warn'], Skipped: ['ข้าม', 'error'] };
    var TY = { single: ['ใบเดียว', 'ti-file'], batch: ['รวมออเดอร์', 'ti-stack-2'], zone: ['แยกโซน', 'ti-layout-grid'] };

    window.pickPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.pick.full', dataUrl: '/Outbound/Picks/Data', getUrl: '/Outbound/Picks/Get/', histUrl: '', saveUrl: '', histTab: -1 });
        var baseKey = base.listKey;
        return Object.assign(base, {
            listKey: function (e) {
                var self = this;
                if (self.open && self.rec && e.altKey && (e.key === 's' || e.key === 'S') && !document.querySelector('.mdl, .kb, .snp')) {
                    e.preventDefault();
                    var pick = null, first = null;
                    self.rec.lines.forEach(function (l) { l.splits.forEach(function (sp) { if (!sp.sn) return; if (!first) first = [l, sp]; if (!pick && (self.lineIdx === l.seq || sp.sn.have < sp.sn.need)) pick = [l, sp]; }); });
                    pick = pick || first; if (pick) self.openSn(pick[0], pick[1]);
                    return;
                }
                baseKey.call(self, e);
            },
            cfg: cfg, stage: 'open', other: '', type: '', picker: '', zone: '', counts: {}, pickers: cfg.pickers || [], lf: 'all', lineIdx: -1,
            FILTERS: ['q', 'type', 'picker', 'zone'],
            gen: { open: false, c: {}, p: null, slow: false, busy: false }, src: { channels: [], carriers: [] }, asg: { open: false, ids: [], picker: '' },
            strategies: [],
            applyStrategy: function () {
                var c = this.gen.c, s = this.strategies.filter(function (x) { return x.id === c.strategy; })[0];
                if (!s) { s = this.strategies.filter(function (x) { return x.isDefault; })[0]; c.method = ''; }
                else c.method = s.v.method === 'auto' ? '' : s.v.method;
                if (s) { c.maxOrders = s.v.maxOrders; c.maxQty = s.v.maxQty; c.byCarrier = s.v.byCarrier; c.byZone = s.v.noCross; }
                c.touched = false; this.preview();
            },
            printSheet: function (mode) { window.open('/Outbound/Picks/Print/' + this.rec.head.id + '?mode=' + mode, '_blank'); },
            printSel: function () { this.sel.slice(0, 10).forEach(function (id) { window.open('/Outbound/Picks/Print/' + id, '_blank'); }); },
            init: function () {
                var self = this;
                P.keys = [['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิดงาน'], ['N', 'สร้างงานหยิบ']]], ['แผง', [['F11', 'เต็มจอ ↔ แผงข้าง'], ['Alt+↑ / Alt+↓', 'งานก่อนหน้า / ถัดไป'], ['Ctrl+1..4', 'ไปส่วนที่ 1..4'], ['Esc', 'ปิด']]]];
                P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.no } : null; };
                var u = new URLSearchParams(location.search), id = u.get('id');
                self.load().then(function () { if (id) self.fetchRec(id); if (u.get('gen')) self.openGen(); });
            },
            params: function () { var p = { tab: this.stage, page: this.page, size: this.size }; if (this.q) p.q = this.q; if (this.type) p.type = this.type; if (this.picker) p.picker = this.picker; if (this.zone) p.zone = this.zone; return p; },
            kpi: function (k) { var c = this.counts; if (k === 'open') return (c.Pending || 0) + (c.InProgress || 0) + (c.PartiallyPicked || 0); return c[{ wait: 'Pending', run: 'InProgress', short: 'PartiallyPicked', done: 'Picked', cancel: 'Cancelled' }[k]] || 0; },
            setTab: function (k) { this.stage = k; if (k !== 'cancel') this.other = ''; this.search(); },
            fmt: fmt, dd: dd, hm: hm,
            utcY: function (d) { return d ? utc(d).getFullYear() : ''; },
            ago: function (d) { var m = Math.round((new Date() - utc(d)) / 60000); return m < 60 ? m + ' นาทีก่อน' : Math.floor(m / 60) + ' ชม. ' + (m % 60) + ' น. ก่อน'; },
            pct: function (a, b) { return b > 0 ? Math.min(100, Math.round(a / b * 100)) : 0; },
            sum: function (k) { return this.rows.reduce(function (a, r) { return a + (Number(r[k]) || 0); }, 0); },
            dueCls: function (d) { if (!d) return ''; var h = (utc(d) - new Date()) / 36e5; return h < 0 ? 'late' : h < 24 ? 'soon' : ''; },
            dueText: function (d) {
                if (!d) return '—'; var h = (utc(d) - new Date()) / 36e5;
                if (h < 0) return 'เลย ' + (h > -24 ? Math.ceil(-h) + ' ชม.' : Math.ceil(-h / 24) + ' วัน');
                if (h < 24) return 'อีก ' + Math.max(1, Math.floor(h)) + ' ชม.';
                return dd(d) + ' ' + hm(d);
            },
            stLabel: function (s) { return (ST[s] || [s])[0]; }, stChip: function (s) { return (ST[s] || ['', 'mute'])[1]; },
            lnLabel: function (s) { return (LN[s] || [s])[0]; }, lnChip: function (s) { return (LN[s] || ['', 'mute'])[1]; },
            typeLabel: function (t) { return (TY[t] || [t])[0]; }, typeIco: function (t) { return (TY[t] || ['', 'ti-file'])[1]; },
            badge: function (code, name) { return window.shipBadge ? shipBadge.channel(code, name, 'icon') : ''; },
            carrierBadge: function (c) { return !c ? '—' : window.shipBadge ? shipBadge.carrier(c) : c; },
            fromServer: function (j) { j.id = j.id || j.head.id; j.head.picker = j.head.picker || ''; j.head.pickerId = j.head.pickerId || ''; return j; },
            payload: function () { return this.rec ? { pickerId: this.rec.head.pickerId } : {}; },
            loadHistory: function () { }, afterOpen: function () { this.lineIdx = -1; this.lf = 'all'; }, validate: function () { return true; },
            save: function () {
                var self = this; if (!this.dirty()) return;
                var id = this.rec.head.id, pid = this.rec.head.pickerId || null;
                P.postJson('/Outbound/Picks/Assign', { ids: [id], pickerId: pid }).then(function () {
                    oms.toast('มอบหมาย ' + self.rec.head.no + ' ให้ ' + (self.pickerName(pid) || 'คิวกลาง') + ' แล้ว');
                    self.orig = JSON.stringify(self.payload()); self.load(id); self.fetchRec(id);
                }).catch(function (e) { oms.toast(e.message); });
            },
            pickerName: function (id) { var p = this.pickers.filter(function (x) { return x.id === id; })[0]; return p ? p.name : ''; },
            add: function () { this.openGen(); },
            tabs: function () { return ['งานหยิบ', 'รายการหยิบ', 'ออเดอร์ในงาน', 'ประวัติ']; },
            canEdit: function () { return this.rec && /Pending|InProgress/.test(this.rec.head.status); },
            subText: function () { var h = this.rec && this.rec.head; return h ? this.typeLabel(h.type) + ' · ' + h.orders + ' ออเดอร์ · ' + h.locs + ' ตำแหน่ง · คลัง ' + (cfg.wh || '') : ''; },
            viewLines: function () { var f = this.lf; return this.rec ? this.rec.lines.filter(function (l) { return f === 'all' || (f === 'todo' && l.status === 'Pending') || (f === 'short' && /Short|Skipped/.test(l.status)); }) : []; },
            lineCnt: function (s) { return this.rec ? this.rec.lines.filter(function (l) { return l.status === s; }).length : 0; },
            reload: function () { var self = this, id = self.rec && self.rec.head.id; self.load(id); if (id && self.open) self.fetchRec(id); },
            assignAsk: function () { this.asg = { open: true, ids: this.sel.slice(), picker: '' }; },
            assignRun: function () {
                var self = this, a = self.asg;
                P.postJson('/Outbound/Picks/Assign', { ids: a.ids, pickerId: a.picker || null }).then(function (r) {
                    self.asg.open = false; oms.toast('มอบหมาย ' + r.n + ' งานให้ ' + (self.pickerName(a.picker) || 'คิวกลาง') + ' แล้ว'); self.clearSel(); self.reload();
                }).catch(function (e) { oms.toast(e.message); });
            },
            cancelAsk: function (what) {
                var self = this, ids = self.open && self.rec && what === self.rec.head.no ? [self.rec.head.id] : self.sel.slice();
                oms.ask({ title: 'ยกเลิก ' + what + '?', message: 'ออเดอร์ในงานจะกลับเป็น "จัดสรรแล้ว" เพื่อสร้างงานหยิบใหม่ได้ ของที่หยิบไปแล้วต้องเก็บคืนช่อง', ok: 'ยกเลิกงาน', cancel: 'ไม่ใช่ตอนนี้', danger: true })
                    .then(function (y) {
                        if (!y) return;
                        P.postJson('/Outbound/Picks/Cancel', { ids: ids, reason: 'ยกเลิกจากหน้าหยิบสินค้า' }).then(function (r) {
                            oms.toast('ยกเลิก ' + r.n + ' งานแล้ว' + (r.errors && r.errors.length ? ' · ' + r.errors.length + ' งานยกเลิกไม่ได้: ' + r.errors[0] : ''));
                            self.clearSel(); self.reload();
                        }).catch(function (e) { oms.toast(e.message); });
                    });
            },
            // ---- serial scan per order line (SKUs set to scan at pick) ----
            snCol: function () { return !!(this.rec && this.rec.lines.some(function (l) { return l.splits.some(function (s) { return s.sn; }); })); },
            snCls: function (s) { return s.sn.have >= s.sn.need ? 'grn' : 'amb'; },
            snSum: function () {
                if (!this.snCol()) return '';
                var have = 0, need = 0;
                this.rec.lines.forEach(function (l) { l.splits.forEach(function (s) { if (s.sn) { have += s.sn.have; need += s.sn.need; } }); });
                return 'Serial ' + have.toLocaleString() + ' / ' + need.toLocaleString();
            },
            snMissing: function () {
                var n = 0; if (!this.rec) return 0;
                this.rec.lines.forEach(function (l) { l.splits.forEach(function (s) { if (s.sn && s.sn.have < s.sn.need) n++; }); });
                return n;
            },
            openSn: function (l, s) {
                var self = this, h = self.rec.head, lid = s.lineId;
                window.dispatchEvent(new CustomEvent('sn-open', { detail: {
                    key: 'pk:' + lid, title: 'Serial · ' + l.code, sub: h.no + ' · ' + s.so + (s.tote ? ' · ตะกร้า ' + s.tote : '') + ' · ช่อง ' + l.loc + ' · ' + l.name,
                    need: s.sn.need, count: s.sn.have, canEdit: self.canEdit(), allowPaste: s.sn.paste, oneByOne: true,
                    hint: ({ Strict: 'ต้องเป็น Serial ที่รับเข้าและอยู่ในคลัง', Warn: 'Serial ที่ไม่เคยรับเข้าจะเตือน', None: '' })[s.sn.check] || '',
                    url: '/Outbound/Picks/Serials/' + lid, listUrl: '/Outbound/Picks/Serials/' + lid, removeUrl: '/Outbound/Picks/Serials/' + lid + '/Remove',
                    onCount: function (c) { s.sn.have = c; },
                    onClose: function () { var q = self.$refs.body && self.$refs.body.querySelector('tr[data-id="' + l.seq + '"] .snb'); if (q) q.focus(); }
                } }));
            },
            confirmAll: function () {
                var self = this, h = self.rec.head;
                if (self.snMissing()) { oms.toast('ยังยิง Serial ไม่ครบ ' + self.snMissing() + ' รายการ · กดปุ่ม Serial ในแท็บรายการหยิบ'); self.goTab && self.goTab(1); return; }
                oms.ask({ title: 'ยืนยันหยิบครบทั้งงาน ' + h.no + '?', message: 'ใช้เมื่อหยิบด้วยใบหยิบกระดาษ (ไม่ได้สแกนมือถือ) ทุกรายการจะถูกบันทึกว่าหยิบครบตามจำนวน สต็อกจะถูกตัดทันที', ok: 'ยืนยันหยิบครบ', cancel: 'ยังก่อน' })
                    .then(function (y) {
                        if (!y) return;
                        P.postJson('/Outbound/Picks/Confirm', { id: h.id }).then(function (r) { oms.toast('บันทึกหยิบครบ ' + r.n + ' ออเดอร์แล้ว'); self.reload(); })
                            .catch(function (e) { oms.toast(e.message); });
                    });
            },
            reallocate: function () {
                var self = this, h = self.rec.head;
                P.postJson('/Outbound/Picks/Reallocate', { id: h.id }).then(function (r) { oms.toast('ส่งส่วนที่ขาดกลับไปจัดสรรใหม่ ' + r.n + ' ออเดอร์'); self.reload(); })
                    .catch(function (e) { oms.toast(e.message); });
            },
            openGen: function () {
                var self = this;
                self.gen.open = true; self.gen.p = null;
                self.gen.c = { strategy: '', channel: '', carrier: '', until: '', kind: '', method: '', maxOrders: 12, maxQty: 60, byCarrier: true, byZone: false, picker: '' };
                Promise.all([P.getJson('/Outbound/Strategies/Options?kind=pick'), P.getJson('/Outbound/Picks/Sources')]).then(function (a) {
                    self.strategies = a[0]; self.src = a[1]; self.applyStrategy();
                }).catch(function (e) { oms.toast(e.message); });
            },
            genBody: function () {
                var c = this.gen.c;
                return { strategyId: c.strategy || null, method: c.method || null, maxOrders: c.maxOrders || null, maxQty: c.maxQty || null, byCarrier: !!c.byCarrier, noCross: !!c.byZone,
                    channel: c.channel || null, carrier: c.carrier || null, until: c.until ? new Date(c.until).toISOString() : null, kind: c.kind || null, pickerId: c.picker || null };
            },
            preview: function () {
                var self = this;
                var p = P.postJson('/Outbound/Picks/Preview', self.genBody());
                P.slow(p, function (v) { self.gen.slow = v; });
                p.then(function (j) { self.gen.p = j; }).catch(function (e) { oms.toast(e.message); });
            },
            create: function () {
                var self = this; if (self.gen.busy) return;
                self.gen.busy = true;
                P.postJson('/Outbound/Picks/Create', self.genBody()).then(function (r) {
                    self.gen.open = false; self.stage = 'open';
                    oms.toast('สร้าง ' + r.jobs + ' งานหยิบ (' + r.orders + ' ออเดอร์) แล้ว');
                    self.search(); if (r.jobs === 1 && r.first) self.fetchRec(r.first);
                }).catch(function (e) { oms.toast(e.message); }).finally(function () { self.gen.busy = false; });
            }
        });
    };
})();
