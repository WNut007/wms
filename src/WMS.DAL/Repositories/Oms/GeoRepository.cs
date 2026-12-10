using System.Data;
using Dapper;

namespace WMS.DAL.Repositories.Oms;

internal sealed class GeoRepository : IGeoRepository
{
    private const string Select = @"
        SELECT pc.PostalCode,
               s.Id AS SubDistrictId, s.Code AS SubDistrictCode, s.NameTh AS SubDistrictTh, s.NameEn AS SubDistrictEn,
               d.Id AS DistrictId, d.NameTh AS DistrictTh, d.NameEn AS DistrictEn,
               p.Id AS ProvinceId, p.NameTh AS ProvinceTh, p.NameEn AS ProvinceEn
        FROM master.GeoPostalCodes pc
        JOIN master.GeoSubDistricts s ON s.Id = pc.SubDistrictId
        JOIN master.GeoDistricts d    ON d.Id = s.DistrictId
        JOIN master.GeoProvinces p    ON p.Id = d.ProvinceId";

    private readonly IDbConnection _db;

    public GeoRepository(IDbConnection db) => _db = db;

    // UX_GeoPostalCodes_Code_SubDistrict leads with PostalCode: one seek.
    public async Task<IReadOnlyList<GeoPostalMatch>> FindByPostalCodeAsync(string postalCode, CancellationToken ct = default) =>
        (await _db.QueryAsync<GeoPostalMatch>(new CommandDefinition(
            Select + " WHERE pc.PostalCode = @postalCode ORDER BY d.NameTh, s.NameTh",
            new { postalCode }, cancellationToken: ct))).AsList();

    public Task<GeoPostalMatch?> GetBySubDistrictAsync(string postalCode, Guid subDistrictId, CancellationToken ct = default) =>
        _db.QuerySingleOrDefaultAsync<GeoPostalMatch?>(new CommandDefinition(
            Select + " WHERE pc.PostalCode = @postalCode AND pc.SubDistrictId = @subDistrictId",
            new { postalCode, subDistrictId }, cancellationToken: ct));
}
