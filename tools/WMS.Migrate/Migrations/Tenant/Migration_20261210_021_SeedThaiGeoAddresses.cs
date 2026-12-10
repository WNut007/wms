using System.Reflection;
using System.Text;
using FluentMigrator;

namespace WMS.Migrate.Migrations.Tenant;

// OMS module: Thai address reference data for the postal-code-first cascade
// (master.GeoProvinces / GeoDistricts / GeoSubDistricts / GeoPostalCodes).
//
// Source : https://github.com/kongvut/thai-province-data, api/latest/{province,district,sub_district}.json
//          at commit 5c6c1085ab91656d502fe2b3295152f2f6cbee0c (2026-12-09).
// Licence: MIT, Copyright (c) 2025 Kongvut Sangkla. Full text ships next to the data in
//          Seeds/Tenant/Geo/LICENSE-thai-province-data.txt.
// Shape  : flattened to Seeds/Tenant/Geo/th_geo.csv (pipe separated, one row per sub-district,
//          rows with deleted_at dropped): 77 provinces, 928 districts, 7,436 sub-districts.
//          Codes are the official DOPA codes: province = first 2 digits of the district code,
//          district = 4 digits, sub-district = 6 digits. Region = the dataset's geography id
//          mapped to North / Central / Northeast / West / East / South.
//
// Idempotent: rows already present (by Code, or by PostalCode + SubDistrict) are skipped.
[Migration(20261210021L)]
[Tags("Tenant")]
public class Migration_20261210_021_SeedThaiGeoAddresses : MigrationBase
{
    private const string ResourceSuffix = "Seeds.Tenant.Geo.th_geo.csv";
    private const int BatchSize = 900;

    public override void Up()
    {
        var rows = ReadRows();

        var provinces = rows.GroupBy(r => r.ProvinceCode).Select(g => g.First()).ToList();
        foreach (var batch in provinces.Chunk(BatchSize))
        {
            Execute.Sql(
                "INSERT INTO [master].[GeoProvinces] ([Code], [NameTh], [NameEn], [Region])\n" +
                "SELECT v.Code, v.NameTh, v.NameEn, NULLIF(v.Region, '') FROM (VALUES\n" +
                string.Join(",\n", batch.Select(r =>
                    $"({S(r.ProvinceCode)}, {N(r.ProvinceTh)}, {N(r.ProvinceEn)}, {S(r.Region)})")) +
                "\n) AS v(Code, NameTh, NameEn, Region)\n" +
                "WHERE NOT EXISTS (SELECT 1 FROM [master].[GeoProvinces] p WHERE p.[Code] = v.Code);");
        }

        var districts = rows.GroupBy(r => r.DistrictCode).Select(g => g.First()).ToList();
        foreach (var batch in districts.Chunk(BatchSize))
        {
            Execute.Sql(
                "INSERT INTO [master].[GeoDistricts] ([ProvinceId], [Code], [NameTh], [NameEn])\n" +
                "SELECT p.Id, v.Code, v.NameTh, v.NameEn FROM (VALUES\n" +
                string.Join(",\n", batch.Select(r =>
                    $"({S(r.ProvinceCode)}, {S(r.DistrictCode)}, {N(r.DistrictTh)}, {N(r.DistrictEn)})")) +
                "\n) AS v(ProvinceCode, Code, NameTh, NameEn)\n" +
                "JOIN [master].[GeoProvinces] p ON p.[Code] = v.ProvinceCode\n" +
                "WHERE NOT EXISTS (SELECT 1 FROM [master].[GeoDistricts] d WHERE d.[Code] = v.Code);");
        }

        foreach (var batch in rows.Chunk(BatchSize))
        {
            Execute.Sql(
                "INSERT INTO [master].[GeoSubDistricts] ([DistrictId], [Code], [NameTh], [NameEn])\n" +
                "SELECT d.Id, v.Code, v.NameTh, v.NameEn FROM (VALUES\n" +
                string.Join(",\n", batch.Select(r =>
                    $"({S(r.DistrictCode)}, {S(r.SubDistrictCode)}, {N(r.SubDistrictTh)}, {N(r.SubDistrictEn)})")) +
                "\n) AS v(DistrictCode, Code, NameTh, NameEn)\n" +
                "JOIN [master].[GeoDistricts] d ON d.[Code] = v.DistrictCode\n" +
                "WHERE NOT EXISTS (SELECT 1 FROM [master].[GeoSubDistricts] s WHERE s.[Code] = v.Code);");
        }

        foreach (var batch in rows.Where(r => r.PostalCode.Length == 5).Chunk(BatchSize))
        {
            Execute.Sql(
                "INSERT INTO [master].[GeoPostalCodes] ([PostalCode], [SubDistrictId])\n" +
                "SELECT v.PostalCode, s.Id FROM (VALUES\n" +
                string.Join(",\n", batch.Select(r => $"({S(r.PostalCode)}, {S(r.SubDistrictCode)})")) +
                "\n) AS v(PostalCode, SubDistrictCode)\n" +
                "JOIN [master].[GeoSubDistricts] s ON s.[Code] = v.SubDistrictCode\n" +
                "WHERE NOT EXISTS (SELECT 1 FROM [master].[GeoPostalCodes] pc\n" +
                "                  WHERE pc.[PostalCode] = v.PostalCode AND pc.[SubDistrictId] = s.Id);");
        }
    }

    public override void Down()
    {
        // Reference data only. Orders keep their text copy of the address, but the FK columns
        // on oms.ChannelOrders point here, so clear those links first.
        Execute.Sql(@"IF OBJECT_ID(N'oms.ChannelOrders', N'U') IS NOT NULL
    UPDATE [oms].[ChannelOrders] SET [SubDistrictId] = NULL, [DistrictId] = NULL, [ProvinceId] = NULL
    WHERE [SubDistrictId] IS NOT NULL OR [DistrictId] IS NOT NULL OR [ProvinceId] IS NOT NULL;");
        Execute.Sql(@"DELETE FROM [master].[GeoPostalCodes];");
        Execute.Sql(@"DELETE FROM [master].[GeoSubDistricts];");
        Execute.Sql(@"DELETE FROM [master].[GeoDistricts];");
        Execute.Sql(@"DELETE FROM [master].[GeoProvinces];");
    }

    private static string S(string v) => "'" + v.Replace("'", "''") + "'";
    private static string N(string v) => "N'" + v.Replace("'", "''") + "'";

    internal sealed record GeoRow(
        string ProvinceCode, string ProvinceTh, string ProvinceEn, string Region,
        string DistrictCode, string DistrictTh, string DistrictEn,
        string SubDistrictCode, string SubDistrictTh, string SubDistrictEn, string PostalCode);

    internal static List<GeoRow> ReadRows()
    {
        var asm = typeof(Migration_20261210_021_SeedThaiGeoAddresses).Assembly;
        var name = asm.GetManifestResourceNames().Single(n => n.EndsWith(ResourceSuffix, StringComparison.Ordinal));
        using var stream = asm.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var list = new List<GeoRow>(8000);
        reader.ReadLine(); // header
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0) continue;
            var c = line.Split('|');
            if (c.Length != 11) throw new InvalidDataException($"th_geo.csv: expected 11 columns, got {c.Length}: {line}");
            list.Add(new GeoRow(c[0], c[1], c[2], c[3], c[4], c[5], c[6], c[7], c[8], c[9], c[10]));
        }
        return list;
    }
}
