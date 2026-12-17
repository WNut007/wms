// Equipment types shared by the Equipment master, the floor designer and the 3D Control Room. Every type has a footprint
// (w x d metres, for the floor plan) + height + a 3D model, so ANY equipment created in master can be placed on the plan and shows
// in 3D. kind: fixed = placed once (stations, printers...), mobile = live position from its tracking card, sensor / camera = mounted.
// [code, Thai name, icon, w, d, h, kind]
(function () {
    var T = [
        ['PackStation', 'โต๊ะแพ็ค (Packing station)', 'ti-package', 1.8, 0.9, 0.9, 'fixed'],
        ['Workstation', 'โต๊ะทำงาน / QC', 'ti-device-desktop', 1.6, 0.8, 0.75, 'fixed'],
        ['Conveyor', 'สายพานลำเลียง', 'ti-arrows-right', 6, 0.8, 0.8, 'fixed'],
        ['Wrapper', 'เครื่องพันฟิล์มพาเลท', 'ti-rotate-clockwise', 2.4, 2.4, 2.4, 'fixed'],
        ['Printer', 'เครื่องพิมพ์ฉลาก', 'ti-printer', 0.6, 0.5, 1.1, 'fixed'],
        ['Scale', 'ตาชั่ง', 'ti-scale', 1.2, 1.2, 0.1, 'fixed'],
        ['Scanner', 'เครื่องสแกน', 'ti-scan', 0.4, 0.4, 1.2, 'fixed'],
        ['Forklift', 'โฟล์คลิฟท์', 'ti-forklift', 1.2, 2.6, 2.2, 'mobile'],
        ['ReachTruck', 'รถรีชทรัค', 'ti-forklift', 1.3, 2.4, 3, 'mobile'],
        ['PalletJack', 'แฮนด์ลิฟท์ / Pallet jack', 'ti-shopping-cart', 0.7, 1.6, 1.2, 'mobile'],
        ['AMR', 'หุ่นยนต์ขนของ (AMR)', 'ti-robot', 0.9, 1.2, 0.5, 'mobile'],
        ['Tag', 'การ์ด / แท็กติดตาม (คน)', 'ti-id-badge-2', 0.6, 0.6, 1.75, 'mobile'],
        ['Camera', 'กล้อง IP', 'ti-device-cctv', 0.5, 0.5, 6, 'camera'],
        ['TempSensor', 'เซนเซอร์อุณหภูมิ', 'ti-temperature', 0.4, 0.4, 2, 'sensor'],
        ['HumiditySensor', 'เซนเซอร์ความชื้น', 'ti-droplet', 0.4, 0.4, 2, 'sensor'],
        ['Other', 'อื่น ๆ', 'ti-box', 1, 1, 1.2, 'fixed'],
    ];
    var by = {}; T.forEach(function (t) { by[t[0]] = { code: t[0], name: t[1], icon: t[2], w: t[3], d: t[4], h: t[5], kind: t[6] }; });
    window.WMS_EQ = { list: T, of: function (c) { return by[c] || by.Other; } };
})();
