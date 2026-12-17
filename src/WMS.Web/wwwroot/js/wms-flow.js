// MOCKUP (waiting for OK): lots / LPN, stock move docs, movement history. Data: InventoryFlowMockController (sample only).
// Needs wms-master.js + wms-site.js (P.mockPage) loaded first.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var dtm = function (d) { if (!d) return '—'; var x = new Date(d); return ('0' + x.getDate()).slice(-2) + '/' + ('0' + (x.getMonth() + 1)).slice(-2) + ' ' + ('0' + x.getHours()).slice(-2) + ':' + ('0' + x.getMinutes()).slice(-2); };
    var LOT = { Available: ['ใช้ได้', 'ok'], Hold: ['กัก', 'warn'], Quarantine: ['กักตรวจ', 'warn'], Expired: ['หมดอายุ', 'error'], Recalled: ['เรียกคืน', 'error'],
        Stored: ['เก็บอยู่', 'ok'], Staged: ['พักรอส่ง', 'info'], InTransit: ['ระหว่างโอน', 'info'],
        Open: ['รอย้าย', 'warn'], Doing: ['กำลังย้าย', 'info'], Done: ['ย้ายแล้ว', 'ok'], Cancelled: ['ยกเลิก', 'mute'] };
    var flow = {
        dtm: dtm,
        fstText: function (s) { return (LOT[s] || [s])[0]; }, fstChip: function (s) { return (LOT[s] || ['', 'mute'])[1]; },
        leftCls: function (d) { return d == null ? 'dim' : d < 0 ? 'bad' : d <= 30 ? 'warn' : ''; },
        leftText: function (d) { return d == null ? 'ไม่มีวันหมดอายุ' : d < 0 ? 'เลย ' + (-d) + ' วัน' : 'เหลือ ' + d + ' วัน'; },
    };

    // ---------------- Lots + LPN ----------------
    window.lotPage = function () {
        return P.mockPage({ fullKey: 'wms.lot.full', dataUrl: '/Inventory/Lots/Data', getUrl: '/Inventory/Lots/Get?id=' }, Object.assign({}, flow, {
            view: 'lot', owner: '', FILTERS: ['q', 'owner'], split: null,
            TYPES: { Pallet: 'พาเลท', Carton: 'กล่อง', Tote: 'ตะกร้า' },
            init: function () { var self = this; if (new URLSearchParams(location.search).get('view') === 'lpn') self.view = 'lpn'; P.mockKeys([['V', 'สลับ ล็อต / LPN']]); P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.code } : null; }; self.load(); },
            params: function () { var p = { view: this.view, tab: this.stage, page: this.page, size: this.size }; if (this.q) p.q = this.q; if (this.owner) p.owner = this.owner; return p; },
            setView: function (v) { if (this.view === v) return; this.rows = []; this.view = v; this.stage = 'all'; this.sel = []; if (this.open) this.close(); this.search(); },
            openRow0: null,
            isLpn: function () { return this.rec && this.rec.kind === 'lpn'; },
            tabs: function () { return this.isLpn() ? ['ข้อมูล LPN', 'ของใน LPN', 'ความเคลื่อนไหว'] : ['ข้อมูลล็อต', 'สต็อกตามตำแหน่ง', 'ออเดอร์ที่จองล็อตนี้', 'ประวัติสถานะ']; },
            typeText: function (t) { return this.TYPES[t] || t; },
            add: function () { this.mock('ล็อตสร้างจากใบรับสินค้าเท่านั้น · LPN ใหม่สร้างตอนแยก / รวม'); },
            setStatus: function (to) {
                var self = this, h = self.rec.head;
                oms.ask({ title: (to === 'Available' ? 'ปล่อยล็อต ' : 'กักล็อต ') + h.code + '?', message: to === 'Available' ? 'ล็อตจะกลับมาจัดสรรให้ออเดอร์ได้ทันที' : 'ของ ' + self.n(h.qty) + ' ' + h.uom + ' ใน ' + h.locs + ' ตำแหน่งจะจัดสรรไม่ได้ ออเดอร์ที่จองไว้แล้วจะถูกถอดออกให้จัดสรรล็อตอื่น', ok: to === 'Available' ? 'ปล่อย' : 'กัก', cancel: 'ยกเลิก', danger: to !== 'Available', input: { label: 'เหตุผล', min: 3 } })
                    .then(function (y) { if (y) { h.status = to; self.mock((to === 'Available' ? 'ปล่อย ' : 'กัก ') + h.code); } });
            },
            bulk: function (what) {
                var self = this, k = self.sel.length;
                if (what === 'hold') oms.ask({ title: 'กัก ' + k + ' ' + (self.view === 'lot' ? 'ล็อต' : 'LPN') + '?', message: 'จัดสรรให้ออเดอร์ไม่ได้จนกว่าจะปล่อย', ok: 'กัก', cancel: 'ยกเลิก', danger: true, input: { label: 'เหตุผล', min: 3 } }).then(function (y) { if (y) self.mock('กัก ' + k + ' รายการ'); });
                else self.mock({ release: 'ปล่อย ', label: 'พิมพ์ป้าย ', move: 'สร้างใบย้าย ', count: 'สร้างรอบนับ ' }[what] + k + ' รายการ');
            },
            // ---- split LPN ----
            splitOpen: function () { var h = this.rec.head; this.split = { from: h.code, to: 'LPN' + (240100 + 141 * 7), loc: h.loc, type: 'Carton', lines: this.rec.lines.map(function (l) { return { sku: l.sku, name: l.name, lot: l.lot, uom: l.uom, have: l.qty, move: 0 }; }) }; },
            splitQty: function () { return this.split ? this.split.lines.reduce(function (a, l) { return a + (Number(l.move) || 0); }, 0) : 0; },
            splitBad: function (l) { return Number(l.move) < 0 || Number(l.move) > l.have; },
            splitRun: function () { var s = this.split; if (!this.splitQty() || s.lines.some(this.splitBad)) return; this.split = null; this.mock('แยก ' + this.n(this.splitQty()) + ' ชิ้นจาก ' + s.from + ' ไป ' + s.to + ' ที่ ' + s.loc); },
        }));
    };

    // ---------------- Move docs ----------------
    window.movePage = function () {
        return P.mockPage({ fullKey: 'wms.mv.full', dataUrl: '/Inventory/Moves/Data', getUrl: '/Inventory/Moves/Get/' }, Object.assign({}, flow, {
            type: '', FILTERS: ['q', 'type'],
            MT: { item: ['ทีละรายการ', 'ti-arrows-move'], lpn: ['ทั้ง LPN', 'ti-box-multiple'], replen: ['เติมหน้าหยิบ', 'ti-arrow-big-up-lines'], consol: ['รวมช่อง', 'ti-arrows-join'] },
            init: function () { var self = this; P.mockKeys([['F2', 'เลือกสต็อกที่จะย้าย']]); P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.code || 'ใหม่ ยังไม่บันทึก' } : null; }; self.load(); },
            params: function () { var p = { tab: this.stage }; if (this.q) p.q = this.q; if (this.type) p.type = this.type; return p; },
            mtText: function (t) { return (this.MT[t] || [t])[0]; }, mtIcon: function (t) { return (this.MT[t] || ['', 'ti-arrows-move'])[1]; },
            tabs: function () { return ['หัวใบย้าย', 'รายการย้าย', 'ประวัติ']; },
            canEdit: function () { return this.rec && (this.isNew || this.rec.head.status === 'Open'); },
            add: function () {
                this.startNew({ id: null, head: { code: '', type: 'item', status: 'Open', reason: 'ของวางผิดช่อง', who: '', prio: 2, created: new Date().toISOString(), done: null, by: 'คุณ', from: '', to: '', note: '', scan: true },
                    lines: [{ no: 1, from: '', sku: '', name: '', uom: '', lot: '', lpn: '', qty: '', avail: 0, to: '', suggest: '', done: 0, status: 'Open' }], hist: [] });
                this.goTab(1);
            },
            addLine: function () { var l = this.rec.lines; l.push({ no: l.length + 1, from: '', sku: '', name: '', uom: '', lot: '', lpn: '', qty: '', avail: 0, to: '', suggest: '', done: 0, status: 'Open' }); },
            pickStock: function (l) {
                var s = [['04-07-03-01', 'SMP-001', 'เซรั่มบำรุงผิว 30 ml', 'ชิ้น', 'L260611-2', 'LPN241087', 240], ['03-11-02-02', 'BEA-0412', 'แป้งพัฟ คุมมัน', 'ตลับ', 'L260802-1', '', 96]][l.no % 2];
                Object.assign(l, { from: s[0], sku: s[1], name: s[2], uom: s[3], lot: s[4], lpn: s[5], avail: s[6], qty: l.qty || s[6], suggest: l.no % 2 ? '01-03-02-01' : 'PF-01-14-02' });
                if (!l.to) l.to = l.suggest;
            },
            lineBad: function (l) { return l.sku && (Number(l.qty) <= 0 || Number(l.qty) > l.avail); },
            totQty: function () { return this.rec ? this.rec.lines.reduce(function (a, l) { return a + (Number(l.qty) || 0); }, 0) : 0; },
            doneQty: function () { return this.rec ? this.rec.lines.reduce(function (a, l) { return a + (Number(l.done) || 0); }, 0) : 0; },
            release: function () { this.mock('ส่งใบย้ายเข้าคิวมือถือ ' + (this.rec.head.who || 'ทุกคนในกะ')); },
            bulk: function (what) { this.mock({ assign: 'มอบงาน ', print: 'พิมพ์ใบย้าย ', cancel: 'ยกเลิก ' }[what] + this.sel.length + ' ใบ'); },
        }));
    };

    // ---------------- Movement history ----------------
    window.histPage = function () {
        return P.mockPage({ fullKey: 'wms.mvt.full', dataUrl: '/Inventory/History/Data', getUrl: '/Inventory/History/Get/' }, Object.assign({}, flow, {
            type: '', range: '7', owner: '', FILTERS: ['q', 'type', 'owner'],
            T: { Receive: ['รับเข้า', 'ok', 'ti-package-import'], Putaway: ['จัดเก็บ', 'info', 'ti-arrow-bar-to-down'], Pick: ['หยิบ', 'acc', 'ti-hand-grab'], Ship: ['ส่งออก', 'acc', 'ti-truck-delivery'],
                Move: ['ย้ายในคลัง', 'info', 'ti-arrows-move'], Replen: ['เติมหน้าหยิบ', 'info', 'ti-arrow-big-up-lines'], Adjust: ['ปรับสต็อก', 'warn', 'ti-adjustments'], Count: ['ผลนับ', 'warn', 'ti-checklist'],
                Return: ['รับคืน', 'ok', 'ti-arrow-back-up'], Transfer: ['โอนออก', 'acc', 'ti-transfer'] },
            init: function () { var self = this; P.mockKeys(); P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.code } : null; }; self.load(); },
            params: function () { var p = { tab: this.stage, range: this.range, page: this.page, size: this.size }; if (this.q) p.q = this.q; if (this.type) p.type = this.type; if (this.owner) p.owner = this.owner; return p; },
            tText: function (t) { return (this.T[t] || [t])[0]; }, tChip: function (t) { return (this.T[t] || ['', 'mute'])[1]; }, tIcon: function (t) { return (this.T[t] || ['', '', 'ti-point'])[2]; },
            qtyText: function (r) { return r.grp === 'int' ? this.n(r.qty) : (r.qty > 0 ? '+' : '') + this.n(r.qty); },
            qtyCls: function (r) { return r.grp === 'int' ? 'dim' : r.qty < 0 ? 'bad' : 'okc'; },
            tabs: function () { return ['รายละเอียด', 'ความเคลื่อนไหวของ SKU นี้']; },
            add: function () { this.mock('ความเคลื่อนไหวเกิดจากงานจริงเท่านั้น แก้ไม่ได้'); },
            docHref: function (d) { var p = String(d).split('-')[0]; return { GR: '/Inbound/Receive', ADJ: '/Inventory/Adjust', CYC: '/Inventory/Counts', MV: '/Inventory/Moves', PK: '/Outbound/Picks', TRN: '/Inventory/Transfers' }[p] || null; },
        }));
    };

    // ---------------- Audit log (ประวัติการแก้ไข) ----------------
    window.auditPage = function () {
        return P.mockPage({ fullKey: 'wms.audit.full', dataUrl: '/System/Audit/Data', getUrl: '/System/Audit/Get/' }, Object.assign({}, flow, {
            range: '7', user: '', FILTERS: ['q', 'user'],
            USERS: ['System Administrator', 'สมชาย ใจดี', 'วิไล ศรีสุข', 'อรทัย แก้วมณี', 'ธนา รุ่งเรือง', 'ระบบ (งานอัตโนมัติ)', 'API · Shopee'],
            A: { Update: ['แก้ไข', 'info', 'ti-pencil'], Insert: ['เพิ่ม', 'ok', 'ti-plus'], Delete: ['ลบ', 'error', 'ti-trash'], Approve: ['อนุมัติ', 'acc', 'ti-circle-check'],
                Login: ['เข้าระบบ', 'mute', 'ti-login'], LoginFail: ['เข้าระบบไม่สำเร็จ', 'warn', 'ti-lock-exclamation'] },
            init: function () { var self = this; P.mockKeys(); P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.code } : null; }; self.load(); },
            params: function () { var p = { tab: this.stage, range: this.range, page: this.page, size: this.size }; if (this.q) p.q = this.q; if (this.user) p.user = this.user; return p; },
            aText: function (a) { return (this.A[a] || [a])[0]; }, aChip: function (a) { return (this.A[a] || ['', 'mute'])[1]; }, aIcon: function (a) { return (this.A[a] || ['', '', 'ti-point'])[2]; },
            fieldsText: function (r) { return r.action === 'Login' || r.action === 'LoginFail' ? '—' : r.action === 'Update' ? r.fields + ' ฟิลด์' : r.action === 'Insert' ? 'ทั้งเรคคอร์ด' : r.action === 'Delete' ? 'ทั้งเรคคอร์ด' : 'สถานะ'; },
            tabs: function () { return ['สิ่งที่เปลี่ยน', 'ประวัติของรายการนี้']; },
            add: function () { this.mock('ประวัติการแก้ไขบันทึกอัตโนมัติ เพิ่มหรือแก้เองไม่ได้'); },
        }));
    };
})();
