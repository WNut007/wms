using WMS.DAL.Repositories.Outbound.PackStation;

namespace WMS.BLL.Services.Outbound.PackStation;

// Who / where a pack action comes from. Station + session are optional (desk without a registered station).
public sealed record PackContext(Guid TenantId, Guid? UserId, Guid WarehouseId, Guid? StationId, Guid? SessionId, string? DeviceId);

// Outcome of one action, shown in the feedback banner. Kind drives the client:
//   ok, order, error, needCarton, needSerial, needBox, needWeight, short, serialShipped, cartonView, orderClosed, voided.
public sealed record PackFeedback(
    bool Ok,
    string Kind,
    string Message,
    Guid? ProductId = null,
    string? ProductCode = null,
    decimal? Quantity = null,
    SerialRow? Serial = null,
    Guid? PrintCartonId = null,
    bool PrintManifest = false,
    bool PrintCaseMark = false)
{
    public static PackFeedback Error(string message, string kind = "error") => new(false, kind, message);
}

// Everything the pack screen shows, returned by every action so the client never asks twice.
public sealed class PackScreenState
{
    public PackOrderHeader? Order { get; init; }
    public IReadOnlyList<PackLineRow> Lines { get; init; } = Array.Empty<PackLineRow>();
    public CartonRow? Carton { get; init; }
    public IReadOnlyList<CartonItemRow> Items { get; init; } = Array.Empty<CartonItemRow>();
    public int CartonCount { get; init; }
    public int OpenCartonCount { get; init; }
    public decimal PackedPieces { get; init; }
    public decimal TotalPieces { get; init; }
    public IReadOnlyList<ScanLogRow> Log { get; init; } = Array.Empty<ScanLogRow>();
    public IReadOnlyList<BoxOptionRow> Boxes { get; init; } = Array.Empty<BoxOptionRow>();
    public PackSettingsRow Settings { get; init; } = new();
    public PackFeedback Feedback { get; init; } = new(true, "idle", "");
    public bool IsComplete => Lines.Count > 0 && Lines.All(l => l.Remaining <= 0);
}

// Parsed scan text: "5*885123" = qty 5, "-885123" = remove one.
public sealed record ParsedScan(string Value, decimal Quantity, bool Remove)
{
    public static ParsedScan Parse(string raw)
    {
        var v = (raw ?? "").Trim();
        var remove = false;
        if (v.StartsWith('-') && v.Length > 1) { remove = true; v = v[1..].Trim(); }
        decimal qty = 1;
        var star = v.IndexOf('*');
        if (star > 0 && decimal.TryParse(v[..star], System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture, out var q) && q > 0 && q <= 100000)
        {
            qty = q;
            v = v[(star + 1)..].Trim();
        }
        return new ParsedScan(v, qty, remove);
    }
}

// Serial reactivation: why a serial that already left comes back.
public static class SerialReactivateKinds
{
    public const string CustomerReturn = "CustomerReturn";   // -> InStock, cycle + 1
    public const string RepairClaim = "RepairClaim";         // -> Quarantine, cycle + 1
    public const string DataFix = "DataFix";                 // -> InStock, needs INVENTORY.SERIAL_REACTIVATE
    public static readonly string[] All = { CustomerReturn, RepairClaim, DataFix };
}
