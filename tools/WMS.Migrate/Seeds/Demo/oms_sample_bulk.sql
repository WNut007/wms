-- Bulk OMS sample data: about 50 rows for every OMS screen, for owner SAMPLE.
-- Run by: dotnet run --project tools\WMS.Migrate -- seed-oms-sample --bulk [--tenant=CODE]
-- Needs the basic sample first (seed-oms-sample creates Owner SAMPLE, products, stock, a Shopee shop).
-- Idempotent: does nothing when the bulk marker shop SMP-LAZADA already exists.
-- Everything is fake: names, phones, tracking numbers. Codes use the SMP / SB prefix.
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @owner UNIQUEIDENTIFIER = (SELECT Id FROM master.Owners WHERE Code = 'SAMPLE');
IF @owner IS NULL BEGIN SELECT 'no-sample' AS Result, CAST(NULL AS VARCHAR(20)) AS WarehouseCode; RETURN; END
IF EXISTS (SELECT 1 FROM oms.Shops WHERE ShopCode = 'SMP-LAZADA')
BEGIN SELECT 'exists' AS Result, CAST(NULL AS VARCHAR(20)) AS WarehouseCode; RETURN; END

DECLARE @wh UNIQUEIDENTIFIER = (SELECT TOP 1 WarehouseId FROM oms.OwnerWarehouseSettings WHERE OwnerId = @owner ORDER BY RoutingPriority);
DECLARE @ea UNIQUEIDENTIFIER = (SELECT Id FROM master.UnitsOfMeasure WHERE Code = 'EA');
DECLARE @now DATETIME2 = SYSUTCDATETIME();

BEGIN TRAN;

-- ---------- numbers 1..100 ----------
CREATE TABLE #n (n INT PRIMARY KEY);
INSERT #n SELECT TOP 100 ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects;

-- ---------- fake people ----------
DECLARE @first TABLE (i INT IDENTITY(0,1), v NVARCHAR(40));
INSERT @first (v) VALUES (N'สมชาย'),(N'สมหญิง'),(N'วิชัย'),(N'มาลี'),(N'ประเสริฐ'),(N'นภา'),(N'อนันต์'),(N'กานต์'),(N'ปรีชา'),(N'สุดา'),
                         (N'ธนพล'),(N'พิมพ์ชนก'),(N'ณัฐวุฒิ'),(N'ศิริพร'),(N'กิตติ'),(N'อรุณี'),(N'เอกชัย'),(N'วรรณา'),(N'ชยพล'),(N'จันทร์เพ็ญ');
DECLARE @last TABLE (i INT IDENTITY(0,1), v NVARCHAR(40));
INSERT @last (v) VALUES (N'ใจดี'),(N'แสงทอง'),(N'ศรีสุข'),(N'มั่นคง'),(N'ทองดี'),(N'ใหม่ใจ'),(N'ผิดที่'),(N'รุ่งเรือง'),(N'บุญมา'),(N'สายสุวรรณ'),
                        (N'พงษ์ไพร'),(N'วงศ์ใหญ่'),(N'เพชรงาม'),(N'แก้วกาญจนา'),(N'ชัยมงคล');

-- real sub-districts (with postal codes) for addresses
SELECT TOP 100 ROW_NUMBER() OVER (ORDER BY CHECKSUM(s.Code)) AS k, s.Id AS SubId, d.Id AS DistId, p.Id AS ProvId,
       s.NameTh AS Sub, d.NameTh AS Dist, p.NameTh AS Prov, pc.PostalCode
INTO #geo
FROM master.GeoSubDistricts s
JOIN master.GeoDistricts d ON d.Id = s.DistrictId
JOIN master.GeoProvinces p ON p.Id = d.ProvinceId
CROSS APPLY (SELECT TOP 1 PostalCode FROM master.GeoPostalCodes g WHERE g.SubDistrictId = s.Id ORDER BY PostalCode) pc;

-- products of SAMPLE (12)
SELECT ROW_NUMBER() OVER (ORDER BY p.Code) - 1 AS k, p.Id, p.Code, p.Name, ob.OwnerSku, p.SellPrice AS Price
INTO #prod
FROM master.Products p
OUTER APPLY (SELECT TOP (1) b.Barcode AS OwnerSku FROM master.ProductBarcodes b
             WHERE b.ProductId = p.Id AND b.BarcodeType = 'Customer' ORDER BY b.CreatedAt) ob
WHERE p.OwnerId = @owner;
DECLARE @pc INT = (SELECT COUNT(*) FROM #prod);

-- ---------- shops: 4 more channels ----------
DECLARE @shops TABLE (k INT, Id UNIQUEIDENTIFIER DEFAULT NEWID(), Code VARCHAR(30), Name NVARCHAR(100), Ch VARCHAR(20), Status VARCHAR(20));
INSERT @shops (k, Code, Name, Ch, Status) VALUES
 (1, 'SMP-LAZADA',  N'ร้านตัวอย่าง บน Lazada',     'LAZADA',   'Active'),
 (2, 'SMP-TIKTOK',  N'ร้านตัวอย่าง บน TikTok Shop', 'TIKTOK',   'ReauthRequired'),
 (3, 'SMP-WEB',     N'เว็บไซต์ร้านตัวอย่าง',         'WEBSTORE', 'Active'),
 (4, 'SMP-LINE',    N'LINE / Facebook (คีย์เอง)',   'MANUAL',   'Active');
INSERT oms.Shops (Id, OwnerId, ChannelId, ShopCode, ShopName, ExternalShopId, Status, OrderSyncEnabled, StockSyncEnabled, LastOrderSyncAt, LastOrderReceivedAt)
SELECT s.Id, @owner, c.Id, s.Code, s.Name, CASE WHEN s.Ch IN ('LAZADA','TIKTOK') THEN CONCAT('SB', 7000 + s.k) END, s.Status,
       CASE WHEN s.Status = 'Active' THEN 1 ELSE 0 END, CASE WHEN s.Ch IN ('LAZADA','WEBSTORE') THEN 1 ELSE 0 END,
       DATEADD(MINUTE, -7 * s.k, @now), DATEADD(HOUR, -s.k, @now)
FROM @shops s JOIN master.Channels c ON c.Code = s.Ch;
INSERT oms.ShopWarehouses (ShopId, WarehouseId, Priority, IsActive) SELECT Id, @wh, 1, 1 FROM @shops;
INSERT @shops (k, Id, Code, Name, Ch, Status)
SELECT 0, s.Id, s.ShopCode, s.ShopName, 'SHOPEE', s.Status FROM oms.Shops s WHERE s.ShopCode = 'SMP-SHOPEE';

-- ---------- channel items (listings) + SKU mappings: 50 ----------
SELECT n.n AS k, NEWID() AS Id, sh.Id AS ShopId, sh.Ch,
       p.Id AS ProductId, p.Code AS PCode, p.Name AS PName, p.Price,
       CONCAT('SB', 810000 + n.n) AS Ext, CASE WHEN n.n % 3 = 0 THEN CONCAT('V', n.n) ELSE '' END AS Var,
       CONCAT(sh.Ch, '-', p.OwnerSku, CASE WHEN n.n % 3 = 0 THEN '-X2' ELSE '' END) AS SellerSku,
       CASE WHEN n.n % 3 = 0 THEN 2 ELSE 1 END AS PerUnit,
       CASE WHEN n.n % 11 = 0 THEN 'Unmapped' WHEN n.n % 13 = 0 THEN 'Ignored' WHEN n.n % 17 = 0 THEN 'Suggested' ELSE 'Mapped' END AS MapStatus
INTO #ci
FROM #n n
JOIN @shops sh ON sh.k = n.n % 5
JOIN #prod p ON p.k = (n.n * 7) % @pc
WHERE n.n <= 50;

INSERT oms.ChannelItems (Id, ShopId, ExternalItemId, ExternalVariationId, SellerSku, ItemName, VariationName, ListingStatus, LivePrice, MappingStatus, LastSeenAt)
SELECT Id, ShopId, Ext, Var, SellerSku, PName, CASE WHEN PerUnit = 2 THEN N'แพ็คคู่' END,
       CASE WHEN k % 19 = 0 THEN 'Inactive' ELSE 'Live' END, Price * PerUnit, MapStatus, DATEADD(HOUR, -k, @now)
FROM #ci;
INSERT oms.SkuMappings (ChannelItemId, OwnerId, MappingType, ProductId, UomId, QuantityPerUnit, Status, MatchMethod, MappedBySide)
SELECT Id, @owner, 'Single', ProductId, @ea, PerUnit, 'Active', CASE WHEN k % 4 = 0 THEN 'AutoSku' WHEN k % 4 = 1 THEN 'Import' ELSE 'Manual' END,
       CASE WHEN k % 6 = 0 THEN 'Owner' ELSE 'Operator' END
FROM #ci WHERE MapStatus = 'Mapped';

-- stock sync state for the platform-stock screen + push log
INSERT oms.ChannelStockLevels (ChannelItemId, ComputedQty, LastComputedAt, LastPushedQty, LastPushedAt, LastPushStatus, PlatformReportedQty,
                               PlatformCheckedAt, SyncEnabled, NeedsPush, LastAttemptAt, LastError)
SELECT c.Id, q.Qty, DATEADD(MINUTE, -c.k, @now),
       CASE WHEN c.k % 7 = 0 THEN NULL ELSE q.Qty - CASE WHEN c.k % 5 = 0 THEN 3 ELSE 0 END END,
       CASE WHEN c.k % 7 = 0 THEN NULL ELSE DATEADD(MINUTE, -10 * c.k, @now) END,
       CASE WHEN c.k % 7 = 0 THEN 'Never' WHEN c.k % 9 = 0 THEN 'Failed' WHEN c.Ch NOT IN ('LAZADA','WEBSTORE') THEN 'Disabled' ELSE 'Ok' END,
       q.Qty, DATEADD(MINUTE, -15 * c.k, @now), CASE WHEN c.Ch IN ('LAZADA','WEBSTORE') THEN 1 ELSE 0 END,
       CASE WHEN c.k % 5 = 0 THEN 1 ELSE 0 END, DATEADD(MINUTE, -10 * c.k, @now),
       CASE WHEN c.k % 9 = 0 THEN N'แพลตฟอร์มตอบกลับช้า (timeout) ระบบจะลองใหม่' END
FROM #ci c
CROSS APPLY (SELECT FLOOR(ISNULL(SUM(s.QuantityOnHand - s.QuantityAllocated), 0) / c.PerUnit) AS Qty
             FROM inventory.Stock s WHERE s.ProductId = c.ProductId AND s.OwnerId = @owner) q
WHERE c.MapStatus = 'Mapped';
INSERT oms.StockSyncLog (ShopId, ChannelItemId, QtySent, TriggerType, Result, ErrorCode, ErrorMessage, CreatedAt)
SELECT c.ShopId, c.Id, 10 + (c.k * 13) % 90, CASE c.k % 4 WHEN 0 THEN 'FullSync' WHEN 1 THEN 'Manual' ELSE 'Event' END,
       CASE WHEN c.k % 9 = 0 THEN 'Failed' ELSE 'Ok' END, CASE WHEN c.k % 9 = 0 THEN 'TIMEOUT' END,
       CASE WHEN c.k % 9 = 0 THEN N'แพลตฟอร์มตอบกลับช้า (timeout)' END, DATEADD(MINUTE, -10 * c.k, @now)
FROM #ci c WHERE c.MapStatus = 'Mapped';

-- ---------- orders: 75 across statuses ----------
-- n 1-10 Received · 11-16 OnHold · 17-20 Routed · 21-26 InFulfillment · 27-44 Shipped · 45-66 Delivered · 67-69 Cancelled · 70-72 ReturnRequested · 73-75 Returned
SELECT n.n AS k, NEWID() AS Id, sh.Id AS ShopId, sh.Ch,
       CASE WHEN n.n <= 10 THEN 'Received' WHEN n.n <= 16 THEN 'OnHold' WHEN n.n <= 20 THEN 'Routed' WHEN n.n <= 26 THEN 'InFulfillment'
            WHEN n.n <= 44 THEN 'Shipped' WHEN n.n <= 66 THEN 'Delivered' WHEN n.n <= 69 THEN 'Cancelled'
            WHEN n.n <= 72 THEN 'ReturnRequested' ELSE 'Returned' END AS Status,
       CASE WHEN n.n % 5 IN (0, 1, 2) THEN 'COD' WHEN n.n % 5 = 3 THEN 'Prepaid' ELSE 'Transfer' END AS Pay,
       DATEADD(MINUTE, -(n.n * 197 + 30), @now) AS OrderedAt,
       CONCAT(f.v, ' ', l.v) AS Rcpt, CONCAT('08', RIGHT(CONCAT('0000000', (n.n * 7919) % 100000000), 8)) AS Phone,
       g.SubId, g.DistId, g.ProvId, g.Sub, g.Dist, g.Prov, g.PostalCode,
       CONCAT(n.n * 3 % 200 + 1, N'/', n.n % 9 + 1, N' หมู่ ', n.n % 12 + 1, N' ซ.', N'สุขใจ ', n.n % 30 + 1) AS Addr,
       1 + n.n % 3 AS LineCnt, CAST(0 AS DECIMAL(18,2)) AS Total, CAST(0 AS DECIMAL(18,2)) AS Ship
INTO #o
FROM #n n
JOIN @shops sh ON sh.k = n.n % 5
JOIN @first f ON f.i = n.n % 20
JOIN @last l ON l.i = (n.n * 3) % 15
JOIN #geo g ON g.k = n.n
WHERE n.n <= 75;

SELECT o.k AS ok, o.Id AS OrderId, x.ln, NEWID() AS Id, p.Id AS ProductId, p.Code, p.Name, p.OwnerSku, p.Price, 1 + (o.k + x.ln) % 3 AS Qty
INTO #ol
FROM #o o
CROSS APPLY (SELECT n AS ln FROM #n WHERE n <= o.LineCnt) x
JOIN #prod p ON p.k = (o.k * 5 + x.ln * 3) % @pc;
-- SMP-012 has no stock: keep it off orders that already went to the warehouse
UPDATE ol SET ProductId = p.Id, Code = p.Code, Name = p.Name, OwnerSku = p.OwnerSku, Price = p.Price
FROM #ol ol JOIN #o o ON o.k = ol.ok JOIN #prod p ON p.Code = 'SMP-002'
WHERE ol.Code IN ('SMP-012', 'SMP-010') AND o.Status NOT IN ('Received', 'OnHold');
-- one line per order and product
DELETE ol FROM #ol ol WHERE EXISTS (SELECT 1 FROM #ol b WHERE b.OrderId = ol.OrderId AND b.ProductId = ol.ProductId AND b.ln < ol.ln);

UPDATE o SET Total = t.Sub + 40, Ship = 40
FROM #o o CROSS APPLY (SELECT SUM(Qty * Price) Sub FROM #ol WHERE OrderId = o.Id) t;

INSERT oms.ChannelOrders (Id, OwnerId, ShopId, ChannelId, ExternalOrderId, ExternalOrderNumber, IntakeSource, Status, OrderedAt, PaidAt, ShipByDeadline,
       PaymentMethod, PaymentStatus, VerificationStatus, VerificationCheckedAt, CodAmount, Currency, ItemsSubtotal, ShippingFeeBuyer, TotalAmount,
       DeliveryMethod, RecipientName, RecipientPhone, AddressLine, PostalCode, SubDistrictId, DistrictId, ProvinceId,
       SubDistrict, District, Province, AddressQuality, Country, BuyerNote, CancelReason, CancelRequestedAt, CancelledBy, FulfilledBy)
SELECT o.Id, @owner, o.ShopId, c.Id, CONCAT('SB-', 2000 + o.k), CONCAT('SB-', 2000 + o.k),
       CASE WHEN o.Ch IN ('SHOPEE','LAZADA','TIKTOK') THEN 'Platform' WHEN o.Ch = 'WEBSTORE' THEN 'Api' WHEN o.k % 2 = 0 THEN 'Manual' ELSE 'Import' END,
       o.Status, o.OrderedAt, CASE WHEN o.Pay <> 'COD' THEN DATEADD(MINUTE, 12, o.OrderedAt) END, DATEADD(DAY, 2, o.OrderedAt),
       o.Pay,
       CASE WHEN o.Pay <> 'Transfer' THEN 'NotRequired' WHEN o.Status = 'OnHold' THEN 'AwaitingSlip' WHEN o.Status = 'Received' THEN 'Verifying' ELSE 'Verified' END,
       CASE WHEN o.Status = 'OnHold' AND o.k % 2 = 0 THEN 'Flagged' WHEN o.Status = 'OnHold' THEN 'Failed' ELSE 'Passed' END, DATEADD(MINUTE, 1, o.OrderedAt),
       CASE WHEN o.Pay = 'COD' THEN o.Total ELSE 0 END, 'THB', o.Total - o.Ship, o.Ship, o.Total,
       CASE WHEN o.k % 17 = 0 THEN 'SelfPickup' ELSE 'Carrier' END,
       o.Rcpt, o.Phone, o.Addr, o.PostalCode, o.SubId, o.DistId, o.ProvId, o.Sub, o.Dist, o.Prov, 'Structured', 'TH',
       CASE WHEN o.k % 8 = 0 THEN N'ฝากไว้ป้อมยามได้' WHEN o.k % 9 = 0 THEN N'โทรก่อนส่ง' END,
       CASE WHEN o.Status = 'Cancelled' THEN N'ลูกค้าขอยกเลิก สั่งซ้ำ' END,
       CASE WHEN o.Status = 'Cancelled' THEN DATEADD(HOUR, 1, o.OrderedAt) END,
       CASE WHEN o.Status = 'Cancelled' THEN 'Buyer' END, 'Seller'
FROM #o o JOIN @shops sh ON sh.Id = o.ShopId JOIN master.Channels c ON c.Code = sh.Ch;

INSERT oms.ChannelOrderLines (Id, ChannelOrderId, LineNumber, SellerSku, ItemName, Quantity, UnitPrice, LineDiscount, LineTotal, Status, IsGift, CancelledQty, ReturnedQty)
SELECT ol.Id, ol.OrderId, ROW_NUMBER() OVER (PARTITION BY ol.OrderId ORDER BY ol.ln), ol.OwnerSku, ol.Name, ol.Qty, ol.Price, 0, ol.Qty * ol.Price,
       CASE WHEN o.Status = 'Cancelled' THEN 'Cancelled' ELSE 'Active' END, 0,
       CASE WHEN o.Status = 'Cancelled' THEN ol.Qty ELSE 0 END, CASE WHEN o.Status = 'Returned' THEN ol.Qty ELSE 0 END
FROM #ol ol JOIN #o o ON o.Id = ol.OrderId;

INSERT oms.ChannelOrderStatusHistory (ChannelOrderId, FromStatus, ToStatus, Source, Note, ChangedAt)
SELECT Id, NULL, 'Received', 'System', N'รับออเดอร์', OrderedAt FROM #o;
INSERT oms.ChannelOrderStatusHistory (ChannelOrderId, FromStatus, ToStatus, Source, Note, ChangedAt)
SELECT Id, 'Received', Status, CASE WHEN Status IN ('Cancelled','OnHold') THEN 'User' ELSE 'System' END, NULL, DATEADD(HOUR, 2, OrderedAt)
FROM #o WHERE Status <> 'Received';

-- review queue: holds + rule results for the OnHold orders
INSERT oms.ChannelOrderHolds (ChannelOrderId, ReasonCode, Detail, Status)
SELECT Id, CASE k % 6 WHEN 0 THEN 'InsufficientStock' WHEN 1 THEN 'InvalidAddress' WHEN 2 THEN 'PaymentUnverified'
                      WHEN 3 THEN 'CodLimitExceeded' WHEN 4 THEN 'DuplicateSuspect' ELSE 'ManualHold' END,
       CASE k % 6 WHEN 0 THEN N'สต็อกไม่พอ ขาด 2 ชิ้น' WHEN 1 THEN N'ที่อยู่ไม่ครบ ไม่มีเลขที่บ้าน' WHEN 2 THEN N'ยังไม่ได้รับสลิป'
                  WHEN 3 THEN N'ยอด COD เกินเพดานของขนส่ง' WHEN 4 THEN N'ชื่อและที่อยู่ซ้ำกับออเดอร์เมื่อวาน' ELSE N'ลูกค้าขอเลื่อนวันส่ง' END,
       'Open'
FROM #o WHERE Status = 'OnHold';
INSERT oms.OrderVerifications (ChannelOrderId, VerificationRuleId, Result, Detail, CheckedAt)
SELECT o.Id, r.Id, CASE WHEN o.k % 2 = 0 THEN 'Flag' ELSE 'Fail' END, N'ตรวจไม่ผ่านตามกฎนี้ (ข้อมูลตัวอย่าง)', DATEADD(MINUTE, 1, o.OrderedAt)
FROM #o o CROSS APPLY (SELECT TOP 1 Id FROM oms.VerificationRules ORDER BY CHECKSUM(Id, o.k)) r
WHERE o.Status = 'OnHold';

-- ---------- fulfillment orders for everything that went to the warehouse ----------
SELECT o.k, o.Id AS OrderId, NEWID() AS FoId, o.Status, o.OrderedAt, o.Pay, o.Total, o.Prov,
       CASE o.Status WHEN 'Routed' THEN 'SentToWms' WHEN 'InFulfillment' THEN CASE WHEN o.k % 2 = 0 THEN 'Picking' ELSE 'Packed' END
                     WHEN 'Shipped' THEN 'Shipped' WHEN 'Delivered' THEN 'Delivered' WHEN 'ReturnRequested' THEN 'Delivered'
                     WHEN 'Returned' THEN 'Returned' END AS FoStatus,
       CASE WHEN o.k % 17 = 0 THEN 'SelfPickup' ELSE 'Carrier' END AS Dm
INTO #fo FROM #o o WHERE o.Status IN ('Routed','InFulfillment','Shipped','Delivered','ReturnRequested','Returned');

INSERT oms.FulfillmentOrders (Id, FulfillmentNumber, ChannelOrderId, Sequence, OwnerId, WarehouseId, Status, DeliveryMethod, CodAmount,
                              RoutingStrategy, RoutedAt, ShippedAt, DeliveredAt)
SELECT FoId, CONCAT('FO-SB', 2000 + k, '-1'), OrderId, 1, @owner, @wh, FoStatus, Dm, CASE WHEN Pay = 'COD' THEN Total ELSE 0 END,
       'OwnerDefault', DATEADD(HOUR, 2, OrderedAt),
       CASE WHEN FoStatus IN ('Shipped','Delivered','Returned') THEN DATEADD(HOUR, 20, OrderedAt) END,
       CASE WHEN FoStatus IN ('Delivered','Returned') THEN DATEADD(HOUR, 50, OrderedAt) END
FROM #fo;
INSERT oms.FulfillmentOrderLines (FulfillmentOrderId, LineNumber, ChannelOrderLineId, ProductId, OwnerId, UomId, Quantity)
SELECT f.FoId, l.LineNumber, l.Id, ol.ProductId, @owner, @ea, l.Quantity
FROM #fo f JOIN oms.ChannelOrderLines l ON l.ChannelOrderId = f.OrderId JOIN #ol ol ON ol.Id = l.Id;

-- ---------- carrier accounts + selection rules ----------
DECLARE @acc TABLE (k INT, Id UNIQUEIDENTIFIER DEFAULT NEWID(), Carrier VARCHAR(20), Code VARCHAR(30), Name NVARCHAR(100), Cod VARCHAR(10), Def BIT);
INSERT @acc (k, Carrier, Code, Name, Cod, Def) VALUES
 (0, 'FLASH',    'SMP-FLASH',   N'Flash ของร้านตัวอย่าง',        'Operator', 1),
 (1, 'KERRY',    'SMP-KERRY',   N'Kerry ของร้านตัวอย่าง',        'Owner',    0),
 (2, 'JT',       'SMP-JT',      N'J&T ของร้านตัวอย่าง',          'Operator', 0),
 (3, 'THAIPOST', 'SMP-EMS',     N'ไปรษณีย์ไทย EMS',              'None',     0),
 (4, 'OWN',      'SMP-OWN',     N'รถร้าน / ส่งเองในเมือง',        'Operator', 0);
INSERT shipping.CarrierAccounts (Id, CarrierId, OwnerId, AccountCode, AccountName, CodEnabled, CodRemitTo, IsDefault, IsActive)
SELECT a.Id, c.Id, @owner, a.Code, a.Name, CASE WHEN a.Cod = 'None' THEN 0 ELSE 1 END, a.Cod, a.Def, 1
FROM @acc a JOIN master.Carriers c ON c.Code = a.Carrier;
INSERT shipping.CarrierSelectionRules (OwnerId, Priority, Province, WeightFromKg, WeightToKg, IsCod, Strategy, CarrierAccountId, IsActive)
SELECT @owner, n.n * 10,
       CASE WHEN n.n % 4 = 0 THEN g.Prov END,
       CASE WHEN n.n % 3 = 1 THEN 0 WHEN n.n % 3 = 2 THEN 2 END, CASE WHEN n.n % 3 = 1 THEN 2 WHEN n.n % 3 = 2 THEN 20 END,
       CASE WHEN n.n % 5 = 0 THEN 1 END, CASE WHEN n.n % 6 = 0 THEN 'Cheapest' ELSE 'FixedCarrier' END,
       CASE WHEN n.n % 6 = 0 THEN NULL ELSE a.Id END, CASE WHEN n.n % 7 = 0 THEN 0 ELSE 1 END
FROM #n n JOIN @acc a ON a.k = n.n % 5 JOIN #geo g ON g.k = n.n
WHERE n.n <= 12;

-- ---------- parcels (+ tracking) ----------
SELECT f.k, f.OrderId, f.FoId, NEWID() AS Id, a.Id AS AccId, a.Carrier, f.Pay, f.Total, f.Prov, f.OrderedAt,
       CASE f.FoStatus WHEN 'Packed' THEN 'LabelReady' WHEN 'Shipped' THEN CASE WHEN f.k % 3 = 0 THEN 'HandedOver' ELSE 'InTransit' END
                       WHEN 'Delivered' THEN 'Delivered' WHEN 'Returned' THEN 'ReturnedToSender' END AS PStatus,
       CONCAT(CASE a.Carrier WHEN 'FLASH' THEN 'TH' WHEN 'KERRY' THEN 'KEX' WHEN 'JT' THEN 'JT' WHEN 'THAIPOST' THEN 'EB' ELSE 'OWN' END,
              RIGHT(CONCAT('000000000', 412000000 + f.k * 7331), 10), CASE WHEN a.Carrier = 'THAIPOST' THEN 'TH' ELSE '' END) AS Trk,
       CAST(0.3 + (f.k % 7) * 0.35 AS DECIMAL(10,3)) AS Kg
INTO #pcl
FROM #fo f JOIN @acc a ON a.k = f.k % 4
WHERE f.Dm = 'Carrier' AND f.FoStatus IN ('Packed','Shipped','Delivered','Returned');

INSERT shipping.Parcels (Id, ParcelNumber, FulfillmentOrderId, LabelSource, CarrierId, CarrierAccountId, TrackingNumber, WeightKg, LengthCm, WidthCm, HeightCm,
                         VolumetricWeightKg, LabelStatus, LabelRequestedAt, Status, ShippingCost, CodAmount, HandedOverAt, DeliveredAt)
SELECT p.Id, CONCAT('PCL-SB', 2000 + p.k), p.FoId, 'Carrier', c.Id, p.AccId, p.Trk, p.Kg, 20 + p.k % 15, 15 + p.k % 10, 8 + p.k % 12,
       ROUND((20 + p.k % 15) * (15 + p.k % 10) * (8 + p.k % 12) / 5000.0, 3), 'Ready', DATEADD(HOUR, 8, p.OrderedAt), p.PStatus,
       32 + (p.k % 5) * 6, CASE WHEN p.Pay = 'COD' THEN p.Total ELSE 0 END,
       CASE WHEN p.PStatus <> 'LabelReady' THEN DATEADD(HOUR, 20, p.OrderedAt) END,
       CASE WHEN p.PStatus = 'Delivered' THEN DATEADD(HOUR, 50, p.OrderedAt) END
FROM #pcl p JOIN master.Carriers c ON c.Code = p.Carrier;
UPDATE f SET TrackingNumber = p.Trk, CarrierName = c.Name
FROM oms.FulfillmentOrders f JOIN #pcl p ON p.FoId = f.Id JOIN master.Carriers c ON c.Code = p.Carrier;

INSERT shipping.ParcelTrackingEvents (ParcelId, EventCode, Description, Location, OccurredAt)
SELECT p.Id, e.Code, e.Descr, CASE WHEN e.s = 3 THEN p.Prov ELSE N'ศูนย์คัดแยก บางนา' END, DATEADD(HOUR, e.h, p.OrderedAt)
FROM #pcl p
CROSS APPLY (VALUES (1, 'PICKED_UP', N'ขนส่งรับพัสดุแล้ว', 20), (2, 'IN_TRANSIT', N'พัสดุถึงศูนย์คัดแยก', 30),
                    (3, 'OUT_FOR_DELIVERY', N'กำลังนำส่ง', 46), (4, 'DELIVERED', N'ส่งถึงผู้รับแล้ว', 50),
                    (5, 'RETURNING', N'ผู้รับปฏิเสธ กำลังตีกลับ', 52)) e(s, Code, Descr, h)
WHERE (p.PStatus = 'HandedOver' AND e.s = 1) OR (p.PStatus = 'InTransit' AND e.s <= 2)
   OR (p.PStatus = 'Delivered' AND e.s <= 4) OR (p.PStatus = 'ReturnedToSender' AND e.s IN (1, 2, 3, 5));

-- self pickup handovers
INSERT shipping.PickupHandovers (FulfillmentOrderId, PickupCode, Status, ReadyAt, PickedUpAt, ReceiverName)
SELECT f.FoId, CONCAT('P', 4100 + f.k), CASE WHEN f.FoStatus IN ('Shipped','Delivered','Returned') THEN 'PickedUp' ELSE 'Ready' END,
       DATEADD(HOUR, 6, f.OrderedAt), CASE WHEN f.FoStatus IN ('Shipped','Delivered','Returned') THEN DATEADD(HOUR, 20, f.OrderedAt) END,
       CASE WHEN f.FoStatus IN ('Shipped','Delivered','Returned') THEN N'ผู้รับมารับเอง' END
FROM #fo f WHERE f.Dm = 'SelfPickup';

-- ---------- COD: collections, carrier remittances, owner payouts ----------
INSERT shipping.CodCollections (ParcelId, OwnerId, RemitTo, AmountDue, AmountCollected, Status, CollectedAt)
SELECT p.Id, @owner, CASE WHEN p.Carrier = 'KERRY' THEN 'Owner' ELSE 'Operator' END, p.Total,
       CASE WHEN p.PStatus = 'Delivered' THEN p.Total END,
       CASE WHEN p.PStatus = 'Delivered' THEN 'Collected' WHEN p.PStatus = 'ReturnedToSender' THEN 'NotCollected' ELSE 'Pending' END,
       CASE WHEN p.PStatus = 'Delivered' THEN DATEADD(HOUR, 50, p.OrderedAt) END
FROM #pcl p WHERE p.Pay = 'COD';

DECLARE @rem TABLE (k INT, Id UNIQUEIDENTIFIER DEFAULT NEWID(), AccId UNIQUEIDENTIFIER, Carrier VARCHAR(20));
INSERT @rem (k, AccId, Carrier) SELECT a.k, a.Id, a.Carrier FROM @acc a WHERE a.Carrier IN ('FLASH','JT');
-- the older delivered COD parcels of FLASH / J&T were remitted
SELECT c.Id AS CodId, p.Trk, c.AmountDue, r.Id AS RemId, ROW_NUMBER() OVER (PARTITION BY r.Id ORDER BY p.k) AS rn
INTO #remline
FROM shipping.CodCollections c JOIN #pcl p ON p.Id = c.ParcelId JOIN @rem r ON r.AccId = p.AccId
WHERE c.Status = 'Collected' AND p.k >= 52;
INSERT shipping.CarrierRemittances (Id, CarrierAccountId, RemittanceRef, RemittedAt, TotalAmount, Status)
SELECT r.Id, r.AccId, CONCAT('RMT-', r.Carrier, '-2612-0', r.k + 1), DATEADD(DAY, -2 - r.k, @now),
       ISNULL((SELECT SUM(AmountDue) FROM #remline WHERE RemId = r.Id), 0) + CASE WHEN r.k = 0 THEN 99 ELSE 0 END,
       CASE WHEN r.k = 0 THEN 'PartiallyMatched' ELSE 'Matched' END
FROM @rem r;
INSERT shipping.CarrierRemittanceLines (CarrierRemittanceId, TrackingNumber, Amount, CodCollectionId, MatchStatus)
SELECT RemId, Trk, AmountDue, CodId, 'Matched' FROM #remline;
INSERT shipping.CarrierRemittanceLines (CarrierRemittanceId, TrackingNumber, Amount, CodCollectionId, MatchStatus)
SELECT Id, 'TH0000099999', 99, NULL, 'NotFound' FROM @rem WHERE k = 0;
UPDATE c SET Status = 'Remitted', CarrierRemittanceId = rl.RemId
FROM shipping.CodCollections c JOIN #remline rl ON rl.CodId = c.Id;

-- payouts to the owner: one paid (from remitted money), one draft
DECLARE @pay1 UNIQUEIDENTIFIER = NEWID(), @pay2 UNIQUEIDENTIFIER = NEWID();
DECLARE @g1 DECIMAL(18,2) = (SELECT ISNULL(SUM(c.AmountDue), 0) FROM shipping.CodCollections c JOIN #remline rl ON rl.CodId = c.Id WHERE rl.rn % 2 = 1);
DECLARE @n1 INT = (SELECT COUNT(*) FROM #remline WHERE rn % 2 = 1);
INSERT shipping.OwnerCodPayouts (Id, PayoutNumber, OwnerId, PeriodFrom, PeriodTo, GrossCod, Deductions, NetAmount, Status, PaidAt, PaymentRef, ItemCount,
                                 DeductionNote, ApprovedAt)
VALUES (@pay1, 'CODP-SMP-0001', @owner, DATEADD(DAY, -30, CAST(@now AS DATE)), DATEADD(DAY, -8, CAST(@now AS DATE)), @g1, ROUND(@g1 * 0.02, 2),
        @g1 - ROUND(@g1 * 0.02, 2), 'Paid', DATEADD(DAY, -1, @now), 'KBANK-TRF-88120', @n1, N'ค่าธรรมเนียม COD 2%', DATEADD(DAY, -1, @now));
UPDATE c SET OwnerCodPayoutId = @pay1 FROM shipping.CodCollections c JOIN #remline rl ON rl.CodId = c.Id WHERE rl.rn % 2 = 1;
DECLARE @g2 DECIMAL(18,2) = (SELECT ISNULL(SUM(c.AmountDue), 0) FROM shipping.CodCollections c JOIN #remline rl ON rl.CodId = c.Id WHERE rl.rn % 2 = 0);
DECLARE @n2 INT = (SELECT COUNT(*) FROM #remline WHERE rn % 2 = 0);
INSERT shipping.OwnerCodPayouts (Id, PayoutNumber, OwnerId, PeriodFrom, PeriodTo, GrossCod, Deductions, NetAmount, Status, ItemCount)
VALUES (@pay2, 'CODP-SMP-0002', @owner, DATEADD(DAY, -7, CAST(@now AS DATE)), CAST(@now AS DATE), @g2, 0, @g2, 'Draft', @n2);
UPDATE c SET OwnerCodPayoutId = @pay2 FROM shipping.CodCollections c JOIN #remline rl ON rl.CodId = c.Id WHERE rl.rn % 2 = 0;

-- ---------- returns: 50 ----------
-- delivered / returned parcels (one return each) + a few unmatched returns that arrived without paperwork
SELECT TOP 50 ROW_NUMBER() OVER (ORDER BY p.k DESC) AS k, NEWID() AS Id, p.OrderId, p.FoId, p.Id AS ParcelId, p.PStatus, p.OrderedAt, p.Total
INTO #ret FROM #pcl p WHERE p.PStatus IN ('Delivered','ReturnedToSender','InTransit','HandedOver');
INSERT returns.ReturnRequests (Id, ReturnNumber, OwnerId, ReturnType, RefundStatus, ChannelOrderId, FulfillmentOrderId, OriginalParcelId,
                               ReasonCode, ReasonText, ReturnTrackingNumber, ExpectedWarehouseId, Status, RefundAmount)
SELECT r.Id, CONCAT('RET-SB', 3000 + r.k), @owner,
       CASE WHEN r.PStatus = 'ReturnedToSender' THEN 'RTS' WHEN r.k % 7 = 0 THEN 'RefundOnly' ELSE 'BuyerReturn' END,
       CASE WHEN r.k % 4 = 0 THEN 'Refunded' WHEN r.k % 4 = 1 THEN 'Requested' WHEN r.k % 4 = 2 THEN 'Approved' ELSE 'None' END,
       r.OrderId, r.FoId, r.ParcelId,
       CASE r.k % 5 WHEN 0 THEN 'Damaged' WHEN 1 THEN 'WrongItem' WHEN 2 THEN 'ChangedMind' WHEN 3 THEN 'NotAsDescribed' ELSE 'Refused' END,
       CASE r.k % 5 WHEN 0 THEN N'สินค้าแตกเสียหาย' WHEN 1 THEN N'ได้รับสินค้าผิดสี' WHEN 2 THEN N'เปลี่ยนใจ' WHEN 3 THEN N'ไม่ตรงปก' ELSE N'ผู้รับปฏิเสธรับพัสดุ' END,
       CONCAT('RT', RIGHT(CONCAT('00000000', 51000000 + r.k * 977), 9)), @wh,
       CASE WHEN r.k <= 12 THEN 'Requested' WHEN r.k <= 22 THEN 'InTransit' WHEN r.k <= 30 THEN 'Received' WHEN r.k <= 38 THEN 'Inspected'
            WHEN r.k <= 47 THEN 'Completed' ELSE 'Cancelled' END,
       CASE WHEN r.k % 4 IN (0, 2) THEN r.Total - 40 END
FROM #ret r;
INSERT returns.ReturnRequestLines (ReturnRequestId, ChannelOrderLineId, ProductId, OwnerId, UomId, ExpectedQuantity)
SELECT r.Id, l.Id, ol.ProductId, @owner, @ea, l.Quantity
FROM #ret r JOIN oms.ChannelOrderLines l ON l.ChannelOrderId = r.OrderId JOIN #ol ol ON ol.Id = l.Id;
-- received ones get a receipt
SELECT r.k, r.Id AS ReqId, NEWID() AS RcId, r.OrderedAt,
       CASE WHEN r.k <= 30 THEN 'Received' WHEN r.k <= 38 THEN 'Inspecting' ELSE 'Completed' END AS St
INTO #rc FROM #ret r WHERE r.k BETWEEN 23 AND 47;
INSERT returns.ReturnReceipts (Id, ReceiptNumber, ReturnRequestId, WarehouseId, ScannedTrackingNumber, Status, ReceivedAt)
SELECT rc.RcId, CONCAT('RRC-SB', 3000 + rc.k), rc.ReqId, @wh, rr.ReturnTrackingNumber, rc.St, DATEADD(DAY, 4, rc.OrderedAt)
FROM #rc rc JOIN returns.ReturnRequests rr ON rr.Id = rc.ReqId;
INSERT returns.ReturnReceiptLines (ReturnReceiptId, ReturnRequestLineId, ProductId, OwnerId, UomId, Quantity, Grade, Disposition, OwnerApprovalStatus, InspectionNote)
SELECT rc.RcId, l.Id, l.ProductId, @owner, @ea, l.ExpectedQuantity,
       CASE WHEN rc.k % 5 = 0 THEN 'Damaged' WHEN rc.k % 7 = 0 THEN 'Repack' ELSE 'Sellable' END,
       CASE WHEN rc.k % 5 = 0 THEN 'DamagedHold' WHEN rc.k % 7 = 0 THEN 'RepackArea' ELSE 'Restock' END,
       CASE WHEN rc.k % 5 = 0 THEN 'Pending' ELSE 'NotRequired' END,
       CASE WHEN rc.k % 5 = 0 THEN N'กล่องบุบ สินค้ามีรอย' END
FROM #rc rc JOIN returns.ReturnRequestLines l ON l.ReturnRequestId = rc.ReqId
WHERE rc.St <> 'Received';
-- unmatched returns (no order found yet)
INSERT returns.ReturnRequests (ReturnNumber, OwnerId, ReturnType, RefundStatus, ReturnTrackingNumber, ExpectedWarehouseId, Status, ReasonText)
SELECT CONCAT('RET-SB', 3900 + n), @owner, 'RTS', 'None', CONCAT('TH', 77000000 + n * 31, 'X'), @wh, 'Unmatched', N'พัสดุตีกลับไม่มีเลขออเดอร์'
FROM #n WHERE n <= 3;

-- ---------- payment slips (transfer orders) ----------
INSERT documents.Files (Id, EntityType, EntityId, FileName, ContentType, FileSize, Extension, Category, StorageProvider, StorageKey, IsArchived, CreatedAt)
SELECT NEWID(), 'PaymentSlip', o.Id, CONCAT('slip-SB-', 2000 + o.k, '-', x.s, '.jpg'), 'image/jpeg', 120000, '.jpg', 'PaymentSlip', 'Local',
       CONCAT('sample/slips/SB-', 2000 + o.k, '-', x.s, '.jpg'), 0, DATEADD(MINUTE, 15, o.OrderedAt)
FROM #o o CROSS APPLY (SELECT n AS s FROM #n WHERE n <= CASE WHEN o.k % 3 = 0 THEN 2 ELSE 1 END) x
WHERE o.Pay = 'Transfer';
INSERT oms.PaymentSlips (OwnerId, ChannelOrderId, FileId, Source, ExtractedAmount, ExtractedPaidAt, ExtractedRef, ExtractedBank, ReceiverAccountLast4,
                         ReceiverName, SenderNameMasked, ConfidencePct, MatchStatus, ReadBy, ReadAt, ReviewNote, CreatedAt)
SELECT @owner, o.Id, f.Id, CASE WHEN o.k % 2 = 0 THEN 'Chat' ELSE 'Upload' END,
       CASE WHEN o.k % 6 = 4 THEN o.Total - 100 ELSE o.Total END, DATEADD(MINUTE, 10, o.OrderedAt), CONCAT('2026', 100000 + o.k * 37),
       CASE o.k % 4 WHEN 0 THEN 'KBANK' WHEN 1 THEN 'SCB' WHEN 2 THEN 'BBL' ELSE 'KTB' END, '4821', N'บจก. ตัวอย่าง', N'นาย ส*** ใ***', 92 + o.k % 7,
       CASE WHEN o.Status = 'OnHold' THEN 'Pending' WHEN o.Status = 'Received' THEN 'Matched' WHEN o.k % 6 = 4 THEN 'Mismatch'
            WHEN f.FileName LIKE '%-2.jpg' THEN 'Duplicate' ELSE 'Approved' END,
       'Sample', DATEADD(MINUTE, 16, o.OrderedAt), CASE WHEN o.k % 6 = 4 THEN N'ยอดไม่ตรง ลูกค้าโอนขาด 100 บาท' END, f.CreatedAt
FROM #o o JOIN documents.Files f ON f.EntityType = 'PaymentSlip' AND f.EntityId = o.Id;

-- ---------- tax documents ----------
IF NOT EXISTS (SELECT 1 FROM taxdoc.OwnerDocProfiles WHERE OwnerId = @owner)
    INSERT taxdoc.OwnerDocProfiles (OwnerId, IsVatRegistered, SellerLegalName, SellerTaxId, SellerBranchCode, SellerAddress, BoxDocumentType,
                                    PrintRequestQr, QrRequiresDelivered, AutoIssueFromPlatformRequest, VatIncludedInPrice)
    VALUES (@owner, 1, N'บริษัท ตัวอย่าง จำกัด', '0105560000000', '00000', N'99 ถ.ตัวอย่าง แขวงลุมพินี เขตปทุมวัน กรุงเทพฯ 10330',
            'AbbreviatedTaxInvoice', 1, 1, 0, 1);
SELECT ROW_NUMBER() OVER (ORDER BY o.k) AS seq, o.k, o.Id AS OrderId, f.FoId, o.Total, o.Ship, o.OrderedAt, o.Rcpt,
       CASE WHEN o.k % 6 = 0 THEN 'FullTaxInvoice' WHEN o.k % 6 = 1 THEN 'Receipt' ELSE 'AbbreviatedTaxInvoice' END AS DocType,
       NEWID() AS Id
INTO #doc FROM #o o JOIN #fo f ON f.OrderId = o.Id WHERE o.Status IN ('Shipped','Delivered','ReturnRequested','Returned','InFulfillment');
INSERT taxdoc.BuyerDocuments (Id, OwnerId, ChannelOrderId, FulfillmentOrderId, DocType, DocNumber, IssueDate, SubTotal, VatAmount, GrandTotal, Status,
                              CancelledAt, CancelReason, PrintedAt, DeliveredVia, ETaxStatus, SellerLegalName, SellerTaxId, SellerBranchCode, SellerAddress,
                              VatRate, ShippingFee, Discount)
SELECT d.Id, @owner, d.OrderId, d.FoId, d.DocType,
       CONCAT(CASE d.DocType WHEN 'FullTaxInvoice' THEN 'INV' WHEN 'Receipt' THEN 'RC' ELSE 'ABB' END, '2612-',
              RIGHT(CONCAT('0000', ROW_NUMBER() OVER (PARTITION BY d.DocType ORDER BY d.k)), 4)),
       CAST(DATEADD(HOUR, 20, d.OrderedAt) AS DATE), ROUND(d.Total / 1.07, 2), d.Total - ROUND(d.Total / 1.07, 2), d.Total,
       CASE WHEN d.k % 23 = 0 THEN 'Cancelled' ELSE 'Issued' END,
       CASE WHEN d.k % 23 = 0 THEN DATEADD(DAY, 1, d.OrderedAt) END, CASE WHEN d.k % 23 = 0 THEN N'ออกผิดประเภท ลูกค้าขอใบกำกับเต็มรูป' END,
       DATEADD(HOUR, 18, d.OrderedAt), CASE WHEN d.DocType = 'FullTaxInvoice' THEN 'Email' ELSE 'InBox' END, 'NotApplicable',
       N'บริษัท ตัวอย่าง จำกัด', '0105560000000', '00000', N'99 ถ.ตัวอย่าง แขวงลุมพินี เขตปทุมวัน กรุงเทพฯ 10330', 7, d.Ship, 0
FROM #doc d;
INSERT taxdoc.BuyerDocumentLines (DocumentId, [LineNo], Sku, Description, Quantity, UnitPrice, Discount, Amount)
SELECT d.Id, l.LineNumber, l.SellerSku, l.ItemName, l.Quantity, l.UnitPrice, 0, l.LineTotal
FROM #doc d JOIN oms.ChannelOrderLines l ON l.ChannelOrderId = d.OrderId;
INSERT taxdoc.DocumentSequences (OwnerId, DocType, Prefix, PeriodKey, NextNumber)
SELECT @owner, DocType, CASE DocType WHEN 'FullTaxInvoice' THEN 'INV' WHEN 'Receipt' THEN 'RC' ELSE 'ABB' END, '2612', COUNT(*) + 1
FROM #doc GROUP BY DocType;
-- buyers asking for a full tax invoice
INSERT taxdoc.BuyerInvoiceRequests (OwnerId, ChannelOrderId, Source, BuyerType, BuyerName, BuyerTaxIdLast4, BuyerBranchCode, BuyerAddress, IsHeadOffice,
                                    BuyerEmail, Status, SubmittedAt)
SELECT @owner, d.OrderId, CASE WHEN d.k % 2 = 0 THEN 'BuyerForm' ELSE 'StaffEntry' END, CASE WHEN d.k % 3 = 0 THEN 'Company' ELSE 'Individual' END,
       CASE WHEN d.k % 3 = 0 THEN N'บริษัท ลูกค้าตัวอย่าง จำกัด' ELSE d.Rcpt END, RIGHT(CONCAT('000', d.k * 41), 4), '00000',
       N'88 ถ.ทดสอบ แขวงสีลม เขตบางรัก กรุงเทพฯ 10500', 1, 'buyer@example.com',
       CASE WHEN d.DocType = 'FullTaxInvoice' THEN 'Issued' ELSE 'Pending' END, DATEADD(HOUR, 30, d.OrderedAt)
FROM #doc d WHERE d.DocType = 'FullTaxInvoice' OR d.k % 10 = 3;

-- ---------- delivery points: 50 branches ----------
INSERT oms.DeliveryPoints (OwnerId, Region, Name, Code, RecipientName, RecipientPhone, PostalCode, SubDistrictId, AddressLine, IsActive)
SELECT @owner, CASE n.n % 4 WHEN 0 THEN N'กรุงเทพฯ' WHEN 1 THEN N'ภาคเหนือ' WHEN 2 THEN N'ภาคอีสาน' ELSE N'ภาคใต้' END,
       CONCAT(N'สาขา ', g.Dist, ' ', n.n), CONCAT('BR', RIGHT(CONCAT('00', n.n), 3)), CONCAT(N'ผู้จัดการสาขา ', f.v),
       CONCAT('02', RIGHT(CONCAT('0000000', 5550000 + n.n * 13), 7)), g.PostalCode, g.SubId,
       CONCAT(n.n * 7 % 300 + 1, N' ถ.หลัก ต.', g.Sub), CASE WHEN n.n % 12 = 0 THEN 0 ELSE 1 END
FROM #n n JOIN #geo g ON g.k = n.n + 50 JOIN @first f ON f.i = n.n % 20 WHERE n.n <= 50;

-- ---------- Excel job history: 50 ----------
INSERT integration.BulkJobs (OwnerId, JobType, Mode, FileName, Status, OnError, TotalRows, OkRows, WarningRows, ErrorRows, AppliedRows,
                             StartedAt, FinishedAt, CreatedAt)
SELECT @owner, 'Orders', CASE WHEN n.n % 4 = 0 THEN 'Update' ELSE 'Import' END,
       CONCAT(CASE WHEN n.n % 4 = 0 THEN N'อัปเดตออเดอร์-' ELSE N'ออเดอร์-LINE-' END, FORMAT(DATEADD(DAY, -n.n, @now), 'yyyyMMdd'), '.xlsx'),
       CASE WHEN n.n % 9 = 0 THEN 'Failed' WHEN n.n % 13 = 0 THEN 'Cancelled' ELSE 'Completed' END,
       CASE WHEN n.n % 5 = 0 THEN 'AllOrNothing' ELSE 'SkipBadRows' END,
       10 + n.n % 40, 10 + n.n % 40 - n.n % 4, n.n % 3, n.n % 4,
       CASE WHEN n.n % 9 = 0 OR n.n % 13 = 0 THEN 0 ELSE 10 + n.n % 40 - n.n % 4 + n.n % 3 END,
       DATEADD(HOUR, -n.n * 11, @now), DATEADD(SECOND, 40, DATEADD(HOUR, -n.n * 11, @now)), DATEADD(HOUR, -n.n * 11, @now)
FROM #n n WHERE n.n <= 50;

-- ---------- external WMS: 3 connections + call log ----------
DECLARE @ext TABLE (k INT, Id UNIQUEIDENTIFIER DEFAULT NEWID(), Name NVARCHAR(100), Url NVARCHAR(200), Active BIT);
INSERT @ext (k, Name, Url, Active) VALUES (0, N'คลังพาร์ทเนอร์ บางนา (ตัวอย่าง)', 'https://wms.partner-bangna.example/hooks/oms', 1),
                                          (1, N'คลังเชียงใหม่ (ดึงออเดอร์เอง)', NULL, 1),
                                          (2, N'คลังเก่า (ปิดแล้ว)', 'https://old-wms.example/hook', 0);
INSERT oms.ExternalWmsConnections (Id, Name, ApiKeyHash, ApiKeyLast4, WebhookUrl, IsActive, LastCallAt)
SELECT Id, Name, HASHBYTES('SHA2_256', CONCAT('sample-key-', k, NEWID())), RIGHT(CONCAT('000', 4100 + k * 7), 4), Url, Active,
       CASE WHEN Active = 1 THEN DATEADD(MINUTE, -5 - k * 30, @now) END
FROM @ext;
INSERT oms.ExternalWmsCalls (ConnectionId, Operation, Reference, StatusCode, Message, CalledAt)
SELECT e.Id, CASE n.n % 5 WHEN 0 THEN 'GET /orders' WHEN 1 THEN 'POST /orders/ack' WHEN 2 THEN 'POST /shipments' WHEN 3 THEN 'PUT /stock' ELSE 'webhook order.created' END,
       CONCAT('SB-', 2000 + n.n), CASE WHEN n.n % 11 = 0 THEN 422 WHEN n.n % 17 = 0 THEN 500 ELSE 200 END,
       CASE WHEN n.n % 11 = 0 THEN N'ไม่พบรหัสสินค้า SMP-099 ในคลังปลายทาง' WHEN n.n % 17 = 0 THEN N'คลังปลายทางตอบ error ระบบจะลองใหม่' ELSE N'สำเร็จ' END,
       DATEADD(MINUTE, -n.n * 23, @now)
FROM #n n JOIN @ext e ON e.k = n.n % 2 WHERE n.n <= 50;

-- ---------- 3PL billing: rate card, activities, 2 months invoiced ----------
DECLARE @rc UNIQUEIDENTIFIER = NEWID();
INSERT billing.RateCards (Id, OwnerId, Code, Name, EffectiveFrom, Currency, MinimumMonthlyCharge, Status)
VALUES (@rc, @owner, 'SMP-STD-2026', N'เรทมาตรฐานร้านตัวอย่าง 2026', '2026-01-01', 'THB', 3000, 'Active');
INSERT billing.RateCards (OwnerId, Code, Name, EffectiveFrom, EffectiveTo, Currency, MinimumMonthlyCharge, Status)
VALUES (@owner, 'SMP-STD-2025', N'เรทมาตรฐานร้านตัวอย่าง 2025', '2025-01-01', '2025-12-31', 'THB', 2500, 'Expired');
INSERT billing.RateCardLines (RateCardId, ActivityType, Basis, UnitPrice, StorageUnit, MarkupPct, Description, IsActive)
VALUES (@rc, 'Receiving',      'PerEach',     2,    NULL,       NULL, N'รับสินค้าเข้า ต่อชิ้น', 1),
       (@rc, 'Storage',        'PerDay',      15,   'Location', NULL, N'เช่าช่องเก็บ ต่อวัน', 1),
       (@rc, 'PickOrder',      'PerOrder',    12,   NULL,       NULL, N'หยิบสินค้า ต่อออเดอร์', 1),
       (@rc, 'PickPiece',      'PerEach',     3,    NULL,       NULL, N'หยิบสินค้า ชิ้นถัดไป', 1),
       (@rc, 'Pack',           'PerParcel',   8,    NULL,       NULL, N'แพ็กสินค้า ต่อกล่อง', 1),
       (@rc, 'Shipping',       'PassThrough', NULL, NULL,       10,   N'ค่าขนส่งตามจริง + 10%', 1),
       (@rc, 'ReturnHandling', 'PerEach',     10,   NULL,       NULL, N'รับคืน + ตรวจสภาพ ต่อชิ้น', 1);
INSERT billing.SurchargeRules (RateCardId, Code, Name, AppliesToActivityType, Measure, WeightBasis, Scope, RangeFrom, RangeTo, AmountType, Amount, IsActive)
VALUES (@rc, 'HEAVY', N'พัสดุหนักเกิน 5 กก.', 'Shipping', 'ParcelWeightKg', 'Actual', 'PerParcel', 5, NULL, 'Fixed', 20, 1),
       (@rc, 'COD',   N'ค่าธรรมเนียม COD',    'Shipping', 'CodAmount', 'Actual', 'PerParcel', 0, NULL, 'Percent', 2, 1);

-- activities from the sample parcels (pick / pack / shipping) + some receiving and returns
INSERT billing.BillableActivities (OwnerId, WarehouseId, ActivityType, ActivityDate, OccurredAt, Quantity, Unit, PieceCount, ParcelCount, WeightKg,
                                   CodAmount, Province, PassThroughCost, SourceType, SourceId, SourceNumber, IdempotencyKey, Note)
SELECT @owner, @wh, t.A, CAST(DATEADD(HOUR, 27, p.OrderedAt) AS DATE), DATEADD(HOUR, 20, p.OrderedAt),
       CASE t.A WHEN 'PickOrder' THEN 1 WHEN 'Pack' THEN 1 ELSE 1 END, CASE t.A WHEN 'PickOrder' THEN 'Order' ELSE 'Parcel' END,
       q.Pcs, 1, CASE WHEN t.A = 'Shipping' THEN p.Kg END, CASE WHEN t.A = 'Shipping' AND p.Pay = 'COD' THEN p.Total END,
       CASE WHEN t.A = 'Shipping' THEN p.Prov END, CASE WHEN t.A = 'Shipping' THEN 32 + (p.k % 5) * 6 END,
       CASE WHEN t.A = 'Shipping' THEN 'Parcel' ELSE 'Sample' END, p.Id, CONCAT('PCL-SB', 2000 + p.k),
       CONCAT('Sample:', p.Id, ':', t.A), N'ข้อมูลตัวอย่าง'
FROM #pcl p
CROSS APPLY (SELECT SUM(Qty) Pcs FROM #ol WHERE OrderId = p.OrderId) q
CROSS APPLY (VALUES ('PickOrder'), ('Pack'), ('Shipping')) t(A)
WHERE p.PStatus <> 'LabelReady';
INSERT billing.BillableActivities (OwnerId, WarehouseId, ActivityType, ActivityDate, OccurredAt, Quantity, Unit, PieceCount, SourceType, SourceNumber,
                                   IdempotencyKey, IsManual, Note)
SELECT @owner, @wh, CASE WHEN n.n % 2 = 0 THEN 'Receiving' ELSE 'ReturnHandling' END, CAST(DATEADD(DAY, -n.n * 3, @now) AS DATE), DATEADD(DAY, -n.n * 3, @now),
       20 + n.n * 5, 'Piece', 20 + n.n * 5, 'Sample', CONCAT(CASE WHEN n.n % 2 = 0 THEN 'GR-SMP-' ELSE 'RRC-SMP-' END, n.n),
       CONCAT('Sample:extra:', n.n), 0, N'ข้อมูลตัวอย่าง'
FROM #n n WHERE n.n <= 10;

-- two closed months: one paid, one issued (amounts are illustrative)
DECLARE @m INT = 1;
WHILE @m <= 2
BEGIN
    DECLARE @run UNIQUEIDENTIFIER = NEWID(), @inv UNIQUEIDENTIFIER = NEWID();
    DECLARE @from DATE = DATEFROMPARTS(YEAR(DATEADD(MONTH, -@m, @now)), MONTH(DATEADD(MONTH, -@m, @now)), 1);
    DECLARE @to DATE = EOMONTH(@from);
    INSERT billing.BillingRuns (Id, RunNumber, OwnerId, PeriodFrom, PeriodTo, Status, CalculatedAt, ConfirmedAt)
    VALUES (@run, CONCAT('BR-SMP-', FORMAT(@from, 'yyyyMM')), @owner, @from, @to, 'Invoiced', DATEADD(DAY, 1, CAST(@to AS DATETIME2)), DATEADD(DAY, 2, CAST(@to AS DATETIME2)));
    INSERT billing.ChargeLines (BillingRunId, OwnerId, ChargeType, Description, Quantity, UnitPrice, Amount)
    VALUES (@run, @owner, 'Base', N'ค่าหยิบสินค้า (ต่อออเดอร์)', 180 + @m * 20, 12, (180 + @m * 20) * 12),
           (@run, @owner, 'Base', N'ค่าแพ็กสินค้า', 180 + @m * 20, 8, (180 + @m * 20) * 8),
           (@run, @owner, 'Base', N'ค่าเก็บสินค้า (ช่องเก็บ × วัน)', 90, 15, 1350),
           (@run, @owner, 'PassThrough', N'ค่าขนส่ง (ตามจริง + 10%)', 180 + @m * 20, 41.8, ROUND((180 + @m * 20) * 41.8, 2)),
           (@run, @owner, 'Surcharge', N'ค่าธรรมเนียม COD 2%', 1, 1840, 1840);
    DECLARE @sub DECIMAL(18,2) = (SELECT SUM(Amount) FROM billing.ChargeLines WHERE BillingRunId = @run);
    INSERT billing.Invoices (Id, InvoiceNumber, OwnerId, BillingRunId, InvoiceDate, DueDate, SubTotal, VatRate, VatAmount, WhtRate, WhtAmount,
                             GrandTotal, NetPayable, Status)
    VALUES (@inv, CONCAT('INV3PL-SMP-', FORMAT(@from, 'yyyyMM')), @owner, @run, DATEADD(DAY, 2, @to), DATEADD(DAY, 32, @to), @sub, 7, ROUND(@sub * 0.07, 2),
            3, ROUND(@sub * 0.03, 2), @sub + ROUND(@sub * 0.07, 2), @sub + ROUND(@sub * 0.07, 2) - ROUND(@sub * 0.03, 2),
            CASE WHEN @m = 2 THEN 'Paid' ELSE 'Issued' END);
    INSERT billing.InvoiceLines (InvoiceId, LineNumber, ActivityType, Description, Quantity, UnitPrice, Amount)
    SELECT @inv, ROW_NUMBER() OVER (ORDER BY Id), NULL, Description, Quantity, UnitPrice, Amount FROM billing.ChargeLines WHERE BillingRunId = @run;
    UPDATE c SET InvoiceLineId = il.Id
    FROM billing.ChargeLines c JOIN billing.InvoiceLines il ON il.InvoiceId = @inv AND il.Description = c.Description WHERE c.BillingRunId = @run;
    IF @m = 2
        INSERT billing.CreditNotes (CreditNoteNumber, InvoiceId, OwnerId, Reason, Amount, VatAmount, WhtAmount, Status, IssueDate, InvoiceLineNumber)
        VALUES (CONCAT('CN3PL-SMP-', FORMAT(@from, 'yyyyMM')), @inv, @owner, N'คิดค่าเก็บสินค้าเกิน 10 วัน', 150, 10.5, 4.5, 'Issued', DATEADD(DAY, 10, @to), 3);
    SET @m += 1;
END

COMMIT;

SELECT 'created' AS Result, (SELECT Code FROM master.Warehouses WHERE Id = @wh) AS WarehouseCode;
