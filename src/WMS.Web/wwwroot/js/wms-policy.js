// Stock policy overview (MasterStockPolicyController): company default -> Storer -> SKU rows of master.InventoryPolicies.
// Blank select = inherit from the wider scope; the pane shows what that inherited value is.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var ROT = { FIFO: 'FIFO เข้าก่อนออกก่อน', FEFO: 'FEFO หมดอายุก่อนออกก่อน', LIFO: 'LIFO เข้าหลังออกก่อน' };
    var SIN = { None: 'ไม่เก็บ', Optional: 'ยิงได้ ไม่บังคับ', Required: 'บังคับครบทุกชิ้น' };
    var SOUT = { None: 'ไม่ยิง', Pick: 'ตอนหยิบ', Pack: 'ตอนแพ็ก', PickPack: 'หยิบ + แพ็ก' };
    var SCHK = { None: 'ไม่ตรวจ', Warn: 'เตือน แต่ให้ผ่าน', Strict: 'ต้องเป็น Serial ที่รับเข้า' };
    var SLVL = { Base: 'หน่วยฐาน (ทุกชิ้น)', Case: 'หน่วยที่รับ (เช่น 1 ลัง = 1 Serial)' };
    var LV = ['ทั้งบริษัท', 'Storer', 'SKU', 'SKU ของ Storer'];
    var s = function (v) { return v == null ? '' : String(v); };
    var tri = function (v) { return v === true ? 'true' : v === false ? 'false' : ''; };
    var unTri = function (v) { return v === 'true' ? true : v === 'false' ? false : null; };
    var num = function (v) { if (v === '' || v == null) return null; var x = Number(String(v).replace(/,/g, '')); return isNaN(x) ? NaN : x; };

    window.policyPage = function (cfg) {
        return P.realPage({ fullKey: 'wms.pol.full', base: '/Master/StockPolicy', getUrl: '/Master/StockPolicy/Get/', histUrl: '/Master/StockPolicy/History/', histTab: 4 }, {
            cfg: cfg, ROT: ROT, SIN: SIN, SOUT: SOUT, SCHK: SCHK, SLVL: SLVL,
            init: function () {
                var self = this; P.realKeys([['N', 'เพิ่มนโยบาย SKU']]);
                P.ctx = function () { return self.open && self.rec ? { rec: self.rec.item.code } : null; };
                self.load();
            },
            excel: null,
            tabs: function () { return this.isNew ? ['ขอบเขต', 'การจัดสรร', 'ล็อต', 'Serial'] : ['ขอบเขต', 'การจัดสรร', 'ล็อต', 'Serial', 'ประวัติ']; },
            lvText: function (l) { return LV[l] || ''; },
            lvChip: function (l) { return l === 0 ? 'acc' : l === 1 ? 'info' : 'mute'; },
            rotText: function (v) { return ROT[String(v || '').toUpperCase()] || v || '—'; },
            inText: function (v) { return SIN[v] || v; }, outText: function (v) { return SOUT[v] || v; }, chkText: function (v) { return SCHK[v] || v; },
            lvlText: function (v) { return SLVL[v] || v; },
            yn: function (v) { return v == null ? '' : v ? 'ใช่' : 'ไม่'; },
            // "ตามทั้งบริษัท (FIFO)" for the blank option of a select
            inh: function (txt) { var r = this.rec; if (!r || r.item.level === 0) return '—'; if (!r.up) return 'ตาม Storer ของ SKU'; return 'ตาม' + (r.up.from || 'ค่าที่กว้างกว่า') + (txt != null && txt !== '' ? ' (' + txt + ')' : ''); },
            up: function (k) { var u = this.rec && this.rec.up; if (!u) return null; return k.indexOf('s.') === 0 ? (u.serial || {})[k.slice(2)] : u[k]; },
            tplOpts: function () {
                var o = this.rec && this.rec.ownerScope, lvl = this.rec ? this.rec.item.level : 0;
                return (this.cfg.templates || []).filter(function (t) { return !t.ownerId || (lvl > 0 && t.ownerId === o); });
            },
            tplText: function (id) { var t = (this.cfg.templates || []).filter(function (x) { return x.id === id; })[0]; return t ? t.code + ' · ' + t.name : (id ? 'แม่แบบที่ปิดใช้แล้ว' : 'ไม่ใช้แม่แบบ'); },
            cell: function (o) { return o ? o.v : ''; },
            fromServer: function (j) {
                var r = j.row || {};
                return {
                    id: j.item.id, code: j.item.code, item: j.item, up: j.up, strat: j.strat, stock: j.stock, ownerScope: j.ownerScope,
                    head: {
                        productCode: '', rotation: s(r.allocationStrategy), shelf: s(r.minRemainingShelfLifeDays), lotTpl: s(r.lotAttributeTemplateId),
                        sIn: s(r.serialInbound), sOut: s(r.serialOutbound), sChk: s(r.serialCheck), sLoc: tri(r.serialCheckLocation), sLot: tri(r.serialCheckLot),
                        sLvl: s(r.serialPerLevel), sPat: s(r.serialPattern), sMin: s(r.serialMinLen), sMax: s(r.serialMaxLen),
                        sNorm: tri(r.serialNormalize), sPaste: tri(r.serialAllowPaste), legacy: '',
                    },
                };
            },
            payload: function () {
                if (!this.rec) return {};
                var h = this.rec.head;
                return {
                    key: this.rec.id || null, productCode: this.isNew ? String(h.productCode || '').trim() : null,
                    allocationStrategy: h.rotation || null, minRemainingShelfLifeDays: num(h.shelf), lotAttributeTemplateId: h.lotTpl || null,
                    serialInbound: h.sIn || null, serialOutbound: h.sOut || null, serialCheck: h.sChk || null,
                    serialCheckLocation: unTri(h.sLoc), serialCheckLot: unTri(h.sLot), serialPerLevel: h.sLvl || null,
                    serialPattern: h.sPat || null, serialMinLen: num(h.sMin), serialMaxLen: num(h.sMax),
                    serialNormalize: unTri(h.sNorm), serialAllowPaste: unTri(h.sPaste), serialLegacy: h.legacy || null,
                };
            },
            applyConfirm: function (k, v) { if (k === 'serialLegacy') this.rec.head.legacy = v; },
            validate: function () {
                var h = this.rec.head, e = {}, lvl = this.rec.item.level;
                if (this.isNew && !String(h.productCode || '').trim()) e.productCode = 1;
                var d = num(h.shelf);
                if (isNaN(d) || (d != null && (d < 0 || d > 3650 || d % 1))) e.shelf = 1;
                if (lvl === 0 && d == null) e.shelf = 1;
                var mn = num(h.sMin), mx = num(h.sMax);
                if (isNaN(mn) || (mn != null && (mn < 1 || mn > 100))) e.sMin = 1;
                if (isNaN(mx) || (mx != null && (mx < 1 || mx > 100))) e.sMax = 1;
                if (!e.sMin && !e.sMax && mn != null && mx != null && mn > mx) e.sMax = 1;
                this.errs = e; return !Object.keys(e).length;
            },
            firstBadTab: function () { var e = this.errs; return e.productCode ? 0 : e.shelf ? 1 : (e.sMin || e.sMax) ? 3 : 0; },
            add: function () {
                this.startNew({ id: null, code: '', item: { level: 2, code: '', name: '', has: false }, up: null, strat: null, stock: null, ownerScope: null,
                    head: { productCode: '', rotation: '', shelf: '', lotTpl: '', sIn: '', sOut: '', sChk: '', sLoc: '', sLot: '', sLvl: '', sPat: '', sMin: '', sMax: '', sNorm: '', sPaste: '', legacy: '' } });
                this.goTab(0);
            },
            // what really applies for rotation / shelf life after an Allocation Strategy is taken into account
            effRot: function () {
                var r = this.rec; if (!r) return '';
                if (r.strat) return r.strat.rot;
                return r.head.rotation || (r.up ? r.up.rotation : 'FIFO');
            },
            effShelf: function () {
                var r = this.rec; if (!r) return 0;
                if (r.strat) return r.strat.shelf;
                var d = num(r.head.shelf); return d != null && !isNaN(d) ? d : (r.up ? r.up.shelf : 0);
            },
            stratHref: function () { return this.rec && this.rec.strat && this.rec.strat.id ? '/Outbound/Strategies/Allocation?id=' + this.rec.strat.id : '/Outbound/Strategies/Allocation'; },
            ownCount: function (r) { return ['rot', 'shelf', 'lot', 'sIn', 'sOut', 'sChk'].filter(function (k) { return r[k] && r[k].own; }).length; },
            ago: function (d) {
                if (!d) return '';
                var m = Math.round((Date.now() - new Date(d).getTime()) / 60000);
                return m < 1 ? 'เมื่อสักครู่' : m < 60 ? m + ' นาทีก่อน' : m < 1440 ? Math.floor(m / 60) + ' ชม.ก่อน' : Math.floor(m / 1440) + ' วันก่อน';
            },
        });
    };
})();
