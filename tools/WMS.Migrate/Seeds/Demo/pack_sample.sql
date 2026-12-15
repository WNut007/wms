-- Pack-station sample data: picked sales orders ready to pack, pack stations and boxes.
-- Run by: dotnet run --project tools\WMS.Migrate -- seed-pack-sample [--tenant=CODE] [--warehouse=CODE]
-- Needs owner SAMPLE (seed-oms-sample first; --bulk adds OMS orders so some SOs come from OMS).
-- Parameters: @whCode (warehouse code, may be NULL = the SAMPLE owner's warehouse / first active one).
-- Idempotent: does nothing when SO-PKS-0001 already exists.
-- Creates:
--   stations PK-01..PK-03 (PK-01 with scale + webcam), shared boxes BOX-S/M/L + ENV-A4 and SAMPLE's own SMP-BRAND,
--   SAMPLE box allow list with hotkeys 1..5,
--   SO-PKS-0001..0004  B2C orders linked to OMS fulfilment orders (when the bulk OMS sample is there),
--   SO-PKS-0005        B2C order with a serial item (SMP-005 is switched to serial tracking),
--   SO-PKS-0006        B2B order, 8 lines / 200+ pieces (multi-carton),
-- all in status Picked (picked quantity = ordered), so scanning the SO number opens it on the pack screen.
SET NOCOUNT ON;
SET XACT_ABORT ON;

IF EXISTS (SELECT 1 FROM outbound.SalesOrders WHERE SoNumber = 'SO-PKS-0001')
BEGIN
    SELECT 'exists' AS Result, (SELECT w.Code FROM outbound.SalesOrders so JOIN master.Warehouses w ON w.Id = so.WarehouseId
                                WHERE so.SoNumber = 'SO-PKS-0001') AS WarehouseCode;
    RETURN;
END

DECLARE @owner UNIQUEIDENTIFIER = (SELECT Id FROM master.Owners WHERE Code = 'SAMPLE');
IF @owner IS NULL
BEGIN
    SELECT 'no-sample' AS Result, CAST(NULL AS VARCHAR(50)) AS WarehouseCode;
    RETURN;
END

DECLARE @wh UNIQUEIDENTIFIER =
    COALESCE((SELECT TOP 1 Id FROM master.Warehouses WHERE IsActive = 1 AND Code = @whCode),
             CASE WHEN @whCode IS NULL THEN (SELECT TOP 1 w.Id FROM master.Warehouses w
                  JOIN oms.OwnerWarehouseSettings ows ON ows.WarehouseId = w.Id AND ows.OwnerId = @owner
                  WHERE w.IsActive = 1 ORDER BY w.Code) END,
             CASE WHEN @whCode IS NULL THEN (SELECT TOP 1 Id FROM master.Warehouses WHERE IsActive = 1 ORDER BY Code) END);
IF @wh IS NULL
BEGIN
    SELECT 'no-warehouse' AS Result, @whCode AS WarehouseCode;
    RETURN;
END

DECLARE @cust UNIQUEIDENTIFIER = (SELECT TOP 1 Id FROM master.Customers WHERE Status = 'Active' ORDER BY Code);
IF @cust IS NULL
BEGIN
    SELECT 'no-customer' AS Result, CAST(NULL AS VARCHAR(50)) AS WarehouseCode;
    RETURN;
END

BEGIN TRAN;

-- Pack stations -------------------------------------------------------------------------------
INSERT master.PackStations (Id, WarehouseId, Code, Name, Type, HasScale, HasWebcam, VideoEnabled, HasPrinter, Status, IsActive,
                            LabelPrinter, ManifestPrinter, ScaleDevice, CameraDevice, CreatedAt)
SELECT NEWID(), @wh, s.Code, s.Name, 'Standard', s.Scale, s.Cam, s.Cam, 1, 'Available', 1, s.Lbl, s.A5, s.ScaleDev, s.CamDev, SYSUTCDATETIME()
FROM (VALUES ('PK-01', N'โต๊ะแพ็ก 1', 1, 1, N'Zebra ZD421 (100x150)', N'HP LaserJet (A5)', N'USB scale', N'USB webcam'),
             ('PK-02', N'โต๊ะแพ็ก 2', 0, 1, N'Zebra ZD421 (100x150)', N'HP LaserJet (A5)', NULL, N'USB webcam'),
             ('PK-03', N'โต๊ะแพ็ก 3 (B2B)', 1, 0, N'Zebra ZD421 (100x150)', NULL, N'Floor scale', NULL))
     s(Code, Name, Scale, Cam, Lbl, A5, ScaleDev, CamDev)
WHERE NOT EXISTS (SELECT 1 FROM master.PackStations p WHERE p.WarehouseId = @wh AND p.Code = s.Code);

-- Boxes + SAMPLE allow list --------------------------------------------------------------------
INSERT master.BoxTypes (Id, Code, Name, Barcode, InternalLengthCm, InternalWidthCm, InternalHeightCm, InternalVolumeCubicCm,
                        EmptyWeightKg, UnitCost, IsShared, OwnerId, IsActive, CreatedAt)
SELECT NEWID(), b.Code, b.Name, b.Code, b.L, b.W, b.H, b.L * b.W * ISNULL(b.H, 1), b.Kg, b.Cost, b.Shared,
       CASE WHEN b.Shared = 1 THEN NULL ELSE @owner END, 1, SYSUTCDATETIME()
FROM (VALUES ('BOX-S', N'กล่อง S', 25.0, 20.0, 10.0, 0.15, 6.0, 1),
             ('BOX-M', N'กล่อง M', 35.0, 25.0, 20.0, 0.25, 9.0, 1),
             ('BOX-L', N'กล่อง L', 45.0, 35.0, 30.0, 0.40, 14.0, 1),
             ('ENV-A4', N'ซองพัสดุ A4', 32.0, 45.0, NULL, 0.03, 3.0, 1),
             ('SMP-BRAND', N'กล่องแบรนด์ SAMPLE', 30.0, 22.0, 12.0, 0.20, 0.0, 0))
     b(Code, Name, L, W, H, Kg, Cost, Shared)
WHERE NOT EXISTS (SELECT 1 FROM master.BoxTypes x WHERE x.Code = b.Code);

INSERT master.OwnerBoxTypes (OwnerId, BoxTypeId, SortOrder, Hotkey, ChargeMode, IsActive)
SELECT @owner, bt.Id, k.N, k.N, CASE WHEN bt.Code = 'SMP-BRAND' THEN 'NoCharge' ELSE 'RateCard' END, 1
FROM (VALUES ('BOX-S', 1), ('BOX-M', 2), ('BOX-L', 3), ('ENV-A4', 4), ('SMP-BRAND', 5)) k(Code, N)
JOIN master.BoxTypes bt ON bt.Code = k.Code
WHERE NOT EXISTS (SELECT 1 FROM master.OwnerBoxTypes o WHERE o.OwnerId = @owner AND o.BoxTypeId = bt.Id);

-- Serial-tracked sample item
UPDATE master.Products SET TrackingMethod = 'LotAndSerial' WHERE Code = 'SMP-005' AND TrackingMethod <> 'LotAndSerial';

-- SO-PKS-0001..0004 from OMS fulfilment orders (bulk OMS sample) ----------------------------------
DECLARE @n INT = 0, @fo UNIQUEIDENTIFIER, @so UNIQUEIDENTIFIER, @no VARCHAR(50);
DECLARE @carriers TABLE (N INT, Name NVARCHAR(100));
INSERT @carriers VALUES (1, N'Flash Express'), (2, N'J&T Express'), (3, N'Kerry Express'), (4, N'Thailand Post');

DECLARE c CURSOR LOCAL FAST_FORWARD FOR
    SELECT TOP 4 fo.Id FROM oms.FulfillmentOrders fo
    WHERE fo.OwnerId = @owner AND fo.SalesOrderId IS NULL AND fo.Status IN ('Pending', 'SentToWms', 'Allocated', 'Picking')
      AND EXISTS (SELECT 1 FROM oms.FulfillmentOrderLines l WHERE l.FulfillmentOrderId = fo.Id)
    ORDER BY fo.FulfillmentNumber;
OPEN c; FETCH NEXT FROM c INTO @fo;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @n += 1; SET @so = NEWID(); SET @no = 'SO-PKS-' + RIGHT('0000' + CAST(@n AS VARCHAR(4)), 4);
    INSERT outbound.SalesOrders (Id, SoNumber, CustomerId, WarehouseId, OrderDate, Status, ShipByDeadline, CreatedAt, Version)
    VALUES (@so, @no, @cust, @wh, CAST(SYSUTCDATETIME() AS DATE), 'Picked', DATEADD(HOUR, 4 + @n * 2, SYSUTCDATETIME()), SYSUTCDATETIME(), 1);
    -- SO lines are base units (migration 040); the ordered unit is kept in OrderUomId / OrderQuantity
    INSERT outbound.SalesOrderLines (Id, SalesOrderId, LineNumber, ProductId, OwnerId, UomId, OrderedQuantity, AllocatedQuantity, PickedQuantity,
                                     OrderUomId, OrderQuantity, CreatedAt, Version)
    SELECT NEWID(), @so, ROW_NUMBER() OVER (ORDER BY l.LineNumber), l.ProductId, l.OwnerId, f.BaseUomId,
           l.Quantity * f.Factor, 0, l.Quantity * f.Factor, l.UomId, l.Quantity, SYSUTCDATETIME(), 1
    FROM oms.FulfillmentOrderLines l CROSS APPLY master.tvf_UomFactor(l.ProductId, l.UomId) f
    WHERE l.FulfillmentOrderId = @fo;
    UPDATE l SET SalesOrderLineId = sol.Id
    FROM oms.FulfillmentOrderLines l
    JOIN (SELECT Id, ROW_NUMBER() OVER (ORDER BY LineNumber) rn FROM oms.FulfillmentOrderLines WHERE FulfillmentOrderId = @fo) o ON o.Id = l.Id
    JOIN outbound.SalesOrderLines sol ON sol.SalesOrderId = @so AND sol.LineNumber = o.rn;
    UPDATE oms.FulfillmentOrders
       SET SalesOrderId = @so, Status = 'Picking', UpdatedAt = SYSUTCDATETIME(),
           CarrierName = COALESCE(CarrierName, (SELECT Name FROM @carriers WHERE N = @n))
     WHERE Id = @fo;
    FETCH NEXT FROM c INTO @fo;
END
CLOSE c; DEALLOCATE c;

-- Plain B2C orders when there were fewer than 4 OMS orders to use
WHILE @n < 4
BEGIN
    SET @n += 1; SET @so = NEWID(); SET @no = 'SO-PKS-' + RIGHT('0000' + CAST(@n AS VARCHAR(4)), 4);
    INSERT outbound.SalesOrders (Id, SoNumber, CustomerId, WarehouseId, OrderDate, Status, ShipByDeadline, CreatedAt, Version)
    VALUES (@so, @no, @cust, @wh, CAST(SYSUTCDATETIME() AS DATE), 'Picked', DATEADD(HOUR, 4 + @n * 2, SYSUTCDATETIME()), SYSUTCDATETIME(), 1);
    INSERT outbound.SalesOrderLines (Id, SalesOrderId, LineNumber, ProductId, OwnerId, UomId, OrderedQuantity, AllocatedQuantity, PickedQuantity, CreatedAt, Version)
    SELECT NEWID(), @so, ROW_NUMBER() OVER (ORDER BY p.Code), p.Id, @owner, p.BaseUomId, x.Q, 0, x.Q, SYSUTCDATETIME(), 1
    FROM master.Products p
    CROSS APPLY (SELECT CAST(1 + ABS(CHECKSUM(p.Code, @n)) % 3 AS DECIMAL(18,4)) Q) x
    WHERE p.OwnerId = @owner AND p.Code IN (CASE @n WHEN 1 THEN 'SMP-001' WHEN 2 THEN 'SMP-002' WHEN 3 THEN 'SMP-003' ELSE 'SMP-004' END, 'SMP-008');
END

-- SO-PKS-0005: serial item (scan SMP-005 then its serial numbers) ---------------------------------
SET @so = NEWID();
INSERT outbound.SalesOrders (Id, SoNumber, CustomerId, WarehouseId, OrderDate, Status, ShipByDeadline, CreatedAt, Version)
VALUES (@so, 'SO-PKS-0005', @cust, @wh, CAST(SYSUTCDATETIME() AS DATE), 'Picked', DATEADD(HOUR, 3, SYSUTCDATETIME()), SYSUTCDATETIME(), 1);
INSERT outbound.SalesOrderLines (Id, SalesOrderId, LineNumber, ProductId, OwnerId, UomId, OrderedQuantity, AllocatedQuantity, PickedQuantity, CreatedAt, Version)
SELECT NEWID(), @so, ROW_NUMBER() OVER (ORDER BY p.Code), p.Id, @owner, p.BaseUomId, x.Q, 0, x.Q, SYSUTCDATETIME(), 1
FROM master.Products p
CROSS APPLY (SELECT CAST(CASE p.Code WHEN 'SMP-005' THEN 2 WHEN 'SMP-008' THEN 3 ELSE 1 END AS DECIMAL(18,4)) Q) x
WHERE p.OwnerId = @owner AND p.Code IN ('SMP-005', 'SMP-008', 'SMP-002');

-- SO-PKS-0006: B2B, many lines, needs several cartons -------------------------------------------
SET @so = NEWID();
INSERT outbound.SalesOrders (Id, SoNumber, CustomerId, WarehouseId, OrderDate, Status, CreatedAt, Version)
VALUES (@so, 'SO-PKS-0006', @cust, @wh, CAST(SYSUTCDATETIME() AS DATE), 'Picked', SYSUTCDATETIME(), 1);
INSERT outbound.SalesOrderLines (Id, SalesOrderId, LineNumber, ProductId, OwnerId, UomId, OrderedQuantity, AllocatedQuantity, PickedQuantity, CreatedAt, Version)
SELECT NEWID(), @so, ROW_NUMBER() OVER (ORDER BY p.Code), p.Id, @owner, p.BaseUomId, x.Q, 0, x.Q, SYSUTCDATETIME(), 1
FROM master.Products p
CROSS APPLY (SELECT CAST(10 + (ABS(CHECKSUM(p.Code)) % 4) * 10 AS DECIMAL(18,4)) Q) x
WHERE p.OwnerId = @owner AND p.Code IN ('SMP-001', 'SMP-002', 'SMP-003', 'SMP-004', 'SMP-006', 'SMP-007', 'SMP-008', 'SMP-009');

COMMIT;

SELECT so.SoNumber, COUNT(l.Id) AS Lines, SUM(l.PickedQuantity) AS Pieces
FROM outbound.SalesOrders so JOIN outbound.SalesOrderLines l ON l.SalesOrderId = so.Id
WHERE so.SoNumber LIKE 'SO-PKS-%' GROUP BY so.SoNumber ORDER BY so.SoNumber;
SELECT 'created' AS Result, (SELECT Code FROM master.Warehouses WHERE Id = @wh) AS WarehouseCode;
