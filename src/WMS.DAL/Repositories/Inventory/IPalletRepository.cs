namespace WMS.DAL.Repositories.Inventory;

// Tenant-scoped writes against inventory.Pallets. Today the only
// primitive is GetOrCreate; lifecycle mutations (Empty / Damaged /
// Retired) come with the pallet-management chunk.
public interface IPalletRepository
{
    // Returns the existing Pallet.Id for palletNumber; creates the row
    // first if it doesn't exist. Idempotent and race-safe — the repo
    // serialises concurrent callers via MERGE WITH (HOLDLOCK) on the
    // unique PalletNumber index.
    Task<Guid> GetOrCreateAsync(
        string palletNumber,
        Guid? userId,
        CancellationToken ct = default,
        // Phase 1b: used only when the LPN is created here.
        string lpnType = "Pallet",
        Guid? ownerId = null,
        Guid? locationId = null);

    // ---- Phase 1b: LPN ----

    // New LPN with a generated number per type: Pallet PLT-000001, Carton CTN-, Tote TOT-, Inner INN-.
    Task<LpnCreated> CreateAsync(LpnCreateRequest request, Guid? userId, CancellationToken ct = default);

    // Active / Hold / Damaged / Retired. Hold (or Damaged) on an LPN or its parent keeps
    // everything on it out of allocation. Reason is stored on the LPN and in the change log.
    Task<bool> SetStatusAsync(Guid palletId, string status, string? reason, Guid? userId, CancellationToken ct = default);

    // Nest an LPN into a parent (carton onto pallet) or take it out (parent null).
    Task SetParentAsync(Guid palletId, Guid? parentPalletId, Guid? userId, CancellationToken ct = default);

    Task<LpnRow?> GetByNumberAsync(string number, CancellationToken ct = default);
}

public static class LpnTypes
{
    public const string Pallet = "Pallet", Carton = "Carton", Tote = "Tote", Inner = "Inner";
    public static readonly string[] All = { Pallet, Carton, Tote, Inner };
    public static string Prefix(string type) => type switch
    {
        Pallet => "PLT", Carton => "CTN", Tote => "TOT", Inner => "INN",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown LPN type."),
    };
}

public sealed record LpnCreateRequest(string LpnType, Guid? OwnerId = null, Guid? WarehouseId = null,
    Guid? LocationId = null, Guid? ParentPalletId = null, string? SourceType = null, Guid? SourceId = null);

public sealed record LpnCreated(Guid Id, string Number);

public sealed record LpnRow(Guid Id, string PalletNumber, string LpnType, string Status, string? StatusReason,
    Guid? ParentPalletId, Guid? LocationId, Guid? WarehouseId, Guid? OwnerId);
