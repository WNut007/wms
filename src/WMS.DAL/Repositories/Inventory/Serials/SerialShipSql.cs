namespace WMS.DAL.Repositories.Inventory.Serials;

/// <summary>
/// Serials leave the warehouse with their shipment. Appended to the batch that flips Shipments to 'Shipped'
/// (hand-over, truck departs, desktop ship) so the serial state changes in the same transaction.
/// Covers both outbound modes: serials picked by scan (PickTaskLineSerials, Status Picked/Packed) and
/// serials scanned at the pack station (SerialNumbers.CurrentCartonId -> carton of the order's pack task).
/// Index path: Shipments (Id | LoadId) -> PickTasks IX_PickTasks_SalesOrder -> PickTaskLines (PickTaskId)
/// -> PK_PickTaskLineSerials; PackTasks (SalesOrderId) -> UX_Cartons_PackTask_Seq -> IX_SerialNumbers_Carton.
/// </summary>
public static class SerialShipSql
{
    /// <param name="shipments">SELECT returning (SalesOrderId, ShipmentId, ShipmentNumber) of the shipments just shipped.</param>
    public static string For(string shipments) => @"
IF OBJECT_ID('tempdb..#shipSo') IS NOT NULL DROP TABLE #shipSo;
IF OBJECT_ID('tempdb..#shipSn') IS NOT NULL DROP TABLE #shipSn;
CREATE TABLE #shipSo (SalesOrderId UNIQUEIDENTIFIER NOT NULL PRIMARY KEY, ShipmentId UNIQUEIDENTIFIER NOT NULL, ShipmentNumber VARCHAR(50) NULL);
INSERT #shipSo (SalesOrderId, ShipmentId, ShipmentNumber) " + shipments + @";
CREATE TABLE #shipSn (SerialId UNIQUEIDENTIFIER NOT NULL PRIMARY KEY, CycleNo INT NOT NULL, FromStatus VARCHAR(12) NOT NULL,
                      ShipmentId UNIQUEIDENTIFIER NOT NULL, ShipmentNumber VARCHAR(50) NULL);
INSERT #shipSn (SerialId, CycleNo, FromStatus, ShipmentId, ShipmentNumber)
SELECT SerialId, CycleNo, FromStatus, ShipmentId, ShipmentNumber FROM (
    SELECT sn.Id AS SerialId, sn.CycleNo, sn.Status AS FromStatus, x.ShipmentId, x.ShipmentNumber,
           ROW_NUMBER() OVER (PARTITION BY sn.Id ORDER BY (SELECT 0)) AS rn
    FROM (
        SELECT ps.SerialId, so.ShipmentId, so.ShipmentNumber
        FROM #shipSo so
        JOIN outbound.PickTasks t ON t.SalesOrderId = so.SalesOrderId AND t.Status <> 'Cancelled'
        JOIN outbound.PickTaskLines tl ON tl.PickTaskId = t.Id
        JOIN outbound.PickTaskLineSerials ps ON ps.PickTaskLineId = tl.Id AND ps.Status IN ('Picked','Packed')
        UNION ALL
        SELECT s.Id, so.ShipmentId, so.ShipmentNumber
        FROM #shipSo so
        JOIN outbound.PackTasks pk ON pk.SalesOrderId = so.SalesOrderId
        JOIN outbound.Cartons c ON c.PackTaskId = pk.Id
        JOIN inventory.SerialNumbers s ON s.CurrentCartonId = c.Id
    ) x
    JOIN inventory.SerialNumbers sn ON sn.Id = x.SerialId AND sn.Status IN ('Picked','Packed')
) q WHERE rn = 1;
UPDATE sn SET Status = 'Shipped', CurrentLocationId = NULL, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @u, Version = sn.Version + 1
FROM inventory.SerialNumbers sn JOIN #shipSn d ON d.SerialId = sn.Id;
UPDATE ps SET Status = 'Shipped'
FROM outbound.PickTaskLineSerials ps JOIN #shipSn d ON d.SerialId = ps.SerialId AND d.CycleNo = ps.CycleNo
WHERE ps.Status IN ('Picked','Packed');
INSERT inventory.SerialMovements (SerialId, CycleNo, Action, FromStatus, ToStatus, RefType, RefId, RefNumber, UserId)
SELECT d.SerialId, d.CycleNo, 'Ship', d.FromStatus, 'Shipped', 'Shipment', d.ShipmentId, d.ShipmentNumber, @u FROM #shipSn d;
DROP TABLE #shipSn; DROP TABLE #shipSo;";
}
