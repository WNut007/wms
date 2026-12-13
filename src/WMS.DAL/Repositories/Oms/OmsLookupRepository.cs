using System.Data;
using Dapper;
using WMS.DAL.Common;

namespace WMS.DAL.Repositories.Oms;

internal sealed class OmsLookupRepository : IOmsLookupRepository
{
    private readonly IDbConnection _db;

    public OmsLookupRepository(IDbConnection db) => _db = db;

    public async Task<IReadOnlyList<LookupItem>> GetActiveOwnersAsync(CancellationToken ct = default) =>
        (await _db.QueryAsync<LookupItem>(new CommandDefinition(
            "SELECT Id, Code, Name FROM master.Owners WHERE IsActive = 1 ORDER BY Name",
            cancellationToken: ct))).AsList();

    public async Task<IReadOnlyList<OwnerPickerRow>> GetOwnerPickerAsync(CancellationToken ct = default) =>
        (await _db.QueryAsync<OwnerPickerRow>(new CommandDefinition(
            @"SELECT o.Id, o.Code, o.Name, o.OwnerType,
                     (SELECT COUNT(*) FROM oms.Shops s WHERE s.OwnerId = o.Id) AS ShopCount,
                     STUFF((SELECT DISTINCT N' · ' + c.Name
                            FROM oms.Shops s JOIN master.Channels c ON c.Id = s.ChannelId
                            WHERE s.OwnerId = o.Id
                            FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 3, '') AS Channels,
                     (SELECT COUNT(*) FROM oms.ChannelOrders co
                      WHERE co.OwnerId = o.Id
                        AND co.Status IN ('Received', 'OnHold', 'CancelRequested', 'ReturnRequested')) AS PendingOrders
              FROM master.Owners o
              WHERE o.IsActive = 1
              ORDER BY o.Name",
            cancellationToken: ct))).AsList();

    public Task<LookupItem?> GetOwnerAsync(Guid ownerId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<LookupItem?>(new CommandDefinition(
            "SELECT Id, Code, Name FROM master.Owners WHERE Id = @ownerId AND IsActive = 1",
            new { ownerId }, cancellationToken: ct));

    public async Task<IReadOnlyList<ShopOption>> GetShopsAsync(Guid ownerId, CancellationToken ct = default) =>
        (await _db.QueryAsync<ShopOption>(new CommandDefinition(
            @"SELECT s.Id, s.OwnerId, s.ShopCode, s.ShopName, c.Code AS ChannelCode, c.Name AS ChannelName, s.Status
              FROM oms.Shops s
              JOIN master.Channels c ON c.Id = s.ChannelId
              WHERE s.OwnerId = @ownerId
              ORDER BY c.DisplayOrder, s.ShopName",
            new { ownerId }, cancellationToken: ct))).AsList();

    public async Task<IReadOnlyList<LookupItem>> GetChannelsAsync(CancellationToken ct = default) =>
        (await _db.QueryAsync<LookupItem>(new CommandDefinition(
            "SELECT Id, Code, Name FROM master.Channels WHERE IsActive = 1 ORDER BY DisplayOrder, Code",
            cancellationToken: ct))).AsList();
}
