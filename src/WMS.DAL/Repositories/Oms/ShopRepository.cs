using System.Data;
using Dapper;
using WMS.Domain.Entities.Oms;

namespace WMS.DAL.Repositories.Oms;

internal sealed class ShopRepository : IShopRepository
{
    private const string Columns = @"
        s.Id, s.OwnerId, s.ChannelId, c.Code AS ChannelCode, s.ShopCode, s.ShopName,
        s.ExternalShopId, s.Status, s.DefaultCustomerId, s.CreatedAt, s.UpdatedAt, s.CreatedBy, s.UpdatedBy, s.Version
        FROM oms.Shops s JOIN master.Channels c ON c.Id = s.ChannelId";

    private readonly IDbConnection _db;

    public ShopRepository(IDbConnection db) => _db = db;

    public Task<Shop?> GetAsync(Guid ownerId, Guid shopId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<Shop?>(new CommandDefinition(
            $"SELECT {Columns} WHERE s.Id = @shopId AND s.OwnerId = @ownerId",
            new { ownerId, shopId }, cancellationToken: ct));

    public async Task<Shop> EnsureOffPlatformShopAsync(Guid ownerId, string channelCode, Guid? userId, CancellationToken ct = default)
    {
        if (channelCode is not ("MANUAL" or "IMPORT"))
            throw new ArgumentException("Only MANUAL and IMPORT shops are created on demand.", nameof(channelCode));

        var prefix = channelCode == "MANUAL" ? "MN" : "IM";

        // Insert-if-missing in one statement; UPDLOCK + HOLDLOCK keeps two
        // first-time requests for the same Owner from both inserting.
        await _db.ExecuteAsync(new CommandDefinition(
            @"INSERT INTO oms.Shops (OwnerId, ChannelId, ShopCode, ShopName, Status, OrderSyncEnabled, StockSyncEnabled, CreatedBy)
              SELECT o.Id, c.Id, LEFT(@prefix + '-' + o.Code, 30),
                     LEFT(c.Name + N' · ' + o.Name, 200), 'Active', 0, 0, @userId
              FROM master.Owners o
              CROSS JOIN master.Channels c
              WHERE o.Id = @ownerId AND c.Code = @channelCode
                AND NOT EXISTS (
                    SELECT 1 FROM oms.Shops s WITH (UPDLOCK, HOLDLOCK)
                    WHERE s.OwnerId = o.Id AND s.ChannelId = c.Id);",
            new { ownerId, channelCode, prefix, userId }, cancellationToken: ct));

        var shop = await _db.QuerySingleAsync<Shop>(new CommandDefinition(
            $@"SELECT TOP (1) {Columns}
               WHERE s.OwnerId = @ownerId AND c.Code = @channelCode
               ORDER BY s.CreatedAt",
            new { ownerId, channelCode }, cancellationToken: ct));

        if (shop.DefaultCustomerId is null)
            shop.DefaultCustomerId = await EnsureDefaultCustomerAsync(ownerId, shop.Id, userId, ct);
        return shop;
    }

    public async Task<Guid> EnsureDefaultCustomerAsync(Guid ownerId, Guid shopId, Guid? userId, CancellationToken ct = default)
    {
        // Part C3a: sales orders need a CustomerId, but marketplace buyers must not
        // become master.Customers rows. Each shop gets one placeholder B2C customer;
        // the real buyer stays on oms.ChannelOrders. Code is derived from the shop
        // id so a retry or a concurrent first call finds the same row.
        var code = PlaceholderCustomerCode(shopId);
        var id = await _db.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
            @"SET XACT_ABORT ON;
              BEGIN TRAN;
              INSERT INTO master.Customers (Code, Name, CustomerType, Status, CreatedBy)
              SELECT @code, s.ShopName, 'B2C', 'Active', @userId
              FROM oms.Shops s
              WHERE s.Id = @shopId AND s.OwnerId = @ownerId
                AND NOT EXISTS (SELECT 1 FROM master.Customers c WITH (UPDLOCK, HOLDLOCK)
                                WHERE c.Code = @code);

              UPDATE s SET DefaultCustomerId = c.Id,
                           UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @userId, Version = s.Version + 1
              FROM oms.Shops s
              JOIN master.Customers c ON c.Code = @code
              WHERE s.Id = @shopId AND s.OwnerId = @ownerId AND s.DefaultCustomerId IS NULL;

              SELECT DefaultCustomerId FROM oms.Shops WHERE Id = @shopId AND OwnerId = @ownerId;
              COMMIT;",
            new { ownerId, shopId, code, userId }, cancellationToken: ct));
        return id ?? throw new InvalidOperationException("Shop not found for this owner.");
    }

    // master.Customers.Code is VARCHAR(20): "OMS-" + 16 hex chars of the shop id.
    internal static string PlaceholderCustomerCode(Guid shopId) => "OMS-" + shopId.ToString("N")[..16].ToUpperInvariant();
}
