// Shipments page (MOCKUP 2026-12-16): one shipment per packed order (label, tracking, cartons, handover, tracking events).
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var fmt = function (n) { return n == null || n === '' ? '' : Number(n).toLocaleString('en-US', { maximumFractionDigits: 2 }); };
    var utc = function (d) { return new Date(/Z$|[+-]\d\d:\d\d$/.test(d) ? d : d + 'Z'); };
    var dd = function (d) { if (!d) return ''; var x = utc(d); return ('0' + x.getDate()).slice(-2) + '/' + ('0' + (x.getMonth() + 1)).slice(-2); };
    var hm = function (d) { return d ? utc(d).toLocaleTimeString('th-TH', { hour: '2-digit', minute: '2-digit' }) : ''; };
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
        mock: function (m) { oms.toast(m); },
        shLabel: function (s) { return (ST[s] || [s])[0]; }, shChip: function (s) { return (ST[s] || ['', 'mute'])[1]; },
    };

    window.shipPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.ship.full', dataUrl: '/Outbound/Shipments/Data', getUrl: '/Outbound/Shipments/Get/', histUrl: '', saveUrl: '', histTab: -1 });
        return Object.assign(base, P.shipCommon, {
            cfg: cfg, stage: 'open', carrier: '', inLoad: '', counts: {},
            FILTERS: ['q', 'carrier', 'inLoad'],
            init: function () {
                var self = this;
                P.keys = [['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิดการจัดส่ง']]], ['แผง', [['F11', 'เต็มจอ ↔ แผงข้าง'], ['Alt+↑ / Alt+↓', 'ก่อนหน้า / ถัดไป'], ['Ctrl+1..4', 'ไปส่วนที่ 1..4'], ['Esc', 'ปิด']]]];
                P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.so } : null; };
                var id = new URLSearchParams(location.search).get('id');
                self.load().then(function () { if (id) self.fetchRec(id); });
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
            save: function () { if (this.dirty()) { oms.toast('บันทึกเลขพัสดุ ' + this.rec.head.tracking + ' (ตัวอย่าง)'); this.orig = JSON.stringify(this.payload()); } },
            add: function () { },
            tabs: function () { return ['การจัดส่ง', 'กล่อง', 'ติดตามพัสดุ', 'ประวัติ']; },
            canEdit: function () { return this.rec && /Packed|Ready/.test(this.rec.head.status) && this.rec.head.carrier !== 'รถบริษัท'; },
        });
    };
})();
