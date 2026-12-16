namespace WMS.DAL.Repositories.Outbound.PackStation;

// Read projections for the scan-to-pack station. Classes (not positional records) so Dapper maps by
// column name and the SQL can evolve without breaking ctor order (see feedback_dapper_record_binding).

public sealed class PackTaskRef
{
    public Guid PackTaskId { get; set; }
    public string PackNumber { get; set; } = "";
    public string Status { get; set; } = "";
    public Guid SalesOrderId { get; set; }
    public string SoNumber { get; set; } = "";
    public string SoStatus { get; set; } = "";
    public Guid WarehouseId { get; set; }
}

public sealed class SalesOrderRef
{
    public Guid SalesOrderId { get; set; }
    public string SoNumber { get; set; } = "";
    public string Status { get; set; } = "";
    public Guid WarehouseId { get; set; }
}

public sealed class PackOrderHeader
{
    public Guid PackTaskId { get; set; }
    public string PackNumber { get; set; } = "";
    public string Status { get; set; } = "";
    public Guid SalesOrderId { get; set; }
    public string SoNumber { get; set; } = "";
    public Guid WarehouseId { get; set; }
    public Guid OwnerId { get; set; }
    public string OwnerCode { get; set; } = "";
    public string OwnerName { get; set; } = "";
    public string CustomerName { get; set; } = "";
    public string? ExternalOrderNumber { get; set; }
    public string? ChannelCode { get; set; }
    public string? ChannelName { get; set; }
    public string? ShopName { get; set; }
    public string? RecipientName { get; set; }
    public string? Province { get; set; }
    public string? CarrierName { get; set; }
    public DateTime? ShipByDeadline { get; set; }
    public decimal CodAmount { get; set; }
}

public sealed class PackLineRow
{
    public Guid Id { get; set; }
    public int LineNumber { get; set; }
    public Guid ProductId { get; set; }
    public Guid OwnerId { get; set; }
    public Guid UomId { get; set; }
    public string ProductCode { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string? Barcode { get; set; }
    public string UomCode { get; set; } = "";
    public string TrackingMethod { get; set; } = "None";
    public decimal PickedQuantity { get; set; }
    public decimal PackedSoFar { get; set; }
    public decimal Remaining => PickedQuantity - PackedSoFar;
}

public sealed class CartonRow
{
    public Guid Id { get; set; }
    public string CartonNumber { get; set; } = "";
    public int Seq { get; set; }
    public string Status { get; set; } = "";
    public decimal Pieces { get; set; }
    public Guid? BoxTypeId { get; set; }
    public string? BoxCode { get; set; }
    public string? BoxName { get; set; }
    public decimal? WeightKg { get; set; }
    public int PrintCount { get; set; }
    public Guid PackTaskId { get; set; }
    public Guid? OwnerId { get; set; }
    public DateTime? ClosedAt { get; set; }
    public string? ClosedByName { get; set; }
}

public sealed class CartonItemRow
{
    public Guid Id { get; set; }
    public Guid PackTaskLineId { get; set; }
    public Guid ProductId { get; set; }
    public string ProductCode { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string? ProductNameEn { get; set; }
    public string DocLanguage { get; set; } = "th";   // Storer setting, for printed manifests
    public string UomCode { get; set; } = "";
    public decimal Quantity { get; set; }
    public DateTime LastScanAt { get; set; }
    public string? Serials { get; set; }   // comma separated, newest last
}

public sealed class ScanLogRow
{
    public long Id { get; set; }
    public string Action { get; set; } = "";
    public string? RawValue { get; set; }
    public string Result { get; set; } = "";
    public string? Reason { get; set; }
    public decimal? Quantity { get; set; }
    public string? CartonNumber { get; set; }
    public string? UserName { get; set; }
    public DateTime At { get; set; }
}

public sealed class BoxOptionRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Barcode { get; set; }
    public decimal? InternalLengthCm { get; set; }
    public decimal? InternalWidthCm { get; set; }
    public decimal? InternalHeightCm { get; set; }
    public decimal? EmptyWeightKg { get; set; }
    public decimal? MaxLoadKg { get; set; }
    public decimal? UnitCost { get; set; }
    public bool IsShared { get; set; }
    public Guid? OwnerId { get; set; }
    public bool IsActive { get; set; }
    public int? Hotkey { get; set; }
    public int SortOrder { get; set; }
    public string? ChargeMode { get; set; }
    public bool Allowed { get; set; }
}

public sealed class ResolvedProduct
{
    public Guid ProductId { get; set; }
    public string ProductCode { get; set; } = "";
    public string TrackingMethod { get; set; } = "None";
    public string MatchedBy { get; set; } = "";   // OwnerBarcode | OwnerSku | Barcode | Code
}

public sealed class SerialRow
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public Guid ProductId { get; set; }
    public string ProductCode { get; set; } = "";
    public string SerialNo { get; set; } = "";
    public string Status { get; set; } = "";
    public int CycleNo { get; set; }
    public Guid? CurrentCartonId { get; set; }
    public string? CurrentCartonNumber { get; set; }
}

public sealed class SerialMovementRow
{
    public long Id { get; set; }
    public int CycleNo { get; set; }
    public string Action { get; set; } = "";
    public string? FromStatus { get; set; }
    public string ToStatus { get; set; } = "";
    public string? RefType { get; set; }
    public string? RefNumber { get; set; }
    public string? Reason { get; set; }
    public string? UserName { get; set; }
    public DateTime At { get; set; }
}

public sealed class PackSettingsRow
{
    public Guid? OwnerId { get; set; }
    public string ProofMode { get; set; } = "None";
    public bool ProofRequired { get; set; }
    public bool RecordAudio { get; set; }
    public int RetentionDays { get; set; } = 10;
    public bool AutoPrintManifest { get; set; } = true;
    public bool AutoPrintCaseMark { get; set; } = true;
    public bool RequireWeight { get; set; }
    public bool IsOverride { get; set; }
}

public sealed class PackStationRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string? Name { get; set; }
    public bool HasScale { get; set; }
    public bool HasWebcam { get; set; }
    public bool HasPrinter { get; set; }
    public string? ManifestPrinter { get; set; }
    public string? LabelPrinter { get; set; }
    public Guid? LiveSessionId { get; set; }
    public Guid? LiveUserId { get; set; }
    public string? LiveUserName { get; set; }
}

/// <summary>Pack station as edited on the station setup page (all stations, active or not).</summary>
public sealed class StationSetupRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string? Name { get; set; }
    public bool HasScale { get; set; }
    public bool HasWebcam { get; set; }
    public bool HasPrinter { get; set; }
    public string? LabelPrinter { get; set; }
    public string? ManifestPrinter { get; set; }
    public string? ScaleDevice { get; set; }
    public string? CameraDevice { get; set; }
    public bool IsActive { get; set; } = true;
    public string? LiveUserName { get; set; }
}

public sealed class OwnerRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
}

public sealed record ScanEventEntry(
    Guid? PackTaskId, Guid? CartonId, Guid? StationSessionId, Guid? OwnerId,
    string Action, string? RawValue, Guid? ProductId, decimal? Quantity,
    string Result, string? Reason, Guid? UserId, string? DeviceId, Guid? CorrelationId);
