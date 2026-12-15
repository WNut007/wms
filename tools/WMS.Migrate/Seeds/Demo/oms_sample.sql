-- OMS sample data for trying the OMS screens on a local / demo tenant.
-- Run by: dotnet run --project tools\WMS.Migrate -- seed-oms-sample [--tenant=CODE] [--warehouse=CODE]
-- Parameters: @whCode (warehouse code, may be NULL = first active warehouse).
-- Idempotent: does nothing when Owner 'SAMPLE' already exists.
-- Everything it creates is marked "ตัวอย่าง" / code prefix SMP so it is easy to spot.
SET NOCOUNT ON;
SET XACT_ABORT ON;

IF EXISTS (SELECT 1 FROM master.Owners WHERE Code = 'SAMPLE')
BEGIN
    SELECT 'exists' AS Result, (SELECT TOP 1 w.Code FROM master.Warehouses w
        JOIN oms.OwnerWarehouseSettings ows ON ows.WarehouseId = w.Id
        JOIN master.Owners o ON o.Id = ows.OwnerId AND o.Code = 'SAMPLE') AS WarehouseCode;
    RETURN;
END

DECLARE @wh UNIQUEIDENTIFIER =
    (SELECT TOP 1 Id FROM master.Warehouses
     WHERE IsActive = 1 AND (@whCode IS NULL OR Code = @whCode) ORDER BY Code);
IF @wh IS NULL
BEGIN
    SELECT 'no-warehouse' AS Result, @whCode AS WarehouseCode;
    RETURN;
END

BEGIN TRAN;

-- Units: EA is seeded by the base migrations; BOX is added if missing.
DECLARE @ea UNIQUEIDENTIFIER = (SELECT Id FROM master.UnitsOfMeasure WHERE Code = 'EA');
IF NOT EXISTS (SELECT 1 FROM master.UnitsOfMeasure WHERE Code = 'BOX')
    INSERT master.UnitsOfMeasure (Code, Name, Type, IsBase, IsActive, CreatedAt)
    VALUES ('BOX', N'กล่อง', 'Count', 0, 1, SYSUTCDATETIME());
DECLARE @box UNIQUEIDENTIFIER = (SELECT Id FROM master.UnitsOfMeasure WHERE Code = 'BOX');

-- Category
IF NOT EXISTS (SELECT 1 FROM master.ProductCategories WHERE Code = 'SAMPLE')
    INSERT master.ProductCategories (Code, Name, Path, IsActive, CreatedAt)
    VALUES ('SAMPLE', N'สินค้าตัวอย่าง', N'/สินค้าตัวอย่าง', 1, SYSUTCDATETIME());
DECLARE @cat UNIQUEIDENTIFIER = (SELECT Id FROM master.ProductCategories WHERE Code = 'SAMPLE');

-- Owner (the seller / 3PL client)
DECLARE @owner UNIQUEIDENTIFIER = NEWID();
INSERT master.Owners (Id, Code, Name, LegalName, OwnerType, ContactName, Phone, Address, IsActive, CreatedAt)
VALUES (@owner, 'SAMPLE', N'ร้านตัวอย่าง (ข้อมูลทดลอง)', N'บริษัท ตัวอย่าง จำกัด', 'Customer3PL',
        N'คุณทดลอง ระบบ', '0800000000', N'99 ถ.ตัวอย่าง แขวงลุมพินี เขตปทุมวัน กรุงเทพฯ 10330', 1, SYSUTCDATETIME());

-- Products: code, name, brand, owner SKU, barcode, weight kg, price, stock, box size, box price
DECLARE @p TABLE (Code VARCHAR(20), Name NVARCHAR(200), Brand NVARCHAR(100), OwnerSku VARCHAR(50), Barcode VARCHAR(20),
                  WeightKg DECIMAL(10,3), Price DECIMAL(18,2), Qty DECIMAL(18,4), BoxSize INT NULL, BoxPrice DECIMAL(18,2) NULL,
                  Id UNIQUEIDENTIFIER DEFAULT NEWID());
INSERT @p (Code, Name, Brand, OwnerSku, Barcode, WeightKg, Price, Qty, BoxSize, BoxPrice) VALUES
 ('SMP-001', N'ชาเขียวมัทฉะ 100 ก.',            N'ชาไทยดี',   'MATCHA-100',  '8850000000017', 0.120, 189, 240, 12, 2100),
 ('SMP-002', N'กาแฟดริป คั่วกลาง 10 ซอง',       N'ดอยบน',     'DRIP-M10',    '8850000000024', 0.150, 159, 180, NULL, NULL),
 ('SMP-003', N'แก้วมัค เซรามิก 350 มล.',        N'บ้านดิน',   'MUG-350',     '8850000000031', 0.400, 129,  60, NULL, NULL),
 ('SMP-004', N'สบู่สมุนไพร 100 ก.',              N'สมุนไพรไทย','SOAP-HERB',   '8850000000048', 0.110,  59, 480, 24, 1300),
 ('SMP-005', N'ครีมกันแดด SPF50 50 มล.',        N'แดดดี',     'SUN-50',      '8850000000055', 0.080, 299,  90, NULL, NULL),
 ('SMP-006', N'เสื้อยืดคอกลม สีขาว ไซซ์ M',      N'ผ้าดี',     'TEE-WHT-M',   '8850000000062', 0.200, 199,  50, NULL, NULL),
 ('SMP-007', N'เสื้อยืดคอกลม สีขาว ไซซ์ L',      N'ผ้าดี',     'TEE-WHT-L',   '8850000000079', 0.220, 199,  40, NULL, NULL),
 ('SMP-008', N'ถุงผ้าแคนวาส',                    N'ผ้าดี',     'BAG-CANVAS',  '8850000000086', 0.150,  99, 120, NULL, NULL),
 ('SMP-009', N'น้ำผึ้งป่า 500 ก.',                N'ผึ้งงาม',   'HONEY-500',   '8850000000093', 0.700, 249,  72,  6, 1400),
 ('SMP-010', N'หูฟังบลูทูธ ไร้สาย',               N'เสียงใส',   'EARBUD-BT',   '8850000000109', 0.250, 890,   3, NULL, NULL),
 ('SMP-011', N'สายชาร์จ USB-C 1 ม.',             N'เสียงใส',   'CABLE-C1',    '8850000000116', 0.060, 149, 200, NULL, NULL),
 ('SMP-012', N'ปากกาเจล 0.5 มม. (แพ็ค 3 ด้าม)',   N'เขียนดี',   'PEN-GEL3',    '8850000000123', 0.050,  45,   0, NULL, NULL);

-- Pack Key per SKU (migration 040): level 1 EA, level 2 BOX. The box level carries the box
-- weight, which is how the order grid works out weight per unit.
UPDATE @p SET BoxSize = 12 WHERE BoxSize IS NULL;
UPDATE @p SET BoxPrice = ROUND(Price * BoxSize * 0.93, 0) WHERE BoxPrice IS NULL;
DECLARE @k TABLE (ProductId UNIQUEIDENTIFIER, KeyId UNIQUEIDENTIFIER DEFAULT NEWID());
INSERT @k (ProductId) SELECT Id FROM @p;
INSERT master.PackKeys (Id, Code, Name, OwnerId, BaseUomId, Status, CreatedAt)
SELECT k.KeyId, 'PK-' + p.Code, LEFT(p.Name, 100), @owner, @ea, 'Active', SYSUTCDATETIME()
FROM @p p JOIN @k k ON k.ProductId = p.Id;
INSERT master.PackKeyLevels (PackKeyId, LevelNo, LevelType, UomId, QtyPerBase, Label, WeightKg, CreatedAt)
SELECT k.KeyId, 1, 'Piece', @ea, 1, N'ชิ้น', p.WeightKg, SYSUTCDATETIME() FROM @p p JOIN @k k ON k.ProductId = p.Id
UNION ALL
SELECT k.KeyId, 2, 'Carton', @box, p.BoxSize, N'กล่อง', p.WeightKg * p.BoxSize, SYSUTCDATETIME() FROM @p p JOIN @k k ON k.ProductId = p.Id;

INSERT master.Products (Id, Code, Name, CategoryId, BaseUomId, TrackingMethod, Status, Brand,
                        OwnerId, PackKeyId, SellPrice, Currency, CreatedAt)
SELECT p.Id, p.Code, p.Name, @cat, @ea, 'None', 'Active', p.Brand, @owner, k.KeyId, p.Price, 'THB', SYSUTCDATETIME()
FROM @p p JOIN @k k ON k.ProductId = p.Id;

-- barcodes: the EAN is primary, the owner's own code is a 'Customer' barcode
INSERT master.ProductBarcodes (ProductId, Barcode, BarcodeType, IsPrimary, IsActive, CreatedAt)
SELECT Id, Barcode, 'EAN-13', 1, 1, SYSUTCDATETIME() FROM @p;
INSERT master.ProductBarcodes (ProductId, Barcode, BarcodeType, IsPrimary, IsActive, Note, CreatedAt)
SELECT Id, OwnerSku, 'Customer', 0, 1, N'รหัสสินค้าของเจ้าของ', SYSUTCDATETIME() FROM @p;

-- Default selling prices (base unit + box)
INSERT oms.OwnerProductPrices (OwnerId, ProductId, UomId, BasePrice, Currency)
SELECT @owner, Id, @ea, Price, 'THB' FROM @p;
INSERT oms.OwnerProductPrices (OwnerId, ProductId, UomId, BasePrice, Currency)
SELECT @owner, Id, @box, BoxPrice, 'THB' FROM @p;

-- Storage zone + 3 bins in the chosen warehouse, then stock
DECLARE @zone UNIQUEIDENTIFIER = (SELECT Id FROM master.Zones WHERE WarehouseId = @wh AND Code = 'SMP');
IF @zone IS NULL
BEGIN
    SET @zone = NEWID();
    INSERT master.Zones (Id, WarehouseId, Code, Name, Type, Temperature, IsActive, CreatedAt)
    VALUES (@zone, @wh, 'SMP', N'โซนสินค้าตัวอย่าง', 'Storage', 'Ambient', 1, SYSUTCDATETIME());
END
INSERT master.Locations (WarehouseId, ZoneId, Code, Description, Status, IsActive, CreatedAt)
SELECT @wh, @zone, v.Code, N'ชั้นวางสินค้าตัวอย่าง', 'Active', 1, SYSUTCDATETIME()
FROM (VALUES ('SMP-A01'), ('SMP-A02'), ('SMP-A03')) v(Code)
WHERE NOT EXISTS (SELECT 1 FROM master.Locations l WHERE l.WarehouseId = @wh AND l.Code = v.Code);

INSERT inventory.Stock (LocationId, ProductId, OwnerId, UomId, QuantityOnHand, QuantityAllocated, LastMovementAt, CreatedAt)
SELECT l.Id, p.Id, @owner, @ea, p.Qty, 0, SYSUTCDATETIME(), SYSUTCDATETIME()
FROM @p p
JOIN master.Locations l ON l.WarehouseId = @wh
 AND l.Code = CASE WHEN p.Code <= 'SMP-004' THEN 'SMP-A01' WHEN p.Code <= 'SMP-008' THEN 'SMP-A02' ELSE 'SMP-A03' END
WHERE p.Qty > 0;

-- Orders of this Owner go to this warehouse
INSERT oms.OwnerWarehouseSettings (OwnerId, WarehouseId, RoutingPriority, IsActive)
VALUES (@owner, @wh, 1, 1);

-- A Shopee shop (not connected: platform keys come later) with listings and SKU mappings
DECLARE @shop UNIQUEIDENTIFIER = NEWID();
INSERT oms.Shops (Id, OwnerId, ChannelId, ShopCode, ShopName, ExternalShopId, Status, OrderSyncEnabled, StockSyncEnabled)
SELECT @shop, @owner, c.Id, 'SMP-SHOPEE', N'ร้านตัวอย่าง บน Shopee', NULL, 'PendingAuth', 0, 0
FROM master.Channels c WHERE c.Code = 'SHOPEE';
INSERT oms.ShopWarehouses (ShopId, WarehouseId, Priority, IsActive) VALUES (@shop, @wh, 1, 1);

DECLARE @ci TABLE (Ext VARCHAR(50), Var VARCHAR(50), SellerSku VARCHAR(50), ItemName NVARCHAR(200), VarName NVARCHAR(100),
                   Price DECIMAL(18,2), MapTo VARCHAR(20) NULL, Qty INT NULL, Kind VARCHAR(10), Id UNIQUEIDENTIFIER DEFAULT NEWID());
INSERT @ci (Ext, Var, SellerSku, ItemName, VarName, Price, MapTo, Qty, Kind) VALUES
 ('900001', '',     'SHP-MATCHA',   N'ชาเขียวมัทฉะแท้ 100 ก.',                  NULL,           189, 'SMP-001', 1, 'Single'),
 ('900001', '9001', 'SHP-MATCHA-2', N'ชาเขียวมัทฉะแท้ 100 ก.',                  N'แพ็คคู่ 2 ถุง', 359, 'SMP-001', 2, 'Single'),
 ('900002', '',     'SHP-MUG',      N'แก้วมัคเซรามิก 350 มล. ทรงมินิมอล',        NULL,           129, 'SMP-003', 1, 'Single'),
 ('900003', '9101', 'SHP-TEE-M',    N'เสื้อยืดคอกลม Cotton 100%',              N'สีขาว / M',     199, 'SMP-006', 1, 'Single'),
 ('900003', '9102', 'SHP-TEE-L',    N'เสื้อยืดคอกลม Cotton 100%',              N'สีขาว / L',     199, 'SMP-007', 1, 'Single'),
 ('900004', '',     'SHP-GIFTSET',  N'เซ็ตของขวัญ ชามัทฉะ + แก้วมัค แถมถุงผ้า', NULL,           299, NULL,      NULL, 'Bundle'),
 ('900005', '',     'SHP-NEW-ITEM', N'สินค้าใหม่ ยังไม่ได้จับคู่ SKU',           NULL,            99, NULL,      NULL, 'None');

INSERT oms.ChannelItems (Id, ShopId, ExternalItemId, ExternalVariationId, SellerSku, ItemName, VariationName, ListingStatus, LivePrice, MappingStatus)
SELECT Id, @shop, Ext, Var, SellerSku, ItemName, VarName, 'Live', Price,
       CASE WHEN Kind = 'None' THEN 'Unmapped' ELSE 'Mapped' END
FROM @ci;

INSERT oms.SkuMappings (ChannelItemId, OwnerId, MappingType, ProductId, UomId, QuantityPerUnit, Status, MatchMethod, MappedBySide)
SELECT c.Id, @owner, 'Single', p.Id, @ea, c.Qty, 'Active', 'Manual', 'Operator'
FROM @ci c JOIN @p p ON p.Code = c.MapTo WHERE c.Kind = 'Single';

DECLARE @bundleItem UNIQUEIDENTIFIER = (SELECT Id FROM @ci WHERE Kind = 'Bundle');
DECLARE @bundle UNIQUEIDENTIFIER = NEWID();
INSERT oms.SkuMappings (Id, ChannelItemId, OwnerId, MappingType, Status, MatchMethod, MappedBySide)
VALUES (@bundle, @bundleItem, @owner, 'Bundle', 'Active', 'Manual', 'Operator');
INSERT oms.SkuMappingComponents (SkuMappingId, ProductId, UomId, Quantity, IsGift)
SELECT @bundle, p.Id, @ea, 1, CASE WHEN p.Code = 'SMP-008' THEN 1 ELSE 0 END
FROM @p p WHERE p.Code IN ('SMP-001', 'SMP-003', 'SMP-008');

COMMIT;

SELECT 'created' AS Result, (SELECT Code FROM master.Warehouses WHERE Id = @wh) AS WarehouseCode;
