// Docks (master.WarehouseDocks) of the signed-in warehouse. Data + save: OutboundShippingController.Docks.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var TYPES = [['Shipping', 'ส่งของออก (โหลดขึ้นรถ)'], ['Receiving', 'รับของเข้า'], ['Both', 'รับเข้า + ส่งออก']];
    var STS = [['Available', 'ว่าง'], ['Occupied', 'มีรถอยู่'], ['Maintenance', 'ซ่อมบำรุง']];
    var LD = { Planned: ['วางแผน', 'mute'], Loading: ['กำลังโหลด', 'info'], Closed: ['ปิดรถ รอส่งมอบ', 'warn'], Departed: ['รถออกแล้ว', 'ok'], Cancelled: ['ยกเลิก', 'mute'] };
    var pick = function (a, v) { var x = a.filter(function (o) { return o[0] === v; })[0]; return x ? x[1] : v; };
    window.dockPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.dock.full', dataUrl: '/Outbound/Docks/Data', getUrl: '/Outbound/Docks/Get/', histUrl: '', saveUrl: '/Outbound/Docks/Save', histTab: -1 });
        return Object.assign(base, P.shipCommon, {
            cfg: cfg, stage: 'all', counts: {}, FILTERS: ['q'], TYPES: TYPES, STS: STS,
            init: function () {
                var self = this;
                P.keys = [['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิด'], ['N', 'เพิ่มช่องโหลด']]], ['แผง', [['F11', 'เต็มจอ ↔ แผงข้าง'], ['Ctrl+S', 'บันทึก'], ['Esc', 'ปิด']]]];
                P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.code } : null; };
                self.load();
            },
            params: function () { var p = { tab: this.stage }; if (this.q) p.q = this.q; return p; },
            setTab: function (k) { this.stage = k; this.search(); },
            typeText: function (t) { return pick(TYPES, t); },
            stText: function (s) { return pick(STS, s); },
            stChip: function (s) { return { Available: 'ok', Occupied: 'info', Maintenance: 'warn' }[s] || 'mute'; },
            ldText: function (s) { return (LD[s] || [s])[0]; }, ldChip: function (s) { return (LD[s] || ['', 'mute'])[1]; },
            fromServer: function (j) { return j; },
            payload: function () { var h = this.rec ? this.rec.head : {}; return { code: h.code, name: h.name, type: h.type, status: h.status, capacity: h.capacity, active: h.active }; },
            loadHistory: function () { }, afterOpen: function () { },
            tabs: function () { return ['ช่องโหลด', 'รอบรถที่ใช้']; },
            validate: function () { var e = {}; if (!(this.rec.head.code || '').trim()) e.code = 1; this.errs = e; return !Object.keys(e).length; },
            firstBadTab: function () { return 0; },
            save: function () {
                var self = this;
                if (!this.validate()) { this.err = 'ใส่รหัสช่องโหลด'; this.goTab(0); return; }
                if (this.saving) return;
                var b = this.payload(); b.id = this.rec.id || null; b.capacity = b.capacity === '' || b.capacity == null ? null : Number(b.capacity);
                this.err = ''; this.saving = true;
                P.postJson('/Outbound/Docks/Save', b).then(function (r) {
                    self.saving = false; oms.toast('บันทึกช่องโหลด ' + (self.rec.head.code || '').toUpperCase() + ' แล้ว');
                    self.isNew = false; self.orig = JSON.stringify(self.payload());
                    self.load().then(function () { self.fetchRec(r.id); });
                }).catch(function (e) { self.saving = false; self.err = e.message; });
            },
            add: function () { this.startNew({ id: null, head: { code: '', name: '', type: 'Shipping', status: 'Available', capacity: 1, active: true, openLoads: 0 }, loads: [] }); },
        });
    };
})();
