// Loads (truck trips) page: list -> pane, create-load dialog, add/remove orders, manifest, depart, cancel.
// Data + actions: OutboundShippingController (/Outbound/Loads/*).
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var utc = function (d) { return new Date(/Z$|[+-]\d\d:\d\d$/.test(d) ? d : d + 'Z'); };
    var ST = { Planned: ['วางแผน', 'mute'], Loading: ['กำลังโหลด', 'info'], Closed: ['ปิดรถ รอส่งมอบ', 'warn'], Departed: ['รถออกแล้ว', 'ok'], Cancelled: ['ยกเลิก', 'mute'] };
    window.loadPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.load.full', dataUrl: '/Outbound/Loads/Data', getUrl: '/Outbound/Loads/Get/', histUrl: '', saveUrl: '/Outbound/Loads/Save', histTab: -1 });
        return Object.assign(base, P.shipCommon, {
            cfg: cfg, stage: 'today', other: '', carrier: '', dock: '', counts: {}, cf: 'all',
            FILTERS: ['q', 'carrier', 'dock'],
            gen: { open: false, c: {}, p: null, slow: false, busy: false },
            adder: { open: false, rows: [], sel: [] },
            init: function () {
                var self = this;
                P.keys = [['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิดรอบรถ'], ['N', 'สร้างรอบรถ']]], ['แผง', [['F11', 'เต็มจอ ↔ แผงข้าง'], ['Alt+↑ / Alt+↓', 'ก่อนหน้า / ถัดไป'], ['Ctrl+1..4', 'ไปส่วนที่ 1..4'], ['Esc', 'ปิด']]]];
                P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.no } : null; };
                var id = new URLSearchParams(location.search).get('id');
                self.load().then(function () { if (id) self.fetchRec(id); });
            },
            params: function () { var p = { tab: this.stage, page: this.page, size: this.size }; if (this.q) p.q = this.q; if (this.carrier) p.carrier = this.carrier; if (this.dock) p.dock = this.dock; return p; },
            kpi: function (k) {
                var c = this.counts, g = function (a) { return a.reduce(function (s, x) { return s + (c[x] || 0); }, 0); };
                return g({ today: ['Planned', 'Loading', 'Closed', 'Departed'], plan: ['Planned'], run: ['Loading'], closed: ['Closed'], gone: ['Departed'] }[k] || []);
            },
            setTab: function (k) { this.stage = k; if (k !== 'cancel') this.other = ''; this.search(); },
            pct: function (a, b) { return b > 0 ? Math.min(100, Math.round(a / b * 100)) : 0; },
            stLabel: function (s) { return (ST[s] || [s])[0]; }, stChip: function (s) { return (ST[s] || ['', 'mute'])[1]; },
            fromServer: function (j) { j.id = j.id || j.head.id; j.head.seal = j.head.seal || ''; j.head.dockId = j.head.dockId || ''; return j; },
            payload: function () { var h = this.rec ? this.rec.head : {}; return { dockId: h.dockId, plate: h.plate, driver: h.driver, phone: h.phone, seal: h.seal }; },
            loadHistory: function () { }, afterOpen: function () { this.cf = 'all'; }, validate: function () { return true; },
            save: function () {
                var self = this; if (!this.rec || !this.dirty() || this.saving) return;
                var b = this.payload(); b.id = this.rec.id; b.dockId = b.dockId || null; this.saving = true;
                P.postJson('/Outbound/Loads/Save', b).then(function () { self.saving = false; oms.toast('บันทึก ' + self.rec.head.no + ' แล้ว'); self.orig = JSON.stringify(self.payload()); self.reload(); })
                    .catch(function (e) { self.saving = false; self.err = e.message; oms.toast(e.message); });
            },
            reload: function () { var self = this, id = this.rec && this.rec.id; return this.load().then(function () { if (id) self.fetchRec(id); }); },
            act: function (url, body, msg) { var self = this; return P.postJson(url, body).then(function (r) { if (msg) oms.toast(typeof msg === 'function' ? msg(r) : msg); self.reload(); return r; }).catch(function (e) { oms.toast(e.message); }); },
            openAdd: function () {
                var self = this, h = this.rec.head; this.adder = { open: true, rows: [], sel: [] };
                P.getJson('/Outbound/Loads/Preview?' + new URLSearchParams({ kind: h.kind, carrier: h.carrier }).toString()).then(function (j) { self.adder.rows = j.rows; }).catch(function (e) { oms.toast(e.message); });
            },
            addRun: function () {
                var self = this, ids = this.adder.sel.slice();
                this.act('/Outbound/Shipments/AddToLoad', { loadId: this.rec.id, ids: ids }, function (r) { return 'เพิ่ม ' + r.n + ' ออเดอร์เข้า ' + self.rec.head.no; }).then(function () { self.adder.open = false; });
            },
            removeAsk: function (s) {
                var self = this;
                oms.ask({ title: 'เอา ' + s.so + ' ออกจากรอบรถ?', message: s.loaded ? 'มี ' + s.loaded + ' กล่องขึ้นรถไปแล้ว ต้องยกลงจากรถด้วย · ออเดอร์กลับเป็น "พร้อมโหลด"' : 'ออเดอร์กลับเป็น "พร้อมโหลด" รอรอบถัดไป', ok: 'เอาออก', cancel: 'ไม่ใช่ตอนนี้', danger: true })
                    .then(function (y) { if (y) self.act('/Outbound/Loads/Remove', { id: self.rec.id, shipId: s.id }, 'เอา ' + s.so + ' ออกจากรอบแล้ว'); });
            },
            add: function () { this.openGen(); },
            tabs: function () { return ['รอบรถ', 'กล่องที่ต้องขึ้นรถ', 'ออเดอร์ในรอบ', 'ประวัติ']; },
            canEdit: function () { return this.rec && /Planned|Loading/.test(this.rec.head.status); },
            viewCartons: function () { var f = this.cf; return this.rec ? this.rec.cartons.filter(function (c) { return f === 'all' || (f === 'todo' ? !c.loadedAt : !!c.loadedAt); }) : []; },
            printManifest: function () { window.open('/Outbound/Loads/Manifest/' + this.rec.head.id, '_blank'); },
            cancelAsk: function () {
                var self = this, no = this.rec.head.no;
                oms.ask({ title: 'ยกเลิกรอบรถ ' + no + '?', message: 'ออเดอร์ในรอบกลับเป็น "พร้อมโหลด" กล่องที่ขึ้นรถไปแล้วต้องยกลงมา', ok: 'ยกเลิกรอบ', cancel: 'ไม่ใช่ตอนนี้', danger: true })
                    .then(function (y) { if (y) self.act('/Outbound/Loads/Cancel', { id: self.rec.id }, 'ยกเลิก ' + no + ' แล้ว'); });
            },
            departAsk: function () {
                var self = this, h = this.rec.head;
                oms.ask({ title: 'ยืนยันส่งมอบ ' + h.no + '?', message: h.loaded + ' กล่อง ขึ้นรถ ' + (h.plate || '') + ' แล้ว · คนขับเซ็นใบส่งมอบแล้ว ออเดอร์ทั้งหมดจะเปลี่ยนเป็น "ส่งมอบแล้ว" และแจ้งส่งมอบพัสดุกลับไปที่ OMS', ok: 'ยืนยัน รถออก', cancel: 'ยังก่อน' })
                    .then(function (y) { if (y) self.act('/Outbound/Loads/Depart', { id: self.rec.id }, 'ส่งมอบ ' + h.no + ' แล้ว · ' + h.ships + ' ออเดอร์ส่งแล้ว'); });
            },
            openGen: function () {
                var cs = (this.cfg.carriers || []).filter(function (c) { return c !== P.shipCommon.own; }), d = this.cfg.docks || [];
                this.gen.open = true; this.gen.busy = false;
                this.gen.c = { kind: 'carrier', carrier: this.carrier && this.carrier !== P.shipCommon.own ? this.carrier : (cs[0] || ''), route: '', dock: d.length ? d[0].id : '', plate: '', driver: '', phone: '', cut: '16:00', take: 'all' };
                this.preview();
            },
            preview: function () {
                var self = this, c = self.gen.c;
                var p = P.getJson('/Outbound/Loads/Preview?' + new URLSearchParams({ kind: c.kind, carrier: c.carrier || '', cut: c.cut || '', take: c.take }).toString());
                P.slow(p, function (v) { self.gen.slow = v; });
                p.then(function (j) { self.gen.p = j; }).catch(function (e) { oms.toast(e.message); });
            },
            create: function (scan) {
                var self = this, c = this.gen.c;
                if (c.kind === 'carrier' && !c.carrier) return oms.toast('เลือกขนส่ง');
                if (c.kind === 'route' && !(c.route || '').trim()) return oms.toast('ใส่เส้นทางของรถบริษัท');
                this.gen.busy = true;
                P.postJson('/Outbound/Loads/Create', { kind: c.kind, carrier: c.carrier, route: c.route, dockId: c.dock || null, plate: c.plate, driver: c.driver, phone: c.phone, cut: c.cut, take: c.take })
                    .then(function (r) {
                        self.gen.open = false; oms.toast('สร้างรอบรถ ' + r.no + ' แล้ว');
                        if (scan) location.href = '/Outbound/Loads/Scan/' + r.id; else self.load().then(function () { self.fetchRec(r.id); });
                    }).catch(function (e) { self.gen.busy = false; oms.toast(e.message); });
            },
        });
    };
})();
