// Shipments page: one shipment per packed order (carrier, tracking, label, cartons, truck trip, handover, delivery).
// Data + actions: OutboundShippingController (/Outbound/Shipments/*).
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var fmt = function (n) { return n == null || n === '' ? '' : Number(n).toLocaleString('en-US', { maximumFractionDigits: 2 }); };
    var utc = function (d) { return new Date(/Z$|[+-]\d\d:\d\d$/.test(d) ? d : d + 'Z'); };
    var dd = function (d) { if (!d) return ''; var x = utc(d); return ('0' + x.getDate()).slice(-2) + '/' + ('0' + (x.getMonth() + 1)).slice(-2); };
    var hm = function (d) { return d ? utc(d).toLocaleTimeString('th-TH', { hour: '2-digit', minute: '2-digit' }) : ''; };
    var OWN = 'รถบริษัท';
    var ST = { Packed: ['รอป้าย / เลขพัสดุ', 'warn'], Ready: ['พร้อมโหลด', 'info'], Loading: ['กำลังโหลด', 'info'], Loaded: ['บนรถ รอส่งมอบ', 'info'], Shipped: ['ส่งมอบแล้ว', 'ok'], Delivered: ['ส่งถึงแล้ว', 'ok'], Problem: ['มีปัญหา', 'error'], Cancelled: ['ยกเลิก', 'mute'] };
    P.shipCommon = {
        fmt: fmt, dd: dd, hm: hm,
        sum: function (k) { return this.rows.reduce(function (a, r) { return a + (Number(r[k]) || 0); }, 0); },
        dueCls: function (d) { if (!d) return ''; var h = (utc(d) - new Date()) / 36e5; return h < 0 ? 'late' : h < 3 ? 'soon' : ''; },
        dueText: function (d) {
            if (!d) return '—'; var h = (utc(d) - new Date()) / 36e5;
            if (h < 0) return 'เลย ' + (h > -24 ? Math.ceil(-h) + ' ชม.' : Math.ceil(-h / 24) + ' วัน');
            if (h < 24) return 'อีก ' + Math.max(1, Math.floor(h)) + ' ชม.';
            return dd(d) + ' ' + hm(d);
        },
        badge: function (code, name) { return window.shipBadge ? shipBadge.channel(code, name, 'icon') : ''; },
        carrierBadge: function (c) { return !c ? '—' : window.shipBadge ? shipBadge.carrier(c) : c; },
        own: OWN,
        shLabel: function (s) { return (ST[s] || [s])[0]; }, shChip: function (s) { return (ST[s] || ['', 'mute'])[1]; },
    };

    window.shipPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.ship.full', dataUrl: '/Outbound/Shipments/Data', getUrl: '/Outbound/Shipments/Get/', histUrl: '', saveUrl: '/Outbound/Shipments/Save', histTab: -1 });
        return Object.assign(base, P.shipCommon, {
            cfg: cfg, stage: 'open', carrier: '', inLoad: '', counts: {},
            dlg: { open: '', ids: [], carrier: '', load: '', loads: [], note: '', busy: false },
            FILTERS: ['q', 'carrier', 'inLoad'],
            init: function () {
                var self = this;
                P.keys = [['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิดการจัดส่ง']]], ['แผง', [['F11', 'เต็มจอ ↔ แผงข้าง'], ['Alt+↑ / Alt+↓', 'ก่อนหน้า / ถัดไป'], ['Ctrl+1..4', 'ไปส่วนที่ 1..4'], ['Esc', 'ปิด']]]];
                P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.so } : null; };
                var u = new URLSearchParams(location.search), id = u.get('id');
                if (u.get('q')) { self.q = u.get('q'); self.stage = 'all'; }
                self.load().then(function () { if (id) self.fetchRec(id); else if (u.get('q') && self.rows.length === 1) self.openRow(0); });
            },
            params: function () { var p = { tab: this.stage, page: this.page, size: this.size }; if (this.q) p.q = this.q; if (this.carrier) p.carrier = this.carrier; if (this.inLoad) p.load = this.inLoad; return p; },
            kpi: function (k) {
                var c = this.counts, g = function (a) { return a.reduce(function (s, x) { return s + (c[x] || 0); }, 0); };
                return g({ open: ['Packed', 'Ready', 'Loading', 'Loaded'], label: ['Packed'], ready: ['Ready'], truck: ['Loading', 'Loaded'], shipped: ['Shipped', 'Delivered'], problem: ['Problem'] }[k] || []);
            },
            setTab: function (k) { this.stage = k; this.search(); },
            stLabel: function (s) { return this.shLabel(s); }, stChip: function (s) { return this.shChip(s); },
            flow: function () {
                var h = this.rec.head, order = ['Packed', 'Ready', 'Loading', 'Shipped', 'Delivered'], st = h.status === 'Loaded' ? 'Loading' : h.status === 'Problem' ? 'Shipped' : h.status, at = order.indexOf(st);
                var steps = [['ti-package', 'แพ็กแล้ว', dd(h.packedAt) + ' ' + hm(h.packedAt)], ['ti-tag', 'ติดป้าย', h.tracking || (h.label ? 'พิมพ์แล้ว' : 'ยังไม่มีเลข')], ['ti-truck-loading', 'ขึ้นรถ', h.loadNo ? h.loadNo + ' · ' + h.loaded + '/' + h.cartons : 'ยังไม่เข้ารอบ'], ['ti-truck-delivery', 'ส่งมอบขนส่ง', h.shippedAt ? dd(h.shippedAt) + ' ' + hm(h.shippedAt) : '—'], ['ti-home-check', h.status === 'Problem' ? 'ส่งไม่สำเร็จ' : 'ถึงผู้รับ', h.deliveredAt ? dd(h.deliveredAt) + ' ' + hm(h.deliveredAt) : '—']];
                return steps.map(function (s, i) { return { ico: s[0], label: s[1], sub: s[2], cls: i < at || (i === at && /Delivered/.test(h.status)) ? 'done' : i === at ? 'now' : h.status === 'Problem' && i === 4 ? 'bad' : '' }; });
            },
            fromServer: function (j) { j.id = j.id || j.head.id; j.head.tracking = j.head.tracking || ''; return j; },
            payload: function () { return this.rec ? { tracking: this.rec.head.tracking } : {}; },
            loadHistory: function () { }, afterOpen: function () { }, validate: function () { return true; },
            save: function () {
                var self = this; if (!this.rec || !this.dirty() || this.saving) return;
                this.saving = true;
                P.postJson('/Outbound/Shipments/Save', { id: this.rec.id, tracking: (this.rec.head.tracking || '').trim() || null })
                    .then(function () { self.saving = false; oms.toast('บันทึกเลขพัสดุ ' + (self.rec.head.tracking || '(ว่าง)') + ' แล้ว'); self.orig = JSON.stringify(self.payload()); self.reload(); })
                    .catch(function (e) { self.saving = false; self.err = e.message; oms.toast(e.message); });
            },
            add: function () { },
            reload: function () { var self = this, id = this.rec && this.rec.id; return this.load().then(function () { if (id) self.fetchRec(id); }); },
            requestTracking: function (ids) {
                var self = this; ids = ids.slice();
                P.postJson('/Outbound/Shipments/RequestTracking', { ids: ids }).then(function (r) {
                    oms.toast(r.n ? 'ได้เลขพัสดุ ' + r.n + ' จาก ' + r.asked + ' ใบ' + (r.n < r.asked ? ' · ที่เหลือยังไม่มีเลขจากช่องทางขาย กรอกเองได้' : '') : 'ยังไม่มีเลขพัสดุจากช่องทางขาย / ขนส่ง · กรอกเลขเองในช่องเลขพัสดุได้');
                    self.clearSel && self.clearSel(); self.reload();
                }).catch(function (e) { oms.toast(e.message); });
            },
            openCarrier: function (ids) { this.dlg = { open: 'carrier', ids: ids.slice(), carrier: '', load: '', loads: [], note: '', busy: false }; },
            openToLoad: function (ids) {
                var self = this; this.dlg = { open: 'load', ids: ids.slice(), carrier: '', load: '', loads: [], note: '', busy: false };
                P.getJson('/Outbound/Loads/Open').then(function (j) { self.dlg.loads = j; if (j.length === 1) self.dlg.load = j[0].id; }).catch(function (e) { oms.toast(e.message); });
            },
            openProblem: function () { this.dlg = { open: 'problem', ids: [this.rec.id], carrier: '', load: '', loads: [], note: this.rec.head.problem || '', busy: false }; },
            dlgRun: function () {
                var self = this, d = this.dlg, p;
                if (d.open === 'carrier') { if (!d.carrier) return oms.toast('เลือกขนส่ง'); p = P.postJson('/Outbound/Shipments/Carrier', { ids: d.ids, carrier: d.carrier }).then(function (r) { oms.toast('เปลี่ยนขนส่ง ' + r.n + ' จาก ' + r.asked + ' ใบ' + (r.n < r.asked ? ' (ใบที่เข้ารอบรถแล้วเปลี่ยนไม่ได้)' : '')); }); }
                else if (d.open === 'load') { if (!d.load) return oms.toast('เลือกรอบรถ'); p = P.postJson('/Outbound/Shipments/AddToLoad', { ids: d.ids, loadId: d.load }).then(function (r) { oms.toast('เพิ่มเข้ารอบรถ ' + r.n + ' ใบ'); }); }
                else { if (!(d.note || '').trim()) return oms.toast('ใส่รายละเอียดปัญหา'); p = P.postJson('/Outbound/Shipments/Delivery', { id: d.ids[0], delivered: false, note: d.note.trim() }).then(function () { oms.toast('บันทึกปัญหาแล้ว'); }); }
                d.busy = true;
                p.then(function () { self.dlg.open = ''; self.clearSel && self.clearSel(); self.reload(); }).catch(function (e) { oms.toast(e.message); }).then(function () { self.dlg.busy = false; });
            },
            delivered: function () {
                var self = this, so = this.rec.head.so;
                oms.ask({ title: 'บันทึกว่า ' + so + ' ส่งถึงแล้ว?', message: 'ใช้เมื่อขนส่งยืนยันว่าผู้รับได้ของแล้ว (ยังไม่ได้เชื่อม API ติดตามของขนส่ง)', ok: 'ส่งถึงแล้ว', cancel: 'ยังก่อน' })
                    .then(function (y) { if (y) P.postJson('/Outbound/Shipments/Delivery', { id: self.rec.id, delivered: true }).then(function () { oms.toast(so + ' ส่งถึงแล้ว'); self.reload(); }).catch(function (e) { oms.toast(e.message); }); });
            },
            printLabel: function (c) {
                window.open('/PackStation/Print/casemark/' + c.id, '_blank');
                P.postJson('/Outbound/Shipments/Printed/' + this.rec.id, {}).catch(function () { });
            },
            printLabels: function () {
                var cs = this.rec.cartons.filter(function (c) { return c.id; });
                if (cs.length === 1) return this.printLabel(cs[0]);
                this.goTab(1); oms.toast('กดปุ่มพิมพ์ที่แต่ละกล่อง (' + cs.length + ' กล่อง)');
            },
            tabs: function () { return ['การจัดส่ง', 'กล่อง', 'ติดตามพัสดุ', 'ประวัติ']; },
            canEdit: function () { return this.rec && /Packed|Ready/.test(this.rec.head.status) && !this.rec.head.loadNo && this.rec.head.carrier !== OWN; },
        });
    };
})();
