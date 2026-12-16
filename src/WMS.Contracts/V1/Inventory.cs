namespace WMS.Contracts.V1;

/// <summary>
/// Stock per Storer + SKU + warehouse (+ lot when <c>byLot=true</c>), in base units.
/// available = onHand - allocated - onHold (never below 0).
/// onHold = stock in quarantine / returns zones or blocked locations.
/// </summary>
public sealed record BalanceDto(
    string Owner, string Sku, string Warehouse, string? Lot, DateOnly? ExpiryDate,
    decimal OnHand, decimal Allocated, decimal OnHold, decimal Available, string BaseUom, DateTime? LastMovementAt);
