# OMS UI standards (agreed on the mockups)

Mockups: https://claude.ai/artifact/485uMw9zMmURT3R8L4Sdkq (private to the owner; open it to see every rule below working).

These rules were agreed screen by screen with the product owner on 2026-12-10. They apply to every OMS page.
The numbered list is kept in Thai, as written on the mockup canvas.

1. แถวป้อนใหม่ปักอยู่ใต้หัวตาราง พิมพ์แล้ว Enter เพิ่มแถว โฟกัสอยู่ที่เดิม
2. คอมโบในแถว: ค้นหาได้ แสดงหลายคอลัมน์ ค้นจากเซิร์ฟเวอร์ และกรองตามช่องก่อนหน้า (เจ้าของสินค้า > สินค้า > หน่วย)
3. ช่องที่แก้แล้วมีแถบสีเหลือง จนกว่าจะบันทึก
4. ย้ายแถว: ลากที่จุดจับ หรือ Alt+ลูกศร หรือปุ่มขึ้นลง
5. เลือกหลายแถวแล้วแถบเครื่องมือกลายเป็นแถบคำสั่งกลุ่ม
6. แบ่งหน้า กรอง และเรียง ทำที่เซิร์ฟเวอร์ทั้งหมด แถบแบ่งหน้าเกาะขอบล่างเสมอ
7. คลิกแถว = แผงลอยเลื่อนเข้ามาจากขวาทับเนื้อหา (ไม่ดันกริด) โหลดข้อมูลแบบไม่เปลี่ยนหน้า คลิกแถวอื่น = สลับข้อมูลในแผงเดิม ฟอร์มด่วนและงาน Excel ใช้แผงแบบเดียวกัน
8. ฟอร์มสั้นเปิดเป็นแผงด้านขวา ฟอร์มยาวเปิดเต็มหน้า
9. ที่อยู่: รหัสไปรษณีย์ก่อน แล้วเลือกตำบล ระบบเติมอำเภอและจังหวัด
10. ช่องกรอกและปุ่มมุมเหลี่ยม 2px สูงเท่ากัน ป้ายชื่ออยู่บนช่อง
11. ธีมและตำแหน่งเมนู (แนวตั้ง/แนวนอน) อยู่ในเมนูโปรไฟล์
12. ทุกจุดที่รับไฟล์ (Excel สลิป รูปสินค้า เอกสารแนบ) ลากวางได้ กดเลือกได้ และวางด้วย Ctrl+V ได้ ลากไฟล์มาบนกริดก็ได้ ระบบตรวจก่อนบันทึกเสมอ
13. ทูลบาร์แบบ Outlook: แท็บคำสั่ง + แถบคำสั่งแถวเดียว ปุ่มที่ต้องเลือกแถวจะจางจนกว่าจะเลือก
14. ตัวบอกสถานะโหลด: โหลดครั้งแรก = แถวโครงร่าง, โหลดซ้ำ/กรอง/เปลี่ยนหน้า = แถบวิ่งบนกริด + แถวเดิมจาง + ป้าย "กำลังโหลดข้อมูล", ปุ่มที่กดแล้วรอ = ไอคอนหมุนในปุ่มและกดซ้ำไม่ได้, แผงขวา = โครงร่าง
15. กริดไม่มีข้อมูล = หนึ่งแถวเต็มความกว้าง มีไอคอนกล่องเปล่า ข้อความบอกเหตุ และปุ่มทางออก (ล้างตัวกรอง / สร้างใหม่)
16. แถบเลื่อนแนวนอนของกริดอยู่ชิดล่างเหนือแถบแบ่งหน้าเสมอ แม้มีข้อมูลไม่กี่แถว
17. ตรึงคอลัมน์ซ้าย (จุดจับ ช่องเลือก ลำดับ รหัสหลัก) เมื่อเลื่อนแนวนอน จุดจับลากอยู่หน้าสุดก่อนช่องเลือก
18. กริดคีย์ข้อมูลมีแถบเลื่อนของตัวเอง หัวตาราง แถวเพิ่มใหม่ และแถวรวม ติดอยู่กับที่
19. สร้างรายการ: กดปุ่มสร้างแล้วฟอร์มเลื่อนเข้ามาทางขวาเป็นแผงกว้าง (ราว 85% ของจอ) ทับรายการเดิม ปิดแล้วกลับที่เดิม มีปุ่มเปิดเต็มหน้า
20. ทุกกริดปรับความกว้างคอลัมน์ได้ ลากที่ขีดคั่นขอบขวาของหัวคอลัมน์ ระบบจำความกว้างแยกตามผู้ใช้และหน้า

## Fixed decisions

- Theme: Receivx tokens (Light Paper default, Midnight, Slate). Dark panels follow the theme (`--hero`, `--hero-2`), never a fixed navy.
  Theme and nav position (vertical / horizontal) are switched from the profile menu and remembered per user.
- Corners: 2px. Icons: Phosphor (MIT). Fonts: Roboto, Roboto Mono, IBM Plex Sans Thai.
- One control height everywhere: 36px (buttons, inputs, selects, segmented toggles, tabs, pager).
- Toolbar: option A (Outlook web style). Title row, then one command bar. Primary action solid, far left.
  Big list pages get command tabs (Home / Excel / View); small pages use the single bar without tabs.
  Commands that need a selection stay in place and are dimmed until rows are selected.
- Panels: every side panel is a floating slide-over from the right, opening directly under the top bar.
  Row detail and quick forms: ~540px, no backdrop, click another row to swap the content (Ajax + skeleton).
  Create / edit forms: wide panel (~85% of the content area) with a backdrop and an "open full page" link.
- Layout: top bar fixed at 60px, side nav anchored with its own hidden scrollbar, page head and command bar sticky,
  pager sticky at the bottom, horizontal grid scrollbar always directly above the pager.
- Grids: server paging / filtering / sorting, frozen leading columns, resizable columns (remembered per user and page),
  drag handle first, entry grids scroll inside their own box with header, new-row and totals rows pinned.
- Loading: skeleton rows on first load; progress bar + dimmed rows + "loading" pill on reload; spinner inside a busy button.
- Empty: one full-width row with the small empty-box icon, a reason, and a way out. Same block inside search dropdowns.
- Files: every file input accepts drag and drop, click-to-pick and Ctrl+V. Excel import and Excel update validate the whole
  file first, list problems per row and column, offer the error rows as a download, and write nothing until confirmed.
- Addresses: postal code first, then sub-district (filtered), district and province filled in automatically.
- Dashboard: user-customisable widgets; two views (orders, shipping); order-flow Sankey, heatmap, Thailand choropleth
  (map data: @svg-maps/thailand, CC BY 4.0, attribution required).

## Not consistent with the current repo yet

`docs/UI_DESIGN_REFERENCE.md` (Tabler, purple system) is marked LOCKED v1.0. The OMS mockups use a different theme
at the product owner's request. Decide before building views whether the OMS theme replaces the WMS one, or lives
beside it under its own layout. Nothing in this branch changes the existing WMS UI.
