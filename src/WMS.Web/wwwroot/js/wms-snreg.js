// Legacy-stock serial registration (InventorySerialRegisterController). One row = one stock slot
// (Storer + SKU + location + lot); the scan panel (_SerialPanel / wms-serial.js) saves every scan at once.
(function () {
    var P = window.wmsPage = window.wmsPage || {};
    window.snRegPage = function (cfg) {
        var base = P.listPane({ fullKey: 'wms.snreg.full', dataUrl: '/Inventory/SerialRegister/Data', getUrl: '', histUrl: '', saveUrl: '', histTab: -1 });
        return Object.assign(base, {
            cfg: cfg, stage: 'missing', counts: {}, units: { need: 0, have: 0 }, panelOpen: false,
            init: function () {
                var self = this;
                P.keys = [['รายการ', [['/', 'ไปช่องค้นหา'], ['↑ / ↓', 'เลื่อนแถว'], ['Enter', 'ยิง Serial ช่องที่เลือก']]],
                    ['แผง Serial', [['Enter', 'บันทึก Serial ที่ยิง'], ['F4', 'สลับยิงทีละตัว / วางหลายตัว'], ['Esc', 'ปิดแผง']]]];
                self.load();
            },
            // own load: one request gives the rows, the card counts and the unit totals
            load: function (keepId) {
                var self = this;
                self.loading = true;
                var p = P.getJson('/Inventory/SerialRegister/Data?' + new URLSearchParams(self.params()).toString());
                P.slow(p, function (v) { self.slowList = v; });
                return p.then(function (j) {
                    self.rows = j.items || []; self.total = j.total || 0; self.units = j.units || self.units;
                    var c = {}; (j.counts || []).forEach(function (x) { c[x.status] = x.count; }); self.counts = c;
                    var i = keepId ? self.rows.findIndex(function (r) { return r.id === keepId; }) : -1;
                    self.selIdx = i >= 0 ? i : Math.min(self.selIdx, self.rows.length - 1);
                    if (self.selIdx < 0 && self.rows.length) self.selIdx = 0;
                }).catch(function (e) { oms.toast(e.message); }).finally(function () { self.loading = false; });
            },
            params: function () { var p = { tab: this.stage }; if (this.q) p.q = this.q; return p; },
            setTab: function (k) { this.stage = k; this.search(); },
            clearFilters: function () { this.q = ''; this.stage = 'all'; this.search(); },
            fmt: function (n) { return Number(n).toLocaleString('en-US', { maximumFractionDigits: 2 }); },
            key: function (e) {
                if (this.panelOpen || e.target.closest('input,textarea,select') && e.key !== 'ArrowDown') return;
                if (e.key === '/') { e.preventDefault(); this.$refs.q.focus(); return; }
                if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
                    e.preventDefault(); if (e.target === this.$refs.q) this.$refs.q.blur();
                    var n = this.rows.length; if (!n) return;
                    this.selIdx = Math.max(0, Math.min(n - 1, this.selIdx + (e.key === 'ArrowDown' ? 1 : -1)));
                    var tr = this.$root.querySelector('tr[data-id="' + this.rows[this.selIdx].id + '"]'); if (tr) tr.scrollIntoView({ block: 'nearest' });
                }
                if (e.key === 'Enter' && this.selIdx >= 0 && this.rows[this.selIdx]) { e.preventDefault(); this.openSn(this.rows[this.selIdx]); }
            },
            openSn: function (r) {
                var self = this, url = '/Inventory/SerialRegister/Serials/' + r.id;
                self.panelOpen = true;
                window.dispatchEvent(new CustomEvent('sn-open', { detail: {
                    key: 'reg:' + r.id, title: 'Serial ของเดิม · ' + r.code, sub: r.owner + ' · ช่อง ' + r.loc + (r.lot ? ' · ล็อต ' + r.lot : '') + ' · ' + r.name,
                    need: r.need, count: r.have, canEdit: true, allowPaste: true,
                    hint: 'Serial ที่มีในระบบแล้วหรืออยู่ในใบรับจะไม่ผ่าน · ลบได้เฉพาะตัวที่ลงทะเบียนที่นี่และยังไม่ถูกใช้งาน',
                    url: url, listUrl: url, removeUrl: url + '/Remove',
                    onCount: function (c) { r.have = c; },
                    onClose: function () {
                        self.panelOpen = false; self.load(r.id);
                        var b = self.$root.querySelector('tr[data-id="' + r.id + '"] .snb'); if (b) b.focus();
                    }
                } }));
            },
        });
    };
})();
