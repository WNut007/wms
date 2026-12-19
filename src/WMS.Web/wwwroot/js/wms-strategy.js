// Allocation / Picking strategy setup. Data + save: OutboundStrategiesController.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var utc = function (d) { return new Date(/Z$|[+-]\d\d:\d\d$/.test(d) ? d : d + 'Z'); };
    var O = {
        rotation: [['fifo', 'FIFO · รับเข้าก่อนออกก่อน'], ['fefo', 'FEFO · หมดอายุก่อนออกก่อน']],
        loc: [['pickface', 'ช่องหยิบ (Pick face) ก่อน'], ['reserve', 'ช่องสำรอง / พาเลทเต็มก่อน'], ['smallest', 'ช่องที่เหลือน้อยสุดก่อน (เคลียร์ช่อง)'], ['nearest', 'ใกล้จุดแพ็กที่สุด (ลำดับเดิน)']],
        uom: [['match', 'ใช้หน่วยใหญ่เมื่อจำนวนลงตัว (ลัง/แพ็ก)'], ['largest', 'หน่วยใหญ่สุดก่อนเสมอ'], ['base', 'หน่วยย่อย (ชิ้น) เสมอ']],
        order: [['fifo', 'สั่งก่อนได้ก่อน (FIFO วันที่สั่ง)'], ['shipby', 'ส่งก่อนได้ก่อน (ใกล้ cut-off)'], ['priority', 'ลูกค้าสำคัญก่อน'], ['small', 'ออเดอร์เล็กก่อน']],
        short: [['config', 'ตามค่าตั้งของออเดอร์ (ร้าน / Storer)'], ['full', 'จองเฉพาะใบที่ได้ครบ'], ['partial', 'จองเท่าที่มี']],
        method: [['batch', 'รวมหลายออเดอร์ (Batch)'], ['single', 'ใบเดียว (1 ออเดอร์ = 1 งาน)'], ['zone', 'แยกโซน'], ['auto', 'อัตโนมัติ: เล็กรวม Batch ใหญ่แยกใบ']],
        methodIco: [['batch', 'ti-stack-2'], ['single', 'ti-file'], ['zone', 'ti-layout-grid'], ['auto', 'ti-wand']],
        route: [['sequence', 'ตามลำดับช่อง (Sequence)'], ['snake', 'ซิกแซกทางเดิน (S-shape)'], ['zone', 'ทีละโซน แล้วตามลำดับช่อง']],
        tote: [['one', '1 ออเดอร์ / 1 ตะกร้า'], ['multi', '1 ออเดอร์ใช้หลายตะกร้า / พาเลทได้'], ['none', 'ไม่ใช้ตะกร้า (คัดแยกที่โต๊ะแพ็ก)']],
        scan: [['loc_sku', 'สแกนช่อง + สินค้า'], ['loc_sku_qty', 'สแกนช่อง + สินค้าทีละชิ้น'], ['sku', 'สแกนสินค้าอย่างเดียว'], ['none', 'ไม่สแกน (กดยืนยัน)']],
        assign: [['queue', 'เข้าคิว ใครว่างรับงาน'], ['fixed', 'หัวหน้ากะมอบหมาย'], ['zone', 'ตามโซนประจำของคนหยิบ']],
        release: [['manual', 'กดสร้างเองที่หน้าหยิบสินค้า'], ['auto', 'อัตโนมัติหลังรอบจัดสรรจบ']],
        pshort: [['supervisor', 'แจ้งหัวหน้ากะ ให้ตัดสินใจ'], ['auto', 'จัดสรรส่วนที่ขาดใหม่อัตโนมัติ'], ['pack', 'แพ็กเท่าที่หยิบได้ ส่วนที่ขาดค้างไว้']],
        print: [['batch', 'รวมทั้งงาน เรียงตามลำดับช่อง'], ['order', 'แยกใบต่อออเดอร์']],
        putStep: [['same', 'รวมกับ SKU เดิม'], ['empty', 'ช่องว่าง'], ['mixed', 'ช่องรวมสินค้า']],
        putStepHint: [['same', 'ช่องที่มี SKU นี้อยู่แล้ว · เก็บรวมกัน หยิบง่าย'], ['empty', 'ช่องที่ยังไม่มีของ'], ['mixed', 'ช่องที่มีสินค้าอื่นและอนุญาตให้ปน SKU']],
        pickface: [['last', 'เลี่ยงช่องหยิบ (ใช้เป็นที่สุดท้าย)'], ['first', 'ช่องหยิบก่อน (เติมช่องหยิบ)'], ['never', 'ห้ามแนะนำช่องหยิบ']],
        tie: [['rank', 'อันดับช่อง (Bin rank)'], ['sequence', 'ลำดับเดิน (Sequence)'], ['code', 'รหัสช่อง']]
    };
    window.stratPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.strat.full', dataUrl: '/Outbound/Strategies/Data', getUrl: '/Outbound/Strategies/Get/', histUrl: '', saveUrl: '/Outbound/Strategies/Save', histTab: -1 });
        return Object.assign(base, {
            cfg: cfg, stage: 'all', counts: {}, FILTERS: ['q'],
            init: function () {
                var self = this;
                P.keys = [['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิด'], ['N', 'สร้างกลยุทธ์']]], ['แผง', [['F11', 'เต็มจอ ↔ แผงข้าง'], ['Ctrl+S', 'บันทึก'], ['Esc', 'ปิด']]]];
                P.ctx = function () { return self.open && self.rec ? { rec: self.rec.head.code } : null; };
                self.load().then(function () { var id = new URLSearchParams(location.search).get('id'); if (id) self.fetchRec(id); });
            },
            params: function () { var p = { kind: cfg.kind, tab: this.stage }; if (this.q) p.q = this.q; return p; },
            setTab: function (k) { this.stage = k; this.search(); },
            opts: function (k) { return O[k] || []; },
            opt: function (k, v) { var x = (O[k] || []).filter(function (o) { return o[0] === v; })[0]; return x ? x[1] : v; },
            ago: function (d) { var m = Math.round((new Date() - utc(d)) / 60000); return m < 60 ? m + ' นาทีก่อน' : m < 1440 ? Math.floor(m / 60) + ' ชม. ก่อน' : Math.floor(m / 1440) + ' วันก่อน'; },
            level: function (u) { return u.pkind && (u.code || '').trim() ? (u.pkind === 'product' ? 5 : 4) : u.ownerId && u.channelId ? 3 : u.ownerId || u.channelId ? 2 : 1; },
            fromServer: function (j) { (j.use || []).forEach(function (u) { u.ownerId = u.ownerId || ''; u.channelId = u.channelId || ''; }); return j; },
            payload: function () { return this.rec ? { head: this.rec.head, use: this.rec.use } : {}; },
            loadHistory: function () { }, afterOpen: function () { },
            tabs: function () { return cfg.kind === 'alloc' ? ['ทั่วไป', 'เลือกสต็อก', 'ลำดับ + ของไม่พอ', 'ผูกกับงาน', 'รอบที่ใช้'] : cfg.kind === 'put' ? ['ทั่วไป', 'เลือกช่อง', 'งานจัดเก็บ', 'ผูกกับงาน', 'งานที่ใช้'] : ['ทั่วไป', 'รวมงาน', 'เส้นทาง + ใบหยิบ', 'หยิบไม่ครบ', 'ผูกกับงาน', 'งานที่ใช้']; },
            // putaway: bin kinds in order (on) + the ones switched off
            stepsText: function (v) { var self = this; return (v.steps || []).map(function (k) { return self.opt('putStep', k); }).join(' → ') || '—'; },
            stepRows: function () { var st = this.rec.head.v.steps || []; return st.map(function (k, i) { return { k: k, on: true, n: i + 1 }; })
                .concat(['same', 'empty', 'mixed'].filter(function (k) { return st.indexOf(k) < 0; }).map(function (k) { return { k: k, on: false, n: 0 }; })); },
            stepToggle: function (k) { var st = this.rec.head.v.steps, i = st.indexOf(k); if (i < 0) st.push(k); else if (st.length > 1) st.splice(i, 1); else oms.toast('เปิดใช้อย่างน้อย 1 แบบช่อง'); },
            stepMove: function (k, d) { var st = this.rec.head.v.steps, i = st.indexOf(k), j = i + d; if (i < 0 || j < 0 || j >= st.length) return; st.splice(i, 1); st.splice(j, 0, k); },
            validate: function () { var h = this.rec.head, e = {}; if (!(h.code || '').trim()) e.code = 1; if (!(h.name || '').trim()) e.name = 1; this.errs = e; return !Object.keys(e).length; },
            firstBadTab: function () { return 0; },
            save: function () {
                var self = this;
                if (!this.validate()) { this.err = 'กรอกรหัสและชื่อกลยุทธ์'; this.goTab(0); return; }
                if (this.saving) return;
                var body = { id: this.rec.id, kind: cfg.kind, head: this.rec.head,
                    use: this.rec.use.map(function (u) { return { ownerId: u.ownerId || null, channelId: u.channelId || null, pkind: u.pkind || null, code: (u.code || '').trim() || null }; }) };
                this.err = ''; this.saving = true;
                P.postJson('/Outbound/Strategies/Save', body).then(function (r) {
                    self.saving = false;
                    oms.toast('บันทึก ' + self.rec.head.code + ' แล้ว');
                    self.isNew = false; self.orig = JSON.stringify(self.payload());
                    self.load(r.id); self.fetchRec(r.id);
                }).catch(function (e) { self.saving = false; self.err = e.message; });
            },
            add: function () {
                var src = this.rows.filter(function (r) { return r.isDefault; })[0];
                this.startNew({ id: null, head: { code: '', name: '', active: true, isDefault: false, note: '', v: JSON.parse(JSON.stringify(src ? src.v : {})), updatedAt: null, updatedBy: '' }, use: [], jobs: [] });
            },
            copy: function () {
                var h = JSON.parse(JSON.stringify(this.rec.head));
                h.code = h.code + '-2'; h.name = h.name + ' (สำเนา)'; h.isDefault = false;
                this.startNew({ id: null, head: h, use: [], jobs: [] });
            },
            addUse: function () { this.rec.use.push({ ownerId: '', channelId: '', pkind: '', code: '' }); this.goTab(this.tabs().length - 2); }
        });
    };
})();
