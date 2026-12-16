// Loads (truck trips) page (MOCKUP 2026-12-16): list -> pane, create-load dialog, manifest, scan screen link.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var utc = function (d) { return new Date(/Z$|[+-]\d\d:\d\d$/.test(d) ? d : d + 'Z'); };
    var ST = { Planned: ['วางแผน', 'mute'], Loading: ['กำลังโหลด', 'info'], Closed: ['ปิดรถ รอส่งมอบ', 'warn'], Departed: ['รถออกแล้ว', 'ok'], Cancelled: ['ยกเลิก', 'mute'] };
    window.loadPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.load.full', dataUrl: '/Outbound/Loads/Data', getUrl: '/Outbound/Loads/Get/', histUrl: '', saveUrl: '', histTab: -1 });
        return Object.assign(base, P.shipCommon, {
            cfg: cfg, stage: 'today', other: '', carrier: '', dock: '', counts: {}, cf: 'all',
            FILTERS: ['q', 'carrier', 'dock'],
            gen: { open: false, c: {}, p: null, slow: false },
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
            fromServer: function (j) { j.id = j.id || j.head.id; j.head.seal = j.head.seal || ''; return j; },
            payload: function () { var h = this.rec ? this.rec.head : {}; return { dock: h.dock, plate: h.plate, driver: h.driver, phone: h.phone, seal: h.seal }; },
            loadHistory: function () { }, afterOpen: function () { this.cf = 'all'; }, validate: function () { return true; },
            save: function () { if (this.dirty()) { oms.toast('บันทึกรอบรถ ' + this.rec.head.no + ' (ตัวอย่าง)'); this.orig = JSON.stringify(this.payload()); } },
            add: function () { this.openGen(); },
            tabs: function () { return ['รอบรถ', 'กล่องที่ต้องขึ้นรถ', 'ออเดอร์ในรอบ', 'ประวัติ']; },
            canEdit: function () { return this.rec && /Planned|Loading/.test(this.rec.head.status); },
            viewCartons: function () { var f = this.cf; return this.rec ? this.rec.cartons.filter(function (c) { return f === 'all' || (f === 'todo' ? !c.loadedAt : !!c.loadedAt); }) : []; },
            printManifest: function () { window.open('/Outbound/Loads/Manifest/' + this.rec.head.id, '_blank'); },
            cancelAsk: function () {
                var no = this.rec.head.no;
                oms.ask({ title: 'ยกเลิกรอบรถ ' + no + '?', message: 'ออเดอร์ในรอบกลับเป็น "พร้อมโหลด" กล่องที่ขึ้นรถไปแล้วต้องยกลงมา', ok: 'ยกเลิกรอบ', cancel: 'ไม่ใช่ตอนนี้', danger: true })
                    .then(function (y) { if (y) oms.toast('ยกเลิก ' + no + ' (ตัวอย่าง)'); });
            },
            departAsk: function () {
                var h = this.rec.head;
                oms.ask({ title: 'ยืนยันส่งมอบ ' + h.no + '?', message: h.loaded + ' กล่อง ขึ้นรถ ' + h.plate + ' แล้ว · คนขับเซ็นใบส่งมอบแล้ว ออเดอร์ทั้งหมดจะเปลี่ยนเป็น "ส่งมอบแล้ว" และแจ้งเลขพัสดุกลับไปที่ช่องทางขาย', ok: 'ยืนยัน รถออก', cancel: 'ยังก่อน' })
                    .then(function (y) { if (y) oms.toast('ส่งมอบ ' + h.no + ' แล้ว (ตัวอย่าง)'); });
            },
            openGen: function () { this.gen.open = true; this.gen.c = { kind: 'carrier', carrier: 'Flash Express', route: 'สายเหนือ: นนทบุรี · ปทุมธานี', dock: 'D2', plate: '', driver: '', phone: '', cut: '16:00', take: 'all' }; this.preview(); },
            preview: function () {
                var self = this, c = self.gen.c;
                var p = P.getJson('/Outbound/Loads/Preview?' + new URLSearchParams({ carrier: c.kind === 'route' ? 'รถบริษัท' : c.carrier }).toString());
                P.slow(p, function (v) { self.gen.slow = v; });
                p.then(function (j) { self.gen.p = j; }).catch(function (e) { oms.toast(e.message); });
            },
            create: function () { this.gen.open = false; oms.toast('สร้างรอบรถแล้ว (ตัวอย่าง) · จริงจะเปิดหน้าจอสแกนโหลดต่อ'); },
        });
    };
})();
