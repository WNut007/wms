// Alpine apps for the master-data pages (SKU, Pack Key): list -> side pane, keyboard first.
// Shared chrome (sections, maximize, F1) comes from wms-pages.js.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    var EMPTY = '00000000-0000-0000-0000-000000000000';
    var num = function (v) { if (v === '' || v == null) return null; var n = Number(String(v).replace(/,/g, '')); return isNaN(n) ? NaN : n; };
    var str = function (v) { return v == null ? '' : String(v); };
    var nul = function (v) { return v === '' || v == null ? null : v; };
    var fmt = function (n) { return n == null ? '' : Number(n).toLocaleString('en-US', { maximumFractionDigits: 4 }); };
    var when = function (d) { if (!d) return ''; var x = new Date(/Z$|[+-]\d\d:\d\d$/.test(d) ? d : d + 'Z'); return x.toLocaleString('th-TH', { day: '2-digit', month: '2-digit', year: '2-digit', hour: '2-digit', minute: '2-digit' }); };
    var typing = function (e) { var t = e.target; return t && (t.isContentEditable || /^(INPUT|SELECT|TEXTAREA)$/.test(t.tagName)); };
    var blocked = function () { return document.querySelector('.mdl, .kb, .pkm, .snp'); };

    var FIELD = {
        Code: 'รหัส', Name: 'ชื่อ', OwnerId: 'เจ้าของสินค้า', CategoryId: 'หมวด', Brand: 'แบรนด์', SellPrice: 'ราคาขาย', CostPrice: 'ต้นทุน',
        VelocityClass: 'ABC', Status: 'สถานะ', TrackingMethod: 'การติดตาม', UseCatchWeight: 'ชั่งตอนหยิบ', ShelfLifeDays: 'อายุสินค้า (วัน)',
        PackKeyId: 'Pack Key', BaseUomId: 'หน่วยฐาน', Barcode: 'บาร์โค้ด', BarcodeType: 'ประเภท', IsPrimary: 'หลัก', IsActive: 'ใช้งาน', Note: 'หมายเหตุ',
        Notes: 'หมายเหตุ', QtyPerBase: '= ฐาน', LevelType: 'ระดับ', UomId: 'หน่วย', LengthCm: 'ยาว', WidthCm: 'กว้าง', HeightCm: 'สูง', WeightKg: 'กก.',
        LevelNo: 'ลำดับ', Label: 'ชื่อหน่วย', UseReceive: 'ใช้รับ', UsePick: 'ใช้หยิบ', UsePack: 'ใช้แพ็ก', Ti: 'TI', Hi: 'HI',
        MinRemainingShelfLifeDays: 'อายุเหลือขั้นต่ำ', LotAttributeTemplateId: 'แม่แบบ Lot',
        TransferNumber: 'เลขที่', FromWarehouseId: 'คลังต้นทาง', ToWarehouseId: 'คลังปลายทาง', Reason: 'เหตุผล', ShipDate: 'วันส่ง',
        ExpectedDate: 'คาดว่าถึง', VehicleRef: 'ขนส่ง', ExternalRef: 'เลขอ้างอิง', RequestedBy: 'ผู้สร้าง', RequestedAt: 'สร้างเมื่อ',
        SubmittedAt: 'ส่งขออนุมัติ', ApprovedAt: 'อนุมัติ', DispatchedAt: 'ส่งออก', ReceivedAt: 'รับเข้า', CancelledAt: 'ยกเลิก', CancelReason: 'เหตุผลยกเลิก',
        SubmittedBy: 'ผู้ส่ง', ApprovedBy: 'ผู้อนุมัติ', DispatchedBy: 'ผู้ส่งออก', ReceivedBy: 'ผู้รับ', CancelledBy: 'ผู้ยกเลิก', LossReason: 'เหตุผลสูญหาย',
        LineNumber: 'ลำดับ', FromLocationId: 'ตำแหน่งต้นทาง', ToLocationId: 'รับเข้าที่', QtyRequested: 'จำนวน (ฐาน)', QtyDispatched: 'ส่งออก',
        QtyReceived: 'รับเข้า', PoNumber: 'เลขที่ PO', SupplierId: 'ผู้ขาย', OrderDate: 'วันที่สั่ง', Source: 'ที่มา', SourceRef: 'อ้างอิงที่มา',
        OverReceivePct: 'ยอมรับเกิน %', CloseReason: 'เหตุผลปิด', ExpectedQuantity: 'สั่ง (ฐาน)', ReceivedQuantity: 'รับ (ฐาน)', ExpectedLot: 'Lot ที่คาด',
        ExpectedExpiry: 'หมดอายุที่คาด', ReceivingNumber: 'เลขที่ใบรับ', Mode: 'แบบ', BlindReason: 'เหตุผลไม่มี PO', LocationId: 'ตำแหน่ง',
        LotNumber: 'Lot', PalletNumber: 'LPN', EntryUomId: 'หน่วย', EntryQuantity: 'จำนวน', ManufactureDate: 'วันผลิต', ExpiryDate: 'วันหมดอายุ',
        PurchaseOrderId: 'PO', PurchaseOrderLineId: 'บรรทัด PO', LinkedAt: 'ผูก PO ภายหลังเมื่อ', AsnId: 'ASN', AsnCloseReason: 'เหตุผลที่ต่างจาก ASN', LpnNumber: 'LPN', LpnType: 'ชนิด LPN', WarehouseId: 'คลัง', OrderQuantity: 'จำนวน', OrderUomId: 'หน่วย', StockId: 'แถวสต็อก', LotId: 'Lot', PalletId: 'LPN', TransitLocationId: 'ตำแหน่งระหว่างทาง', QtyWrittenOff: 'ตัดสูญหาย',
        FullName: 'ชื่อ', Email: 'อีเมล', Position: 'ตำแหน่ง', EmployeeCode: 'รหัสพนักงาน', HomeOrgUnitId: 'สังกัด', UserType: 'ประเภทผู้ใช้',
        AllOwners: 'เห็นทุก Storer', MustChangePassword: 'ต้องเปลี่ยนรหัสผ่าน', FailedLoginAttempts: 'ใส่รหัสผิด', LockedUntil: 'ล็อกถึง',
        ParentId: 'อยู่ภายใต้', UnitType: 'ประเภท', NameEn: 'ชื่ออังกฤษ', ManagerUserId: 'หัวหน้า', TaxBranchCode: 'เลขสาขา (ภาษี)', SortOrder: 'ลำดับ',
        Description: 'คำอธิบาย', RoleId: 'บทบาท', ScopeOrgUnitId: 'ขอบเขต', ValidFrom: 'เริ่ม', ValidTo: 'หมดอายุ', FunctionId: 'เมนู',
        CanView: 'ดู', CanAdd: 'สร้าง', CanEdit: 'แก้ไข', CanApprove: 'อนุมัติ', CanDelete: 'ลบ', CanExport: 'ส่งออก',
        KitType: 'ชนิดสินค้า (ชุด)', VersionNo: 'เวอร์ชัน', YieldQtyBase: 'ได้ต่อครั้ง', AllowPartialKit: 'ขาดชิ้นส่วนได้', InboundMode: 'รับเข้าชุด', PriceSplit: 'แบ่งราคา',
        SameLotPerComponent: 'ล็อตเดียวกัน', OutputLotRule: 'ล็อตของชุด', ExpiryRule: 'วันหมดอายุชุด', OnShortage: 'เมื่อของขาด', DefaultStationLocationId: 'สถานีประกอบ',
        EffectiveFrom: 'ใช้ตั้งแต่', ComponentProductId: 'ชิ้นส่วน', QtyBase: 'ต่อ 1 ชุด (ฐาน)', EntryQty: 'จำนวนที่กรอก', IsGift: 'ของแถม', IsPackaging: 'วัสดุแพ็ก',
        ScrapPct: 'เผื่อเสีย %', PricePct: 'สัดส่วนราคา %', SubstituteProductId: 'สินค้าใช้แทน', Priority: 'ลำดับ'
    };
    var SKIP = { CreatedAt: 1, UpdatedAt: 1, CreatedBy: 1, UpdatedBy: 1, Id: 1, ProductId: 1, PackKeyId_parent: 1, Version: 1, NodePath: 1, Depth: 1, AssignedBy: 1, PasswordHash: 1, PinHash: 1, BadgeCode: 1, PinSetAt: 1, IsSystemRole: 1, KitProductId: 1, BomId: 1, BomLineId: 1 };
    var ENT = { 'inventory.TransferOrders': 'ใบโอน', 'inventory.TransferOrderLines': 'รายการ', 'master.Products': 'สินค้า', 'master.ProductBarcodes': 'บาร์โค้ด', 'master.PackKeys': 'Pack Key', 'master.PackKeyLevels': 'ระดับหน่วย', 'master.InventoryPolicies': 'นโยบาย Lot', 'inbound.PurchaseOrders': 'PO', 'inbound.PurchaseOrderLines': 'รายการ', 'inbound.ReceivingHeaders': 'ใบรับ', 'inbound.ReceivingLines': 'รายการ', 'security.Users': 'ผู้ใช้', 'security.UserRoles': 'บทบาทของผู้ใช้', 'security.Roles': 'บทบาท', 'security.RoleFunctionPermissions': 'สิทธิ์', 'security.OrgUnits': 'หน่วยงาน', 'master.ProductBoms': 'BOM', 'master.ProductBomLines': 'ชิ้นส่วนชุด', 'master.ProductBomSubstitutes': 'สินค้าใช้แทน' };
    P.histTabOf = function (o, self) { return typeof o.histTab === 'function' ? o.histTab.call(self) : o.histTab; };
    P.histField = FIELD; P.histEnt = ENT; P.histSkip = SKIP; // other page scripts add their labels
    var ACT = { I: 'เพิ่ม', U: 'แก้ไข', D: 'ลบ', B: 'หลายแถว' };

    // History = one compact row per change (who · what · short summary · when); the full field list
    // opens in a popover on hover / keyboard focus (Nut007 2026-12-18: rows take less space).
    function historyHtml(rows, loading) {
        if (loading) return '<span class="skel" style="width:70%;margin:10px 0"></span><span class="skel" style="width:50%"></span>';
        if (!rows.length) return '<p class="hint" style="margin:0">ยังไม่มีประวัติ</p>';
        var plain = { 'master.Products': 1, 'master.PackKeys': 1, 'inventory.TransferOrders': 1, 'inbound.PurchaseOrders': 1, 'inbound.ReceivingHeaders': 1, 'security.OrgUnits': 1, 'security.Users': 1, 'security.Roles': 1 };
        return '<div class="tl">' + rows.map(function (r) {
            var a = r.action === 'B' ? 'B' : r.action;
            var ch = [];
            try { ch = JSON.parse(r.changes || '[]'); } catch (e) { }
            var shown = ch.filter(function (c) { return !SKIP[c.f] && !(P.histSkip && P.histSkip[c.f]); });
            if (a === 'U' && !shown.length && ch.length) return '';   // only hidden / technical fields changed
            var rv = function (c, v) { return (P.histResolve && P.histResolve(c.f, v)) || v; };
            var name = function (c) { return FIELD[c.f] || c.f; };
            var lines = shown.map(function (c) {
                var o = c.o == null ? '' : '<em class="o">' + P.esc(rv(c, c.o)) + '</em> → ';
                return '<span>' + P.esc(name(c)) + '</span><span>' + o + '<em class="n">' + P.esc(c.n == null ? '—' : rv(c, c.n)) + '</em></span>';
            }).join('');
            var sum = '';
            if (shown.length === 1 && a === 'U') {
                var c1 = shown[0];
                sum = P.esc(name(c1)) + ' <em class="o">' + P.esc(c1.o == null ? '—' : rv(c1, c1.o)) + '</em> → <em class="n">' + P.esc(c1.n == null ? '—' : rv(c1, c1.n)) + '</em>';
            } else if (shown.length) {
                sum = P.esc(shown.slice(0, 3).map(name).join(', ')) + (shown.length > 3 ? ' <span class="more">+' + (shown.length - 3) + '</span>' : '');
            }
            var what = P.esc(ACT[a] || a) + ' ' + P.esc(ENT[r.entityType] || r.entityType) +
                (!plain[r.entityType] && r.label ? ' <b class="mono">' + P.esc(r.label) + '</b>' : '');
            return '<div class="it"' + (lines ? ' tabindex="0"' : '') + '><span class="act ' + a + '">' + a + '</span>' +
                '<div class="w"><b>' + P.esc(r.userName || 'ระบบ') + '</b> · ' + what + (r.reason ? ' · ' + P.esc(r.reason) : '') +
                (sum ? '<span class="sm"> · ' + sum + '</span>' : '') + '</div><time>' + when(r.occurredAt) + '</time>' +
                (lines ? '<div class="ch"><div class="ch-h">' + what + ' · ' + shown.length + ' ช่อง</div>' + lines + '</div>' : '') + '</div>';
        }).join('') + '</div>';
    }

    // Base for both pages: list paging + pane open / close / dirty guard / keyboard.
        // ---------- error navigator helpers (shared by every list -> pane form) ----------
    function errText(n) { return n ? String(n.textContent || '').replace(/\s+/g, ' ').replace(/\*/g, '').trim() : ''; }
    function errCollect(root) {
        if (!root) return [];
        var out = [];
        Array.prototype.forEach.call(root.querySelectorAll('.of-sec'), function (sec) {
            Array.prototype.forEach.call(sec.querySelectorAll('input.bad, select.bad, textarea.bad, .bad[tabindex]'), function (el) {
                if (el.disabled) return;
                var label = '', where = '', td = el.closest('td'), fld = el.closest('.fld');
                if (td && td.closest('table')) {
                    var tr = td.parentElement, table = td.closest('table');
                    var ths = table.querySelectorAll('thead tr:first-child th'), col = 0;
                    for (var k = 0; k < tr.children.length && tr.children[k] !== td; k++) if (tr.children[k].tagName === 'TD' || tr.children[k].tagName === 'TH') col += tr.children[k].colSpan || 1;
                    var th = ths[col]; label = th ? errText(th.querySelector('.lbl') || th.firstChild) || errText(th) : '';
                    where = tr.getAttribute('data-errrow') || ('บรรทัด ' + (Array.prototype.indexOf.call(tr.parentElement.children, tr) + 1));
                } else if (fld) {
                    var sp = fld.querySelector(':scope > span'); label = errText(sp);
                }
                var secTitle = errText(sec.querySelector('h2 .n')) + ' ' + errText((sec.querySelector('h2') || {}).childNodes ? Array.prototype.find.call(sec.querySelector('h2').childNodes, function (n) { return n.nodeType === 3 && n.textContent.trim(); }) : null);
                var cell = td || fld;
                var ovr = cell && cell.querySelector('.ovr, .fe');
                var msg = el.getAttribute('data-msg') || (ovr && errText(ovr)) || (el.value === '' || el.value == null ? 'ต้องกรอก' : 'ค่าไม่ถูกต้อง');
                if (!where) where = secTitle.trim();
                out.push({ el: el, label: label || el.getAttribute('aria-label') || el.placeholder || 'ช่องนี้', where: where, msg: msg, sec: secTitle.trim() });
            });
        });
        return out;
    }
    function errShow(it, i, n) {
        var el = it.el, sec = el.closest('.of-sec');
        if (sec) sec.classList.remove('col');
        el.scrollIntoView({ block: 'center', inline: 'nearest' });
        // a grid with frozen (sticky) left columns: keep the cell right of them
        var gs = el.closest('.gs'), td = el.closest('td');
        if (gs && td) {
            var fz = 0; Array.prototype.forEach.call(td.parentElement.children, function (c) { if (getComputedStyle(c).position === 'sticky' && c !== td && c.offsetLeft < td.offsetLeft) fz = Math.max(fz, c.getBoundingClientRect().right); });
            var r = el.getBoundingClientRect(), gr = gs.getBoundingClientRect();
            if (fz && r.left < fz + 8) gs.scrollLeft -= (fz + 8 - r.left);
            else if (r.right > gr.right - 8) gs.scrollLeft += (r.right - gr.right + 8);
        }
        document.querySelectorAll('tr.ejrow').forEach(function (t) { t.classList.remove('ejrow'); });
        if (td) td.parentElement.classList.add('ejrow');
        try { el.focus({ preventScroll: true }); } catch (e) { el.focus(); }
        if (el.tagName === 'INPUT' && el.select && el.type !== 'date') try { el.select(); } catch (e) { }
        var tip = document.getElementById('ejtip');
        if (!tip) { tip = document.createElement('div'); tip.id = 'ejtip'; tip.className = 'ejtip'; document.body.appendChild(tip); }
        tip.textContent = it.msg + (n > 1 ? ' · จุดที่ ' + (i + 1) + ' จาก ' + n : '');
        var b = el.getBoundingClientRect();
        tip.style.display = 'block'; tip.style.left = Math.max(4, Math.min(b.left, window.innerWidth - tip.offsetWidth - 8)) + 'px';
        tip.style.top = (b.bottom + 6 + tip.offsetHeight > window.innerHeight - 70 ? b.top - tip.offsetHeight - 6 : b.bottom + 6) + 'px';
        var hide = function () { tip.style.display = 'none'; el.removeEventListener('input', hide); el.removeEventListener('change', hide); el.removeEventListener('blur', hide); };
        el.addEventListener('input', hide); el.addEventListener('change', hide); el.addEventListener('blur', hide);
    }

    function listPane(o) {
        return {
            q: '', status: '', sort: '', sel: [], page: 1, size: 50, rows: [], total: 0, pages: 1, loading: false, slowList: false, selIdx: -1,
            open: false, full: localStorage.getItem(o.fullKey) === '1', tab: 0, rec: null, orig: '', isNew: false,
            recLoading: false, slowRec: false, stale: true, saving: false, err: '', errs: {}, history: [], histLoading: false,
            errList: [], errI: 0, errOpen: false,
            rangeText: function () {
                if (!this.total) return 'ไม่มีรายการ';
                var a = (this.page - 1) * this.size + 1, b = Math.min(this.total, this.page * this.size);
                return 'แสดง ' + a + '–' + b + ' จาก ' + this.total.toLocaleString();
            },
            // OMS pager text: "แสดง 1–25 จาก 120 รายการ · โหลดทีละหน้าจากเซิร์ฟเวอร์"
            rangeHtml: function () {
                var n = function (x) { return Number(x).toLocaleString('en-US'); };
                var a = this.total ? (this.page - 1) * this.size + 1 : 0, b = Math.min(this.total, this.page * this.size);
                return 'แสดง <b>' + n(a) + '–' + n(b) + '</b> จาก <b>' + n(this.total) + '</b> รายการ · โหลดทีละหน้าจากเซิร์ฟเวอร์';
            },
            search: function () { this.page = 1; this.selIdx = -1; this.load(); },
            go: function (p) { this.page = Math.max(1, Math.min(this.pages, p)); this.load(); },
            load: function (keepId) {
                var self = this;
                self.loading = true;
                var prm = self.params(); if (self.sort) prm.sort = self.sort;
                var p = P.getJson(o.dataUrl + '?' + new URLSearchParams(prm).toString());
                P.slow(p, function (v) { self.slowList = v; });
                return p.then(function (j) {
                    self.rows = j.items || []; self.total = j.total || 0; self.pages = Math.max(1, j.totalPages || 1);
                    if (j.counts) { var c = {}; j.counts.forEach(function (x) { c[x.status] = x.count; }); self.counts = c; }
                    var id = keepId || (self.rec && self.rec.id);
                    var i = id ? self.rows.findIndex(function (r) { return r.id === id; }) : -1;
                    self.selIdx = i >= 0 ? i : (self.selIdx >= self.rows.length ? self.rows.length - 1 : self.selIdx);
                }).catch(function (e) { oms.toast(e.message); }).finally(function () { self.loading = false; });
            },
            // OMS parity: sortable headers. Click = ascending, again = descending, third = page default.
            sortBy: function (k) { this.sort = this.sort === k ? '-' + k : this.sort === '-' + k ? '' : k; this.search(); },
            sortIco: function (k) { return this.sort === k ? 'ti-arrow-narrow-up' : this.sort === '-' + k ? 'ti-arrow-narrow-down' : ''; },
            sortOn: function (k) { return this.sort === k || this.sort === '-' + k; },
            // OMS parity: row checkboxes (kept across list pages) + bulk bar
            isSel: function (id) { return this.sel.indexOf(id) >= 0; },
            toggleSel: function (id, on) { var i = this.sel.indexOf(id); if (on && i < 0) this.sel.push(id); else if (!on && i >= 0) this.sel.splice(i, 1); },
            pageSel: function () { var self = this; return self.rows.length > 0 && self.rows.every(function (r) { return self.isSel(r.id); }); },
            pageSome: function () { var self = this; return !self.pageSel() && self.rows.some(function (r) { return self.isSel(r.id); }); },
            selectPage: function (on) { var self = this; self.rows.forEach(function (r) { self.toggleSel(r.id, on); }); },
            clearSel: function () { this.sel = []; },
            selRows: function () { var self = this; return self.rows.filter(function (r) { return self.isSel(r.id); }); },
            exportHref: function (base, selectedOnly) {
                var p = this.params(); delete p.page; delete p.size;
                if (this.sort) p.sort = this.sort;
                if (selectedOnly && this.sel.length) p.ids = this.sel.join(',');
                return base + '?' + new URLSearchParams(p).toString();
            },
            // Runs one server action over the selected rows (the server goes order by order and
            // reports each result), then reloads. opts: { url, title, message, ok, danger, done }
            bulkRun: function (opts) {
                var self = this, ids = self.sel.slice();
                if (!ids.length || self.bulkBusy) return Promise.resolve();
                return oms.ask({ title: opts.title, message: opts.message, ok: opts.ok, cancel: 'ยกเลิก', danger: !!opts.danger }).then(function (y) {
                    if (!y) return;
                    self.bulkBusy = true;
                    return P.postJson(opts.url, Object.assign({ ids: ids }, opts.body || {})).then(function (j) {
                        var bad = (j.results || []).filter(function (r) { return !r.ok; });
                        oms.toast((opts.done || 'เสร็จแล้ว') + ' ' + j.ok + ' รายการ' + (bad.length ? ' · ไม่สำเร็จ ' + bad.length : ''));
                        self.bulkFail = bad.map(function (r) { var x = self.rows.find(function (w) { return w.id === r.id; }); return { no: x ? (x.code || x.soNumber || x.poNumber || '') : '', msg: r.message }; });
                        self.sel = bad.map(function (r) { return r.id; });
                        return self.load();
                    }).catch(function (e) { oms.toast(e.message); }).finally(function () { self.bulkBusy = false; });
                });
            },
            bulkBusy: false, bulkFail: [],
            dirty: function () { return !!this.rec && JSON.stringify(this.payload()) !== this.orig; },
            bad: function (f) { return !!this.errs[f]; },
            guard: function () {
                if (!this.open || !this.dirty()) return Promise.resolve(true);
                return oms.ask({ title: 'ทิ้งการแก้ไข?', message: 'มีการแก้ไขที่ยังไม่บันทึก ถ้าไปต่อการแก้ไขนี้จะหายไป', ok: 'ทิ้งการแก้ไข', cancel: 'กลับไปแก้ต่อ', danger: true });
            },
            close: function () { var self = this; self.guard().then(function (y) { if (y) { self.open = false; self.stale = true; self.err = ''; } }); },
            toggleFull: function () { this.full = !this.full; localStorage.setItem(o.fullKey, this.full ? '1' : '0'); },
            // full form -> back to the plain list (closes the record; asks first if unsaved)
            back: function () { this.close(); },
            // empty state shared by every list page
            FILTERS: ['q', 'status', 'owner', 'ownerF', 'packKey', 'supplier', 'wh', 'source', 'mode', 'from', 'to'],
            filtered: function () { var self = this; return self.FILTERS.some(function (k) { return k in self && !!self[k]; }); },
            clearFilters: function () { var self = this; self.FILTERS.forEach(function (k) { if (k in self && typeof self[k] === 'string') self[k] = ''; }); self.search(); },
            emptyTitle: function (noun) { return this.filtered() ? 'ไม่พบ' + noun + 'ตามตัวกรองนี้' : 'ยังไม่มี' + noun; },
            emptyHint: function () { return this.filtered() ? 'ลองเปลี่ยนตัวกรองหรือคำค้นหา' : 'กด N เพื่อสร้างรายการแรก'; },
            // record position across all pages, e.g. "3 / 120"
            posText: function () { if (this.isNew || this.selIdx < 0 || !this.total) return ''; return ((this.page - 1) * this.size + this.selIdx + 1).toLocaleString() + ' / ' + this.total.toLocaleString(); },
            canStep: function (d) { if (this.isNew || this.selIdx < 0) return false; var at = (this.page - 1) * this.size + this.selIdx + d; return at >= 0 && at < this.total; },
            // ---- sub-grid rows (same as OMS order grid): entry row on top, Enter adds, hover trash / Ctrl+Delete removes ----
            // page defines ent: { name: {...} } and entNew(name) -> blank entry
            gridAdd: function (name, arr, need) {
                var self = this, e = self.ent[name], miss = (need || []).filter(function (k) { return !String(e[k] == null ? '' : e[k]).trim(); });
                if (miss.length) { var m = self.$root.querySelector('[data-ent="' + name + '"] [data-f="' + miss[0] + '"]'); if (m) m.focus(); return null; }
                var row = JSON.parse(JSON.stringify(e)); arr.push(row);
                self.ent[name] = self.entNew(name, arr);
                self.$nextTick(function () { var f = self.$root.querySelector('[data-ent="' + name + '"] .in'); if (f) f.focus(); });
                return row;
            },
            entReset: function () { var s = this; if (!s.ent || !s.entNew || !s.rec) return; Object.keys(s.ent).forEach(function (k) { s.ent[k] = s.entNew(k); }); },
            gridDel: function (arr, i, label) {
                var self = this, r = arr[i];
                oms.ask({ title: 'ลบรายการนี้?', message: (label ? label + ' · ' : '') + 'มีผลเมื่อกดบันทึก', ok: 'ลบ', cancel: 'ยกเลิก', danger: true })
                    .then(function (y) { if (y && arr.indexOf(r) >= 0) arr.splice(arr.indexOf(r), 1); });
            },
            gridKey: function (ev, arr, i, label) { if ((ev.ctrlKey || ev.metaKey) && ev.key === 'Delete') { ev.preventDefault(); this.gridDel(arr, i, label); } },
            // ---------- save -> jump to the first field that must be fixed (rule for every form) ----------
            // Order = DOM order inside the pane: section 1 (header) first, then later sections; inside a grid row by row,
            // left to right. Each item switches to its section/tab, expands it, scrolls the grid both ways and focuses.
            errStart: function () {
                var self = this;
                self.errOpen = false;
                self.$nextTick(function () {
                    self.errList = errCollect(self.$refs.body);
                    self.errI = 0;
                    if (self.errList.length) self.errGo(0);
                });
            },
            errGo: function (i) {
                var self = this, list = self.errList;
                if (!list.length) return;
                i = (i + list.length) % list.length; self.errI = i; self.errOpen = false;
                var it = list[i];
                if (!it.el.isConnected) { self.errStart(); return; }
                var secs = self.$refs.body ? Array.prototype.slice.call(self.$refs.body.querySelectorAll('.of-sec')) : [];
                var si = secs.indexOf(it.el.closest('.of-sec'));
                if (si >= 0 && si !== self.tab && si < self.tabs().length) self.goTab(si);
                self.$nextTick(function () { setTimeout(function () { errShow(it, i, list.length); }, self.full ? 260 : 0); });
            },
            errNext: function (d) {
                if (!this.errList.length) return;
                // fields fixed since the last save drop out of the list; keep the place
                var cur = this.errList[this.errI], fresh = errCollect(this.$refs.body);
                if (!fresh.length) { this.errList = []; this.err = ''; return; }
                var at = cur ? fresh.findIndex(function (x) { return x.el === cur.el; }) : -1;
                this.errList = fresh;
                this.errGo(at >= 0 ? at + (d || 1) : (d < 0 ? Math.min(this.errI, fresh.length) - 1 : Math.min(this.errI, fresh.length - 1)));
            },
            errLabel: function (it) { return it ? (it.where ? it.where + ' · ' : '') + it.label + ': ' + it.msg : ''; },
            goTab: function (i) {
                this.tab = i;
                var self = this;
                if (i === P.histTabOf(o, self) && !self.isNew) self.loadHistory();
                if (!self.full) return;
                self.$nextTick(function () {
                    var s = self.$refs.body && self.$refs.body.querySelectorAll('.of-sec')[i];
                    if (s) { s.classList.remove('col'); s.scrollIntoView({ block: 'start', behavior: 'smooth' }); }
                });
            },
            openRow: function (i) {
                var self = this, r = self.rows[i];
                if (!r) return;
                if (self.open && self.rec && self.rec.id === r.id) { self.selIdx = i; return; }
                self.guard().then(function (y) { if (y) { self.selIdx = i; self.fetchRec(r.id); } });
            },
            // prev / next record; crosses into the next / previous list page
            step: function (d) {
                var self = this, i = self.selIdx + d;
                if (!self.canStep(d)) return;
                if (i >= 0 && i < self.rows.length) { self.openRow(i); return; }
                self.guard().then(function (y) {
                    if (!y) return;
                    self.page += d; self.orig = JSON.stringify(self.payload());
                    self.load().then(function () { var j = d > 0 ? 0 : self.rows.length - 1; if (self.rows[j]) { self.selIdx = j; self.fetchRec(self.rows[j].id); } });
                });
            },
            fetchRec: function (id) {
                var self = this;
                // pane stays where it is; the old record dims under a loading bar until the new data swaps in
                self.recLoading = true; self.open = true; self.err = ''; self.errs = {}; self.history = [];
                var p = P.getJson(o.getUrl + id);
                P.slow(p, function (v) { self.slowRec = v; });
                return p.then(function (j) {
                    self.rec = self.fromServer(j); self.isNew = false; self.stale = false;
                    self.orig = JSON.stringify(self.payload());
                    self.afterOpen();
                    if (self.tab === P.histTabOf(o, self) || self.full) self.loadHistory();
                }).catch(function (e) { if (self.stale) self.open = false; oms.toast(e.message); }).finally(function () { self.recLoading = false; });
            },
            loadHistory: function () {
                var self = this;
                if (!self.rec || !self.rec.id) return;
                self.histLoading = true;
                P.getJson(o.histUrl + self.rec.id).then(function (j) { self.history = j; })
                    .catch(function () { self.history = []; }).finally(function () { self.histLoading = false; });
            },
            historyHtml: function () { return historyHtml(this.history, this.histLoading); },
            startNew: function (rec) {
                this.rec = rec; this.isNew = true; this.open = true; this.stale = false; this.tab = 0; this.selIdx = -1;
                this.err = ''; this.errs = {}; this.history = [];
                this.orig = JSON.stringify(this.payload());
                this.afterOpen();
                var self = this;
                self.$nextTick(function () { var f = self.$refs.body && self.$refs.body.querySelector('.of-sec .f:not([disabled])'); if (f) f.focus(); });
            },
            save: function (andNew) {
                var self = this;
                if (self.saving || !self.rec) return;
                if (!self.validate()) {
                    self.err = 'กรอกช่องที่มีกรอบแดงให้ครบ';
                    var t = self.firstBadTab(); if (t >= 0) self.goTab(t);
                    self.errStart();
                    return;
                }
                self.saving = true; self.err = ''; self.errList = [];
                P.postJson(o.saveUrl, self.payload()).then(function (j) {
                    oms.toast(self.rec.code ? 'บันทึก ' + self.rec.code + ' แล้ว' : 'บันทึกแล้ว');
                    if (andNew) { self.orig = JSON.stringify(self.payload()); self.load(); self.add(self.carry()); }
                    else { self.load(j.id); self.fetchRec(j.id); }
                }).catch(function (e) {
                    if (e.data && e.data.confirm === 'serialLegacy' && self.applyConfirm) {
                        self.saving = false;
                        return P.askSerialLegacy(e.data.qty).then(function (v) { if (v) { self.applyConfirm('serialLegacy', v); setTimeout(function () { self.save(andNew); }); } });
                    }
                    self.err = e.message;
                }).finally(function () { self.saving = false; });
            },
            listKey: function (e) {
                if (blocked()) return;
                var self = this;
                if ((e.ctrlKey || e.metaKey) && (e.key === 's' || e.key === 'S')) { if (self.open) { e.preventDefault(); self.save(e.shiftKey); } return; }
                if (self.open) {
                    if (e.key === 'Escape') { e.preventDefault(); if (self.errOpen) { self.errOpen = false; return; } self.close(); return; }
                    if (e.key === 'F11') { e.preventDefault(); self.toggleFull(); return; }
                    if (e.key === 'F8' && self.errList.length) { e.preventDefault(); self.errNext(e.shiftKey ? -1 : 1); return; }
                    if (e.altKey && e.key === 'ArrowLeft' && self.full) { e.preventDefault(); self.back(); return; }
                    if (e.altKey && e.key === 'ArrowUp') { e.preventDefault(); if (!self.isNew) self.step(-1); return; }
                    if (e.altKey && e.key === 'ArrowDown') { e.preventDefault(); if (!self.isNew) self.step(1); return; }
                    var m = (e.ctrlKey || e.metaKey) && /^Digit([1-9])$/.exec(e.code);
                    if (m && +m[1] <= self.tabs().length) { e.preventDefault(); self.goTab(+m[1] - 1); }
                    return;
                }
                if (e.key === '/' && !typing(e)) { e.preventDefault(); self.$refs.q.focus(); return; }
                if (typing(e) && !(e.target === self.$refs.q && (e.key === 'ArrowDown'))) return;
                if (e.key === 'n' || e.key === 'N') { e.preventDefault(); self.add(); }
                else if (e.key === 'ArrowDown') { e.preventDefault(); if (e.target === self.$refs.q) e.target.blur(); self.selIdx = Math.min(self.rows.length - 1, self.selIdx + 1); }
                else if (e.key === 'ArrowUp') { e.preventDefault(); self.selIdx = Math.max(0, self.selIdx - 1); }
                else if (e.key === 'Enter' && self.selIdx >= 0) { e.preventDefault(); self.openRow(self.selIdx); }
            },
            fmt: fmt
        };
    }

    // Default Pack Key unit when a SKU is picked (cascade combo): the biggest unit allowed for the job
    // (use = 'receive' | 'pick'), skipping pallet / layer levels; falls back to the biggest unit, then base.
    function defUnit(units, use) {
        var us = (units || []).slice().sort(function (a, b) { return b.qtyPerBase - a.qtyPerBase; });
        var ok = us.filter(function (u) { return use === 'pick' ? u.usePick !== false : use === 'receive' ? u.useReceive !== false : true; });
        if (!ok.length) ok = us;
        return ok.find(function (u) { return u.levelType !== 'Pallet' && u.levelType !== 'Layer'; }) || ok[0] || null;
    }

    // Multi-column SKU combo for document entry rows: same behaviour and markup as the OMS order grid
    // (type -> list opens under the box, teleported to <body>, Up/Down + Enter, Esc; picked item shows as a
    // code box + name, click it to search again). Markup: Views/Shared/_WmsSkuAc.cshtml.
    //   o.url(q)        -> request url;   o.rows(j) -> hits (and lets the page merge units);
    //   o.cols          -> [{ h, f(row) -> text, cls, num }];   o.pick -> page method name to call with the row;
    //   o.code(row) / o.name(row) -> text for the picked box;   o.ready() -> false to block (e.g. no Storer yet).
    // The page keeps ent.scan (search text) and ent.pick (picked row); Enter before results arrive -> page scan().
    function skuAc(o) {
        var esc = function (x) { return String(x).replace(/[&<>"]/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]; }); };
        return {
            ac: { hits: [], hi: 0, open: false, pos: {}, busy: false, seq: 0, done: null, prev: null, bound: false },
            acCols: o.cols,
            acCode: function (r) { return r ? o.code(r) : ''; },
            acName: function (r) { return r ? o.name(r) : ''; },
            acCell: function (c, r) { var t = c.f.call(this, r); return t == null || t === '' ? '<span class="dim">—</span>' : c.raw ? t : this.acMark(t); },
            acMark: function (t) {
                var q = (this.ent.scan || '').trim(); t = t == null ? '' : String(t);
                var i = q ? t.toLowerCase().indexOf(q.toLowerCase()) : -1;
                return i < 0 ? esc(t) : esc(t.slice(0, i)) + '<mark>' + esc(t.slice(i, i + q.length)) + '</mark>' + esc(t.slice(i + q.length));
            },
            acInput: function () {
                var self = this, ac = this.ac, q = (this.ent.scan || '').trim(), my = ++ac.seq;
                this.ent.pick = null;
                if (!ac.bound) {
                    ac.bound = true;
                    var place = function () { if (self.ac.open) self.acPlace(); };
                    window.addEventListener('scroll', place, true); window.addEventListener('resize', place);
                }
                clearTimeout(this._acT);
                if (!q) { ac.hits = []; ac.open = false; ac.done = null; return; }
                if (o.ready && !o.ready.call(this, true)) return;
                this._acT = setTimeout(function () {
                    ac.busy = true;
                    P.getJson(o.url.call(self, q)).then(function (j) {
                        if (my !== ac.seq) return;
                        ac.hits = o.rows.call(self, j).slice(0, 50); ac.hi = 0; ac.done = q; ac.open = true;
                        self.$nextTick(function () { self.acPlace(); });
                    }).catch(function (e) { oms.toast(e.message); }).finally(function () { if (my === ac.seq) ac.busy = false; });
                }, 160);
            },
            acPlace: function () {
                var el = this.$refs.entScan; if (!el) return;
                var box = el.closest('.ab-in') || el, r = box.getBoundingClientRect(), vh = window.innerHeight, vw = window.innerWidth;
                var below = vh - r.bottom - 12, above = r.top - 12, up = below < 280 && above > below;
                var w = Math.min(Math.max(r.width, 760), vw - 24), left = Math.max(12, Math.min(r.left, vw - w - 12));
                this.ac.pos = { left: left + 'px', width: w + 'px', maxHeight: Math.max(160, Math.min(520, up ? above : below)) + 'px',
                    top: up ? 'auto' : (r.bottom + 4) + 'px', bottom: up ? (vh - r.top + 4) + 'px' : 'auto' };
            },
            acFocus: function () { var self = this; if (this.ac.hits.length && (this.ent.scan || '').trim()) { this.ac.open = true; this.$nextTick(function () { self.acPlace(); }); } },
            acMove: function (d) {
                var ac = this.ac, n = ac.hits.length; if (!n) return; ac.hi = (ac.hi + d + n) % n;
                this.$nextTick(function () { var tr = document.querySelector('#wmsAcList tbody tr[aria-selected=true]'); if (tr) tr.scrollIntoView({ block: 'nearest' }); });
            },
            acKey: function (ev) {
                var ac = this.ac, self = this;
                if (ev.key === 'ArrowDown') { ev.preventDefault(); if (!ac.open) this.acFocus(); else this.acMove(1); return; }
                if (ev.key === 'ArrowUp') { ev.preventDefault(); this.acMove(-1); return; }
                if (ev.key === 'Escape') {
                    if (ac.open) { ac.open = false; ev.stopPropagation(); ev.preventDefault(); }
                    else if (ac.prev) { this.acRestore(); ev.stopPropagation(); ev.preventDefault(); }
                    return;
                }
                if (ev.key === 'Enter' && !ev.ctrlKey && !ev.metaKey) {
                    ev.preventDefault();
                    var q = (this.ent.scan || '').trim();
                    if (ac.open && ac.hits.length && ac.done === q) { this.acPick(ac.hi); return; }
                    // scanner speed: Enter came before the list -> resolve on the server (exact barcode / code)
                    ++ac.seq; clearTimeout(this._acT); ac.open = false; ac.busy = false;
                    if (typeof self.scan === 'function') self.scan();
                }
            },
            acPick: function (i) {
                var r = this.ac.hits[i == null ? this.ac.hi : i]; if (!r) return;
                this.ac.open = false; this.ac.prev = null; this.ac.hits = []; this.ac.done = null;
                this[o.pick](r);
            },
            // picked box clicked / focused: back to search with the code typed in (qty / unit kept)
            acEdit: function () {
                if (!this.ent.pick) return;
                var self = this, p = this.ent.pick;
                this.ac.prev = { pick: p, uomId: this.ent.uomId }; this.ent.pick = null; this.ent.scan = o.code(p);
                this.$nextTick(function () { var i = self.$refs.entScan; if (i) { i.focus(); i.select(); } self.acInput(); });
            },
            acRestore: function () {
                var pv = this.ac.prev; if (!pv) return;
                this.ac.prev = null; this.ent.pick = pv.pick; this.ent.uomId = pv.uomId; this.ent.scan = o.code(pv.pick) + ' · ' + o.name(pv.pick);
                var self = this; this.$nextTick(function () { var q = self.$refs.entQty; if (q) q.focus(); });
            },
            acBlur: function () {
                var self = this;
                setTimeout(function () {
                    self.ac.open = false;
                    if (!self.ent.pick && self.ac.prev && (self.ent.scan || '').trim() === o.code(self.ac.prev.pick)) self.acRestore();
                    if (self.ent.pick) self.ac.prev = null;
                }, 150);
            }
        };
    }

    P.listPane = listPane;
    P.historyHtml = historyHtml;
    P.skuAc = skuAc;
    P.defUnit = defUnit;

    var LEVELS = [['Piece', 'ชิ้น'], ['Inner', 'แพ็กย่อย'], ['Carton', 'ลัง'], ['Layer', 'ชั้นพาเลท'], ['Pallet', 'พาเลท'], ['Other', 'อื่นๆ']];
    var levelLabel = function (t) { var x = LEVELS.find(function (l) { return l[0] === t; }); return x ? x[1] : t; };
    var dims = function (l) { return l.lengthCm == null && l.widthCm == null && l.heightCm == null ? '—' : [l.lengthCm, l.widthCm, l.heightCm].map(function (v) { return v == null ? '?' : fmt(v); }).join('×'); };
    var uses = function (l) { return [l.useReceive && 'รับ', l.usePick && 'หยิบ', l.usePack && 'แพ็ก'].filter(Boolean).join(' · ') || '—'; };
    var KEYS_PANE = [['แผง', [['Ctrl+1..5', 'สลับแท็บ / ไปที่กล่อง'], ['F11', 'เต็มจอ ↔ แผงข้าง'], ['Alt+←', 'ฟอร์มเต็ม: ปิดกลับไปหน้ารายการ'], ['Alt+↑ / Alt+↓', 'รายการก่อนหน้า / ถัดไป'], ['Esc', 'ปิด (ถามก่อนถ้ายังไม่บันทึก)']]],
        ['บันทึก', [['Ctrl+S', 'บันทึก'], ['Ctrl+Shift+S', 'บันทึกแล้วเพิ่มต่อ']]],
        ['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'เปิดรายการ'], ['N', 'เพิ่มใหม่']]]];

    // ---------------- SKU · BOM tab (kit products) ----------------
    // Mixed into skuPage. A kit SKU is None (normal) / Virtual (ชุดเสมือน: no own stock, orders and receipts explode
    // into its parts) / Assembled (ชุดประกอบจริง: own stock made by a kitting work order). Parts entry row = the same
    // SKU combo as the order grids (P.skuAc); quantities are kept in the part's base unit.
    var KITS = [['None', 'สินค้าเดี่ยว', 'ไม่ใช่ชุด มีสต็อกของตัวเอง', 'ti-box'],
        ['Virtual', 'ชุดเสมือน (BOM)', 'ไม่มีสต็อกชุด รับเข้า / สั่งออก = แตกเป็นชิ้นส่วนลูก สต็อกอยู่ที่ชิ้นส่วน', 'ti-components'],
        ['Assembled', 'ชุดประกอบจริง (Kitting)', 'ประกอบในคลังด้วยใบงาน ได้สต็อกชุดมีล็อต / LPN ของตัวเอง', 'ti-puzzle']];
    var r6 = function (n) { return Math.round(n * 1e6) / 1e6; };
    var BOM_MIX = {
        KITS: KITS,
        escH: function (x) { return String(x == null ? '' : x).replace(/[&<>"]/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]; }); },
        dmyOf: function (v) { if (!v) return ''; var d = new Date(v); return isNaN(d) ? '' : ('0' + d.getDate()).slice(-2) + '/' + ('0' + (d.getMonth() + 1)).slice(-2) + '/' + d.getFullYear(); },
        kitLabel: function (t) { var k = KITS.find(function (x) { return x[0] === t; }); return k ? k[1] : t; },
        bomFromServer: function (b, units) {
            var self = this;
            self.units = {};
            (units || []).forEach(function (u) { (self.units[u.productId] = self.units[u.productId] || []).push(u); });
            b = b || {};
            return {
                id: b.id || null, versionNo: b.versionNo || 0, effectiveFrom: b.effectiveFrom || null,
                allowPartialKit: !!b.allowPartialKit, inboundMode: b.inboundMode || 'Partial', priceSplit: b.priceSplit || 'ByCost',
                sameLotPerComponent: !!b.sameLotPerComponent, outputLotRule: b.outputLotRule || 'NewLot', expiryRule: b.expiryRule || 'MinComponent',
                onShortage: b.onShortage || 'None', notes: str(b.notes),
                lines: (b.lines || []).map(function (l) {
                    return {
                        id: l.id, key: l.id, productId: l.componentProductId, code: l.code, name: l.name, packKeyCode: l.packKeyCode, baseUomId: l.baseUomId,
                        baseUomCode: l.baseUomCode, trackingMethod: l.trackingMethod, kitType: l.kitType, costPrice: l.costPrice, sellPrice: l.sellPrice,
                        available: l.available || 0, uomId: str(l.entryUomId || l.baseUomId), qty: str(l.entryQty != null ? l.entryQty : l.qtyBase),
                        isGift: !!l.isGift, isPackaging: !!l.isPackaging, scrapPct: l.scrapPct ? str(l.scrapPct) : '', pricePct: l.pricePct == null ? '' : str(l.pricePct),
                        notes: str(l.notes),
                        subs: (l.substitutes || []).map(function (x) { return { productId: x.substituteProductId, code: x.code, name: x.name, baseUomCode: x.baseUomCode, available: x.available || 0, qtyBase: str(x.qtyBase) }; })
                    };
                })
            };
        },
        bomPayload: function () {
            var self = this, b = self.rec.bom, kit = self.rec.kitType;
            return {
                id: b.id, allowPartialKit: b.allowPartialKit, inboundMode: b.inboundMode, priceSplit: b.priceSplit, sameLotPerComponent: b.sameLotPerComponent,
                outputLotRule: b.outputLotRule, expiryRule: b.expiryRule, onShortage: b.onShortage, notes: nul(b.notes),
                lines: b.lines.map(function (l) {
                    return {
                        id: l.id || null, componentProductId: l.productId, qtyBase: self.lineBase(l), entryUomId: nul(l.uomId), entryQty: num(l.qty),
                        isGift: kit === 'Virtual' && l.isGift, isPackaging: l.isPackaging, scrapPct: kit === 'Assembled' ? (num(l.scrapPct) || 0) : 0,
                        pricePct: kit === 'Virtual' && b.priceSplit === 'Manual' && !l.isGift ? num(l.pricePct) : null, notes: nul(l.notes),
                        substitutes: l.subs.map(function (x) { return { substituteProductId: x.productId, qtyBase: num(x.qtyBase) }; })
                    };
                })
            };
        },
        setKit: function (t) {
            var r = this.rec;
            if (r.kitType === t) return;
            if (t === 'Virtual' && r.available > 0) { oms.toast('สินค้านี้มีสต็อกของตัวเองอยู่ ตั้งเป็นชุดเสมือนไม่ได้ ใช้ชุดประกอบจริงแทน'); return; }
            r.kitType = t;
            var self = this; if (t !== 'None') self.$nextTick(function () { var i = self.$refs.entScan; if (i) i.focus(); });
        },
        // ---- units ----
        mergeUnits: function (units) { var self = this; (units || []).forEach(function (u) { var a = self.units[u.productId] = self.units[u.productId] || []; if (!a.some(function (x) { return x.uomId === u.uomId; })) a.push(u); }); Object.keys(self.units).forEach(function (k) { self.units[k].sort(function (a, b) { return a.levelNo - b.levelNo; }); }); },
        unitsOf: function (pid) { return this.units[pid] || []; },
        factor: function (pid, uomId) { var u = this.unitsOf(pid).find(function (x) { return x.uomId === uomId; }); return u ? u.qtyPerBase : 1; },
        unitCode: function (pid, uomId, dflt) { var u = this.unitsOf(pid).find(function (x) { return x.uomId === uomId; }); return u ? u.code : dflt; },
        unitText: function (u) { return u.code + (u.qtyPerBase !== 1 ? ' ×' + fmt(u.qtyPerBase) : ''); },
        lineBase: function (l) { var q = num(l.qty); return q > 0 ? r6(q * this.factor(l.productId, l.uomId)) : null; },
        // ---- entry row ----
        resetEnt: function () { this.ent.scan = ''; this.ent.pick = null; this.ent.qty = ''; this.ent.uomId = ''; this.ent.gift = false; this.ent.scrap = ''; },
        canPickComp: function () { if (!this.rec.ownerId) { oms.toast('เลือกเจ้าของสินค้า (Storer) ที่แท็บข้อมูลสินค้าก่อน'); return false; } return true; },
        compUrl: function (q, take) { var p = { owner: this.rec.ownerId, take: take || 30 }; if (this.rec.id) p.exclude = this.rec.id; if (q) p.q = q; return '/Master/Skus/Components?' + new URLSearchParams(p).toString(); },
        scan: function () {
            var self = this, q = (self.ent.scan || '').trim();
            if (!q || !self.canPickComp()) return;
            P.getJson(self.compUrl(q, 20)).then(function (j) {
                self.mergeUnits(j.units);
                var exact = j.rows.filter(function (r) { return r.matchedBarcode || r.code.toLowerCase() === q.toLowerCase(); });
                if (exact.length === 1) self.pickComp(exact[0]);
                else if (j.rows.length === 1) self.pickComp(j.rows[0]);
                else if (!j.rows.length) oms.toast('ไม่พบสินค้า: ' + q);
                else { self.ac.hits = j.rows; self.ac.hi = 0; self.ac.done = q; self.ac.open = true; self.$nextTick(function () { self.acPlace(); }); }
            }).catch(function (e) { oms.toast(e.message); });
        },
        pickComp: function (row) {
            var self = this;
            if (self.rec.kitType === 'Virtual' && row.kitType === 'Virtual') { oms.toast(row.code + ' เป็นชุดเสมือน ใส่ซ้อนในชุดเสมือนไม่ได้'); return; }
            self.ent.pick = row; self.ent.qty = '1';
            self.ent.uomId = row.baseUomId;   // BOM qty is per 1 kit: base unit first, bigger units stay selectable
            self.ent.scan = row.code + ' · ' + row.name;
            self.$nextTick(function () { var q = self.$refs.entQty; if (q) { q.focus(); q.select(); } });
        },
        entBase: function () { var p = this.ent.pick, q = num(this.ent.qty); return p && q > 0 ? r6(q * this.factor(p.productId, this.ent.uomId)) : null; },
        addComp: function () {
            var self = this, p = self.ent.pick, b = self.rec.bom;
            if (!p) { self.scan(); return; }
            if (!(self.entBase() > 0)) { oms.toast('ใส่จำนวนต่อ 1 ชุด'); self.$refs.entQty && self.$refs.entQty.focus(); return; }
            var same = b.lines.find(function (l) { return l.productId === p.productId; });
            if (same) {
                if (same.uomId === self.ent.uomId) same.qty = String(r6(num(same.qty) + num(self.ent.qty)));
                else { same.qty = String(r6((self.lineBase(same) || 0) + self.entBase())); same.uomId = p.baseUomId; }
                oms.toast('รวมกับชิ้นส่วนเดิม ' + p.code);
            } else b.lines.push({
                id: null, key: 'n' + Date.now() + Math.random(), productId: p.productId, code: p.code, name: p.name, packKeyCode: p.packKeyCode,
                baseUomId: p.baseUomId, baseUomCode: p.baseUomCode, trackingMethod: p.trackingMethod, kitType: p.kitType, costPrice: p.costPrice,
                sellPrice: p.sellPrice, available: p.available || 0, uomId: self.ent.uomId || p.baseUomId, qty: String(num(self.ent.qty)),
                isGift: !!self.ent.gift, isPackaging: false, scrapPct: self.ent.scrap || '', pricePct: '', notes: '', subs: []
            });
            if (self.errs.lines) { var e = Object.assign({}, self.errs); delete e.lines; self.errs = e; }
            self.resetEnt();
            self.$nextTick(function () { self.$refs.entScan && self.$refs.entScan.focus(); });
        },
        delComp: function (i) {
            var self = this, l = self.rec.bom.lines[i];
            oms.ask({ title: 'ลบชิ้นส่วน?', message: 'ลบ ' + l.code + ' ออกจากชุด (มีผลเมื่อกดบันทึก)', ok: 'ลบ', danger: true })
                .then(function (y) { if (y) { self.rec.bom.lines.splice(i, 1); self.lineIdx = -1; } });
        },
        bomKey: function (ev) {
            var i = this.lineIdx, a = this.rec.bom.lines;
            if (i < 0 || i >= a.length || ev.target.closest('tr.ent')) return;
            if ((ev.key === 'Delete' && !/INPUT|SELECT|TEXTAREA/.test(ev.target.tagName)) || ((ev.ctrlKey || ev.metaKey) && ev.key === 'Delete')) { ev.preventDefault(); this.delComp(i); }
        },
        viewComps: function () {
            var q = (this.bq || '').trim().toLowerCase();
            var ls = this.rec.bom.lines.map(function (l, i) { return { l: l, i: i }; });
            return q ? ls.filter(function (x) { return (x.l.code + ' ' + x.l.name).toLowerCase().indexOf(q) >= 0; }) : ls;
        },
        // ---- numbers shown in the grid ----
        perKit: function (l) { var b = this.lineBase(l) || 0; return this.rec.kitType === 'Assembled' ? b * (1 + (num(l.scrapPct) || 0) / 100) : b; },
        kitsFrom: function (l) { var p = this.perKit(l); return p > 0 ? Math.floor(Math.max(0, l.available) / p + 1e-9) : 0; },
        counted: function (l) { return !(this.rec.kitType === 'Virtual' && l.isGift); },
        canMake: function () {
            var self = this, ls = self.rec.bom.lines.filter(function (l) { return self.counted(l); });
            return ls.length ? Math.min.apply(null, ls.map(function (l) { return self.kitsFrom(l); })) : 0;
        },
        shortLine: function (l) { return this.counted(l) && this.rec.bom.lines.length > 1 && this.kitsFrom(l) === this.canMake(); },
        pricePctOf: function (l) {
            var self = this, b = self.rec.bom;
            if (l.isGift) return 0;
            if (b.priceSplit === 'Manual') return num(l.pricePct) || 0;
            var w = function (x) { if (x.isGift) return 0; var q = self.lineBase(x) || 0; return b.priceSplit === 'Equal' ? 1 : b.priceSplit === 'ByPrice' ? (x.sellPrice || 0) * q : (x.costPrice || 0) * q; };
            var tot = b.lines.reduce(function (a, x) { return a + w(x); }, 0);
            var paid = b.lines.filter(function (x) { return tot > 0 ? w(x) > 0 : !x.isGift; });
            if (!paid.length || paid.indexOf(l) < 0) return 0;
            var pct = function (x) { return Math.round((tot > 0 ? w(x) / tot : 1 / paid.length) * 1000) / 10; };
            if (l !== paid[paid.length - 1]) return pct(l);
            // last paid line takes the rounding remainder so the split always adds up to 100%
            return Math.round((100 - paid.slice(0, -1).reduce(function (a, x) { return a + pct(x); }, 0)) * 10) / 10;
        },
        pctSum: function () { var self = this; return Math.round(self.rec.bom.lines.reduce(function (a, l) { return a + self.pricePctOf(l); }, 0) * 100) / 100; },
        kitCost: function () { var self = this; return self.rec.bom.lines.reduce(function (a, l) { return a + (l.costPrice || 0) * (self.perKit(l) || 0); }, 0); },
        perKitTotal: function () { var self = this; return r6(self.rec.bom.lines.reduce(function (a, l) { return a + (self.lineBase(l) || 0); }, 0)); },
        trackText: function (l) { return ({ None: '', Lot: 'ล็อต', LotAndSerial: 'ล็อต + Serial' })[l.trackingMethod] || ''; },
        lineSub: function (l) {
            var bits = [l.packKeyCode];
            if (l.kitType && l.kitType !== 'None') bits.push(this.kitLabel(l.kitType));
            if (l.isGift) bits.push('ของแถม');
            if (l.isPackaging) bits.push('วัสดุ');
            return bits.filter(Boolean).join(' · ');
        },
        sumBom: function () {
            var r = this.rec; if (!r) return '';
            if (r.kitType === 'None') return 'สินค้าเดี่ยว' + (r.whereUsed.length ? ' · ใช้ในชุด ' + r.whereUsed.length + ' รายการ' : '');
            var b = r.bom;
            return [this.kitLabel(r.kitType), b.versionNo ? 'v' + b.versionNo : 'ร่างใหม่', b.lines.length + ' ชิ้นส่วน',
                b.lines.length ? (r.kitType === 'Virtual' ? 'ขายได้ ' : 'ประกอบได้ ') + fmt(this.canMake()) + ' ชุด' : ''].filter(Boolean).join(' · ');
        },
        bomValidate: function (e) {
            var self = this, r = self.rec;
            if (r.kitType === 'None') return;
            if (!r.bom.lines.length) e.lines = 1;
            r.bom.lines.forEach(function (l, i) {
                if (!(self.lineBase(l) > 0)) e['kq' + i] = 1;
                var s = num(l.scrapPct); if (r.kitType === 'Assembled' && s !== null && (isNaN(s) || s < 0 || s > 100)) e['ks' + i] = 1;
                var p = num(l.pricePct); if (r.kitType === 'Virtual' && r.bom.priceSplit === 'Manual' && !l.isGift && (p === null || isNaN(p) || p < 0 || p > 100)) e['kp' + i] = 1;
            });
            if (r.kitType === 'Virtual' && r.bom.priceSplit === 'Manual' && r.bom.lines.length && Math.abs(self.pctSum() - 100) > 0.01) e.bomPct = 1;
        },
        bomBad: function () { var e = this.errs; return Object.keys(e).some(function (k) { return k === 'lines' || k === 'bomPct' || /^k[qsp]\d+$/.test(k); }); },
        saveNewVersion: function () {
            var self = this;
            if (!self.rec || self.rec.kitType === 'None' || !self.rec.bom.id) return;
            oms.ask({ title: 'บันทึกเป็นเวอร์ชันใหม่?', message: 'เวอร์ชัน v' + self.rec.bom.versionNo + ' จะถูกเก็บเป็นประวัติ และใช้ v' + (self.rec.bom.versionNo + 1) + ' กับออเดอร์ / ใบงานที่สร้างหลังจากนี้', ok: 'บันทึกเวอร์ชันใหม่' })
                .then(function (y) { if (!y) return; self.rec.newBomVersion = true; self.save(false); self.$nextTick(function () { if (self.err) self.rec.newBomVersion = false; }); });
        },
        // ---- substitutes (ใช้แทนได้ถ้าไม่พอ) ----
        openSubs: function (i) {
            var l = this.rec.bom.lines[i];
            this.sub = { open: true, i: i, q: '', rows: [], busy: false, list: l.subs.map(function (x) { return Object.assign({}, x); }) };
            var self = this; self.$nextTick(function () { var q = document.getElementById('bomSubQ'); if (q) q.focus(); });
        },
        subFind: function () {
            var self = this, q = (self.sub.q || '').trim();
            clearTimeout(self._subT);
            if (!q) { self.sub.rows = []; return; }
            self._subT = setTimeout(function () {
                self.sub.busy = true;
                P.getJson(self.compUrl(q, 20)).then(function (j) {
                    var l = self.rec.bom.lines[self.sub.i];
                    self.sub.rows = j.rows.filter(function (r) { return r.productId !== l.productId && r.kitType !== 'Virtual'; });
                }).catch(function (e) { oms.toast(e.message); }).finally(function () { self.sub.busy = false; });
            }, 160);
        },
        subAdd: function (r) {
            var l = this.rec.bom.lines[this.sub.i];
            if (this.sub.list.some(function (x) { return x.productId === r.productId; })) return;
            this.sub.list.push({ productId: r.productId, code: r.code, name: r.name, baseUomCode: r.baseUomCode, available: r.available || 0, qtyBase: String(this.lineBase(l) || 1) });
            this.sub.q = ''; this.sub.rows = [];
        },
        subOk: function () {
            var bad = this.sub.list.some(function (x) { return !(num(x.qtyBase) > 0); });
            if (bad) { oms.toast('ใส่จำนวนของสินค้าใช้แทน'); return; }
            this.rec.bom.lines[this.sub.i].subs = this.sub.list;
            this.sub.open = false;
        }
    };

    // ---------------- SKU ----------------
    window.skuPage = function (cfg) {
        var base = listPane({ fullKey: 'wms.sku.full', dataUrl: '/Master/Skus/Data', getUrl: '/Master/Skus/Get/', histUrl: '/Master/Skus/History/', saveUrl: '/Master/Skus/Save', histTab: 5 });
        return Object.assign(base, skuAc({
            url: function (q) { return this.compUrl(q, 30); },
            rows: function (j) { this.mergeUnits(j.units); return j.rows; },
            ready: function () { return this.canPickComp(); },
            pick: 'pickComp', code: function (r) { return r.code; }, name: function (r) { return r.name; },
            cols: [
                { h: 'รหัสสินค้า', f: function (r) { return r.code; }, cls: 'mono' },
                { h: 'ชื่อสินค้า', f: function (r) { return r.name; } },
                { h: 'บาร์โค้ด', f: function (r) { return r.matchedBarcode || r.barcode; }, cls: 'mono dim' },
                { h: 'Pack Key', f: function (r) { return r.packKeyCode; }, cls: 'mono' },
                { h: 'ชนิด', f: function (r) { return r.kitType === 'None' ? '' : this.kitLabel(r.kitType); } },
                { h: 'พร้อมใช้', f: function (r) { return fmt(r.available) + ' ' + r.baseUomCode; }, cls: 'mono', num: true }
            ]
        }), BOM_MIX, {
            cfg: cfg, owner: '', packKey: '', pk: null, units: {}, lineIdx: -1, bq: '',
            ent: { scan: '', pick: null, qty: '', uomId: '', gift: false, scrap: '' },
            sub: { open: false, i: -1, q: '', rows: [], busy: false, list: [] },
            bc: { barcode: '', barcodeType: 'EAN-13', isPrimary: false, note: '' },
            bcTypes: [['EAN-13', 'EAN-13'], ['EAN-8', 'EAN-8'], ['UPC-A', 'UPC-A'], ['ITF-14', 'ITF-14 (ลัง)'], ['Code128', 'Code 128'], ['QR', 'QR'], ['Customer', 'รหัสลูกค้า'], ['Other', 'อื่นๆ']],
            init: function () {
                var self = this, u = new URLSearchParams(location.search);
                self.q = u.get('q') || ''; self.owner = u.get('owner') || ''; self.packKey = u.get('packKey') || '';
                P.keys = KEYS_PANE.concat([['บาร์โค้ด', [['Enter', 'เพิ่มบาร์โค้ดที่สแกน'], ['Delete', 'ลบ (ถามยืนยัน)']]],
                    ['ชุดสินค้า (BOM)', [['สแกน + Enter', 'เพิ่มชิ้นส่วน (บาร์โค้ด / รหัส)'], ['Enter ในช่องจำนวน', 'เพิ่มชิ้นส่วน'], ['Delete', 'ลบชิ้นส่วนที่เลือก (ถามก่อน)']]]]);
                P.ctx = function () {
                    if (!self.open || !self.rec) return null;
                    var o = self.ownerOf(self.rec.ownerId);
                    return self.isNew ? { rec: 'สินค้าใหม่' + (o ? ' · ' + o.code : ''), isNew: true } : { rec: self.rec.code + ' · ' + self.rec.name };
                };
                self.load().then(function () { if (u.get('id')) self.fetchRec(u.get('id')); else if (u.get('new')) self.add(); });
            },
            params: function () { var p = { page: this.page, size: this.size }; if (this.q) p.q = this.q; if (this.owner) p.owner = this.owner; if (this.packKey) p.packKey = this.packKey; if (this.status) p.status = this.status; return p; },
            exportUrl: function () { var p = this.params(); delete p.page; delete p.size; return '/Master/Skus/Export?' + new URLSearchParams(p).toString(); },
            tabs: function () { var t = ['ข้อมูลสินค้า', 'การจัดเก็บ / Lot / Serial', 'Pack Key', 'บาร์โค้ด', 'ชุดสินค้า (BOM)']; if (!this.isNew) t.push('ประวัติ'); return t; },
            ownerOf: function (id) { return this.cfg.owners.find(function (o) { return o.id === id; }); },
            keyOf: function (id) { return this.cfg.packKeys.find(function (k) { return k.id === id; }); },
            statusLabel: function (s) { return ({ Active: 'ใช้งาน', Draft: 'ร่าง', Inactive: 'ระงับ', Discontinued: 'เลิกขาย' })[s] || s; },
            statusChip: function (s) { return ({ Active: 'ok', Draft: 'mute', Inactive: 'warn', Discontinued: 'error' })[s] || 'mute'; },
            trackLabel: function (t) { return ({ None: 'ไม่ติดตาม', Lot: 'Lot', LotAndSerial: 'Lot + Serial' })[t] || t; },
            bcLabel: function (t) { var x = this.bcTypes.find(function (b) { return b[0] === t; }); return x ? x[1] : t; },
            levelLabel: levelLabel, dims: dims, uses: uses,
            fromServer: function (j) {
                return {
                    id: j.id, code: str(j.code), name: str(j.name), nameEn: str(j.nameEn), ownerId: str(j.ownerId), categoryId: str(j.categoryId), brand: str(j.brand),
                    sellPrice: str(j.sellPrice), costPrice: str(j.costPrice), velocityClass: str(j.velocityClass), status: j.status || 'Active',
                    trackingMethod: j.trackingMethod || 'None', useCatchWeight: !!j.useCatchWeight, shelfLifeDays: str(j.shelfLifeDays),
                    lotTemplateId: str(j.lotTemplateId), minRemainingShelfLifeDays: str(j.minRemainingShelfLifeDays), packKeyId: str(j.packKeyId),
                    updatedAt: j.updatedAt, updatedByName: j.updatedByName, hasStock: !!j.hasStock,
                    serialInbound: str(j.serialInbound), serialOutbound: str(j.serialOutbound), serialCheck: str(j.serialCheck), serialPerLevel: str(j.serialPerLevel),
                    serialPattern: str(j.serialPattern), serialMinLen: str(j.serialMinLen), serialMaxLen: str(j.serialMaxLen), serialLegacy: j.serialLegacy || '',
                    serialInherit: j.serialInherit || null,
                    barcodes: (j.barcodes || []).map(function (b) { return { id: b.id, barcode: b.barcode, barcodeType: b.barcodeType, isPrimary: !!b.isPrimary, isActive: b.isActive !== false, note: b.note || '' }; }),
                    kitType: j.kitType || 'None', available: j.available || 0, newBomVersion: false,
                    bom: this.bomFromServer(j.bom, j.bomUnits), bomVersions: j.bomVersions || [], whereUsed: j.whereUsed || []
                };
            },
            payload: function () {
                var r = this.rec;
                return {
                    id: r.id || null, code: r.code.trim(), name: r.name.trim(), nameEn: nul(r.nameEn), ownerId: nul(r.ownerId) || EMPTY, categoryId: nul(r.categoryId) || EMPTY,
                    brand: nul(r.brand), sellPrice: num(r.sellPrice), costPrice: num(r.costPrice), velocityClass: nul(r.velocityClass), status: r.status,
                    trackingMethod: r.trackingMethod, useCatchWeight: r.useCatchWeight, shelfLifeDays: num(r.shelfLifeDays),
                    lotTemplateId: r.trackingMethod === 'None' ? null : nul(r.lotTemplateId), minRemainingShelfLifeDays: num(r.minRemainingShelfLifeDays),
                    packKeyId: nul(r.packKeyId) || EMPTY,
                    serialInbound: nul(r.serialInbound), serialOutbound: nul(r.serialOutbound), serialCheck: nul(r.serialCheck), serialPerLevel: nul(r.serialPerLevel),
                    serialPattern: nul(r.serialPattern), serialMinLen: num(r.serialMinLen), serialMaxLen: num(r.serialMaxLen), serialLegacy: nul(r.serialLegacy),
                    barcodes: r.barcodes.map(function (b) { return { id: b.id || EMPTY, productId: r.id || EMPTY, barcode: b.barcode, barcodeType: b.barcodeType, isPrimary: b.isPrimary, isActive: b.isActive, note: nul(b.note) }; }),
                    kitType: r.kitType, newBomVersion: !!r.newBomVersion, bom: r.kitType === 'None' ? null : this.bomPayload()
                };
            },
            carry: function () { return { ownerId: this.rec.ownerId, categoryId: this.rec.categoryId, packKeyId: this.rec.packKeyId, trackingMethod: this.rec.trackingMethod }; },
            add: function (carry) {
                var self = this;
                var go = function () {
                    var c = carry || {};
                    var shared = self.cfg.packKeys.find(function (k) { return k.code === 'PK-EA'; });
                    self.startNew({
                        id: null, code: '', name: '', nameEn: '', ownerId: c.ownerId || self.owner || (self.cfg.owners.length === 1 ? self.cfg.owners[0].id : ''),
                        categoryId: c.categoryId || (self.cfg.categories.length === 1 ? self.cfg.categories[0].id : ''), brand: '', sellPrice: '', costPrice: '',
                        velocityClass: '', status: 'Active', trackingMethod: c.trackingMethod || 'None', useCatchWeight: false, shelfLifeDays: '', lotTemplateId: '',
                        minRemainingShelfLifeDays: '', packKeyId: c.packKeyId || (shared ? shared.id : ''), hasStock: false, barcodes: [],
                        serialInbound: '', serialOutbound: '', serialCheck: '', serialPerLevel: '', serialPattern: '', serialMinLen: '', serialMaxLen: '', serialLegacy: '', serialInherit: null,
                        kitType: 'None', available: 0, newBomVersion: false, bom: self.bomFromServer(null), bomVersions: [], whereUsed: []
                    });
                };
                if (carry) return go();
                self.guard().then(function (y) { if (y) go(); });
            },
            afterOpen: function () { this.bc = { barcode: '', barcodeType: 'EAN-13', isPrimary: false, note: '' }; this.loadPk(); this.resetEnt(); this.lineIdx = -1; this.bq = ''; if (this.rec && !this.rec.serialInherit) this.loadInherit(); },
            loadPk: function () {
                var self = this, id = self.rec && self.rec.packKeyId;
                if (!id) { self.pk = null; return; }
                P.getJson('/Master/PackKeys/Get/' + id).then(function (d) { if (self.rec && self.rec.packKeyId === id) self.pk = d; }).catch(function () { self.pk = null; });
            },
            keysFor: function () { var r = this.rec; return this.cfg.packKeys.filter(function (k) { return (!k.ownerId || k.ownerId === r.ownerId) && (k.status === 'Active' || k.id === r.packKeyId); }); },
            // Serial: label of what the Storer gives (fetched again when the owner changes).
            inh: function (f) { var i = this.rec && this.rec.serialInherit; return i ? i[f] : null; },
            snL: function (kind, v) {
                var m = { in: { None: 'ไม่เก็บ', Optional: 'ไม่บังคับ', Required: 'บังคับ' }, out: { None: 'ไม่ยิง', Pick: 'ตอนหยิบ', Pack: 'ตอนแพ็ก', PickPack: 'หยิบ + แพ็ก' },
                    chk: { None: 'ไม่ตรวจ', Warn: 'เตือน', Strict: 'เข้ม' }, lvl: { Base: 'ทุกชิ้น', Case: 'ตามหน่วยที่รับ' } }[kind];
                return v == null ? '…' : (m[v] || v);
            },
            loadInherit: function () {
                var self = this, o = self.rec && self.rec.ownerId; if (!o) return;
                P.getJson('/Master/Skus/SerialInherit/' + o).then(function (j) { if (self.rec && self.rec.ownerId === o) self.rec.serialInherit = j; }).catch(function () { });
            },
            applyConfirm: function (k, v) { if (k === 'serialLegacy') this.rec.serialLegacy = v; },
            ownerChanged: function () { this.loadInherit(); var k = this.keyOf(this.rec.packKeyId); if (k && k.ownerId && k.ownerId !== this.rec.ownerId) { this.rec.packKeyId = ''; this.pk = null; } },
            pkBase: function () { if (!this.pk) return ''; var b = this.pk.levels.find(function (l) { return l.levelNo === 1; }); return b ? b.uomCode : ''; },
            subText: function () {
                var r = this.rec; if (!r) return '';
                var o = this.ownerOf(r.ownerId), k = this.keyOf(r.packKeyId);
                var s = [o ? o.code : 'ยังไม่เลือกเจ้าของ', k ? k.code : null].filter(Boolean).join(' · ');
                return this.isNew ? s + ' · ร่างใหม่' : s + (r.updatedAt ? ' · แก้ล่าสุด ' + (r.updatedByName ? r.updatedByName + ' ' : '') + when(r.updatedAt) : '');
            },
            sumInfo: function () { var r = this.rec; if (!r) return ''; var o = this.ownerOf(r.ownerId); return [o && o.code, r.code, r.name, this.statusLabel(r.status)].filter(Boolean).join(' · '); },
            sumLot: function () { var r = this.rec; if (!r) return ''; return [this.trackLabel(r.trackingMethod), r.shelfLifeDays && 'อายุ ' + r.shelfLifeDays + ' วัน', r.minRemainingShelfLifeDays && 'ส่งได้เมื่อเหลือ ≥ ' + r.minRemainingShelfLifeDays + ' วัน', this.sumSn()].filter(Boolean).join(' · '); },
            sumSn: function () {
                var r = this.rec, i = r.serialInbound || this.inh('inbound'), o = r.serialOutbound || this.inh('outbound');
                if ((!i || i === 'None') && (!o || o === 'None')) return '';
                return 'Serial: ' + [i && i !== 'None' && 'รับ' + (i === 'Required' ? 'บังคับ' : ''), o && o !== 'None' && 'ออก ' + this.snL('out', o)].filter(Boolean).join(', ');
            },
            sumPk: function () { var k = this.rec && this.keyOf(this.rec.packKeyId); return k ? k.code + ' · ' + (k.levelSummary || '') : 'ยังไม่เลือก'; },
            sumBc: function () { var b = this.rec ? this.rec.barcodes : []; var p = b.find(function (x) { return x.isPrimary; }); return b.length + ' บาร์โค้ด' + (p ? ' · หลัก ' + p.barcode : ''); },
            validate: function () {
                var r = this.rec, e = {};
                if (!r.ownerId) e.ownerId = 1; if (!r.code.trim()) e.code = 1; if (!r.name.trim()) e.name = 1;
                if (!r.categoryId) e.categoryId = 1; if (!r.packKeyId) e.packKeyId = 1;
                ['sellPrice', 'costPrice', 'shelfLifeDays', 'minRemainingShelfLifeDays'].forEach(function (f) { var n = num(r[f]); if (n !== null && (isNaN(n) || n < 0)) e[f] = 1; });
                ['serialMinLen', 'serialMaxLen'].forEach(function (f) { var n = num(r[f]); if (n !== null && (isNaN(n) || n < 1 || n > 100 || n % 1)) e[f] = 1; });
                if (!e.serialMinLen && !e.serialMaxLen && num(r.serialMinLen) && num(r.serialMaxLen) && num(r.serialMinLen) > num(r.serialMaxLen)) e.serialMaxLen = 1;
                if (r.serialPattern) { try { new RegExp(r.serialPattern); } catch (x) { e.serialPattern = 1; } }
                this.bomValidate(e);
                this.errs = e; return Object.keys(e).length === 0;
            },
            TABF: [['ownerId', 'code', 'name', 'categoryId', 'sellPrice', 'costPrice'], ['shelfLifeDays', 'minRemainingShelfLifeDays', 'serialPattern', 'serialMinLen', 'serialMaxLen'], ['packKeyId'], [], ['lines', 'bomPct'], []],
            firstBadTab: function () { var self = this; return self.TABF.findIndex(function (fs) { return fs.some(function (f) { return self.errs[f]; }); }); },
            tabIcon: function (i) {
                var self = this, r = self.rec; if (!r) return '';
                if (self.TABF[i].some(function (f) { return self.errs[f]; })) return 'ti-alert-circle er';
                if (i === 4 && r.kitType !== 'None' && this.bomBad()) return 'ti-alert-circle er';
                var done = [r.ownerId && r.code && r.name && r.categoryId, true, r.packKeyId, r.barcodes.length > 0, r.kitType !== 'None' && r.bom.lines.length > 0, false][i];
                return done ? 'ti-circle-check ok' : '';
            },
            addBc: function () {
                var self = this, code = (self.bc.barcode || '').trim();
                if (!code) return;
                if (self.rec.barcodes.some(function (b) { return b.barcode.toLowerCase() === code.toLowerCase(); })) { self.err = 'บาร์โค้ด ' + code + ' มีในรายการแล้ว'; return; }
                var first = self.rec.barcodes.length === 0;
                if (self.bc.isPrimary) self.rec.barcodes.forEach(function (b) { b.isPrimary = false; });
                self.rec.barcodes.push({ id: null, barcode: code, barcodeType: self.bc.barcodeType, isPrimary: self.bc.isPrimary || (first && self.bc.barcodeType !== 'Customer'), isActive: true, note: self.bc.note || '' });
                self.err = '';
                self.bc = { barcode: '', barcodeType: self.bc.barcodeType, isPrimary: false, note: '' };
                self.$nextTick(function () { self.$refs.bcIn && self.$refs.bcIn.focus(); });
            },
            setPrimary: function (i) { this.rec.barcodes.forEach(function (b, j) { b.isPrimary = j === i; }); },
            delBc: function (i) {
                var self = this, b = self.rec.barcodes[i];
                oms.ask({ title: 'ลบบาร์โค้ด?', message: 'ลบ ' + b.barcode + ' ออกจากสินค้านี้ (มีผลเมื่อกดบันทึก)', ok: 'ลบ', danger: true })
                    .then(function (y) { if (y) self.rec.barcodes.splice(i, 1); });
            }
        });
    };

    // ---------------- Pack Key ----------------
    window.packKeyPage = function (cfg) {
        var base = listPane({ fullKey: 'wms.pk.full', dataUrl: '/Master/PackKeys/Data', getUrl: '/Master/PackKeys/Get/', histUrl: '/Master/PackKeys/History/', saveUrl: '/Master/PackKeys/Save', histTab: 3 });
        var blankLevel = function () { return { levelType: 'Carton', uomId: '', qtyPerBase: '', label: '', dims: '', weightKg: '', tihi: '', useReceive: true, usePick: true, usePack: true }; };
        return Object.assign(base, {
            cfg: cfg, ownerF: '', skus: [], skusLoading: false, ent: blankLevel(), levelTypes: LEVELS, levelLabel: levelLabel,
            init: function () {
                var self = this, u = new URLSearchParams(location.search);
                self.q = u.get('q') || '';
                P.keys = KEYS_PANE.concat([['ระดับหน่วย', [['Enter', 'เพิ่มระดับจากแถวบนสุด'], ['Delete', 'ลบระดับ (ถามยืนยัน)']]]]);
                P.ctx = function () {
                    if (!self.open || !self.rec) return null;
                    return self.isNew ? { rec: 'Pack Key ใหม่', isNew: true } : { rec: self.rec.code + ' · ' + self.rec.name };
                };
                self.load().then(function () { if (u.get('id')) self.fetchRec(u.get('id')); else if (u.get('new')) self.add(); });
            },
            params: function () {
                var p = { page: this.page, size: this.size };
                if (this.q) p.q = this.q; if (this.status) p.status = this.status;
                if (this.ownerF === 'shared') p.shared = true; else if (this.ownerF) p.owner = this.ownerF;
                return p;
            },
            tabs: function () { var t = ['ข้อมูล', 'ระดับหน่วย', 'SKU ที่ใช้']; if (!this.isNew) t.push('ประวัติ'); return t; },
            uomOf: function (id) { return this.cfg.uoms.find(function (u) { return u.id === id; }); },
            ownerOf: function (id) { return this.cfg.owners.find(function (o) { return o.id === id; }); },
            ownerText: function (r) { return r.ownerId ? (r.ownerCode || (this.ownerOf(r.ownerId) || {}).code || '') : 'ใช้ร่วม'; },
            statusLabel: function (s) { return ({ Active: 'ใช้งาน', Inactive: 'ระงับ' })[s] || s; },
            fromServer: function (d) {
                var h = d.header;
                return {
                    id: h.id, code: str(h.code), name: str(h.name), ownerId: str(h.ownerId), status: h.status || 'Active', notes: str(h.notes),
                    skuCount: h.skuCount || 0, updatedAt: h.updatedAt || h.createdAt,
                    levels: d.levels.map(function (l) {
                        return {
                            id: l.id, levelType: l.levelType, uomId: l.uomId, qtyPerBase: str(l.qtyPerBase), label: str(l.label),
                            dims: l.lengthCm == null && l.widthCm == null && l.heightCm == null ? '' : [l.lengthCm, l.widthCm, l.heightCm].map(function (v) { return v == null ? '' : fmt(v); }).join('×'),
                            weightKg: str(l.weightKg), tihi: l.ti || l.hi ? (l.ti || '') + '×' + (l.hi || '') : '',
                            useReceive: !!l.useReceive, usePick: !!l.usePick, usePack: !!l.usePack
                        };
                    })
                };
            },
            parseDims: function (s) { var p = String(s || '').split(/[x×*]/i).map(function (v) { return num(v.trim()); }); return { l: p[0] == null ? null : p[0], w: p[1] == null ? null : p[1], h: p[2] == null ? null : p[2] }; },
            payload: function () {
                var self = this, r = self.rec;
                return {
                    id: r.id || null, code: r.code.trim(), name: r.name.trim(), ownerId: nul(r.ownerId), status: r.status, notes: nul(r.notes),
                    levels: r.levels.map(function (l, i) {
                        var d = self.parseDims(l.dims), t = String(l.tihi || '').split(/[x×*]/i);
                        return {
                            levelNo: i + 1, levelType: l.levelType, uomId: l.uomId || EMPTY, qtyPerBase: i === 0 ? 1 : num(l.qtyPerBase), label: nul(l.label),
                            lengthCm: d.l, widthCm: d.w, heightCm: d.h, weightKg: num(l.weightKg),
                            ti: num(t[0]) || null, hi: num(t[1]) || null, useReceive: l.useReceive, usePick: l.usePick, usePack: l.usePack, isActive: true
                        };
                    })
                };
            },
            carry: function () { return { ownerId: this.rec.ownerId }; },
            add: function (carry) {
                var self = this;
                var go = function () {
                    var ea = self.cfg.uoms.find(function (u) { return u.code === 'EA'; });
                    self.startNew({
                        id: null, code: 'PK-', name: '', ownerId: (carry && carry.ownerId) || '', status: 'Active', notes: '', skuCount: 0,
                        levels: [{ levelType: 'Piece', uomId: ea ? ea.id : '', qtyPerBase: '1', label: '', dims: '', weightKg: '', tihi: '', useReceive: true, usePick: true, usePack: true }]
                    });
                };
                if (carry) return go();
                self.guard().then(function (y) { if (y) go(); });
            },
            afterOpen: function () { this.ent = blankLevel(); this.skus = []; if (!this.isNew) this.loadSkus(); },
            loadSkus: function () {
                var self = this; self.skusLoading = true;
                P.getJson('/Master/PackKeys/Skus/' + self.rec.id).then(function (j) { self.skus = j.items || []; })
                    .catch(function () { self.skus = []; }).finally(function () { self.skusLoading = false; });
            },
            subText: function () {
                var r = this.rec; if (!r) return '';
                var who = r.ownerId ? 'เฉพาะ ' + ((this.ownerOf(r.ownerId) || {}).code || '') : 'ใช้ร่วมทุก Storer';
                return this.isNew ? who + ' · ร่างใหม่' : who + ' · ' + r.skuCount + ' SKU' + (r.updatedAt ? ' · แก้ล่าสุด ' + when(r.updatedAt) : '');
            },
            baseCode: function () { var b = this.rec && this.rec.levels[0]; var u = b && this.uomOf(b.uomId); return u ? u.code : '?'; },
            sumInfo: function () { var r = this.rec; if (!r) return ''; return [r.code, r.name, r.ownerId ? (this.ownerOf(r.ownerId) || {}).code : 'ใช้ร่วม', this.statusLabel(r.status)].filter(Boolean).join(' · '); },
            sumLevels: function () { var self = this; return self.rec ? self.rec.levels.map(function (l, i) { var u = self.uomOf(l.uomId); return (u ? u.code : '?') + (i ? ' ' + (l.qtyPerBase || '?') : ''); }).join(' / ') : ''; },
            validate: function () {
                var r = this.rec, e = {};
                if (!r.code.trim() || r.code.trim() === 'PK-') e.code = 1; if (!r.name.trim()) e.name = 1;
                var seen = {};
                r.levels.forEach(function (l, i) {
                    if (!l.uomId || seen[l.uomId]) e['u' + i] = 1; seen[l.uomId] = 1;
                    var q = num(l.qtyPerBase); if (i > 0 && (q === null || isNaN(q) || q <= 0)) e['q' + i] = 1;
                    var w = num(l.weightKg); if (w !== null && (isNaN(w) || w < 0)) e['w' + i] = 1;
                });
                this.errs = e; return Object.keys(e).length === 0;
            },
            firstBadTab: function () { var e = this.errs; if (e.code || e.name) return 0; return Object.keys(e).length ? 1 : -1; },
            tabIcon: function (i) {
                var e = this.errs, r = this.rec; if (!r) return '';
                if (i === 0) return e.code || e.name ? 'ti-alert-circle er' : (r.code.trim() && r.name.trim() ? 'ti-circle-check ok' : '');
                if (i === 1) return Object.keys(e).some(function (k) { return /^[uqw]\d/.test(k); }) ? 'ti-alert-circle er' : (r.levels.length > 1 ? 'ti-circle-check ok' : '');
                return '';
            },
            addLevel: function () {
                var self = this, l = self.ent;
                if (!l.uomId) { self.err = 'เลือกหน่วยของระดับใหม่'; return; }
                if (self.rec.levels.some(function (x) { return x.uomId === l.uomId; })) { self.err = 'หน่วยนี้มีใน Pack Key แล้ว'; return; }
                var q = num(l.qtyPerBase); if (q === null || isNaN(q) || q <= 0) { self.err = 'ใส่จำนวนต่อหน่วยฐาน (มากกว่า 0)'; return; }
                self.err = '';
                self.rec.levels.push(Object.assign({}, l));
                // keep base first, then by size
                var base = self.rec.levels[0];
                var rest = self.rec.levels.slice(1).sort(function (a, b) { return num(a.qtyPerBase) - num(b.qtyPerBase); });
                self.rec.levels = [base].concat(rest);
                self.ent = blankLevel();
                self.$nextTick(function () { var f = self.$refs.entType; if (f) f.focus(); });
            },
            delLevel: function (i) {
                var self = this, l = self.rec.levels[i], u = self.uomOf(l.uomId);
                oms.ask({ title: 'ลบระดับหน่วย?', message: 'ลบระดับ ' + (u ? u.code : '') + ' (มีผลเมื่อกดบันทึก) · ถ้ามีเอกสารค้างใช้หน่วยนี้ระบบจะไม่ให้บันทึก', ok: 'ลบ', danger: true })
                    .then(function (y) { if (y) self.rec.levels.splice(i, 1); });
            }
        });
    };
})();
