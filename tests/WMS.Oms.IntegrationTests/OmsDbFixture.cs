using System.Data;
using Dapper;
using FluentMigrator.Runner;
using FluentMigrator.Runner.Initialization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using WMS.Common.Multitenancy;
using WMS.DAL.Repositories.Oms;
using WMS.Migrate.Migrations.Tenant;
using Xunit;

namespace WMS.Oms.IntegrationTests;

// Skips the test when OMS_TEST_SQL is not set, so a plain `dotnet test` on a
// machine without SQL Server stays green.
public sealed class SqlFactAttribute : FactAttribute
{
    public SqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(OmsDbFixture.EnvVar)))
            Skip = $"Set {OmsDbFixture.EnvVar} to a SQL Server connection string to run OMS integration tests.";
    }
}

[CollectionDefinition("oms-db")]
public sealed class OmsDbCollection : ICollectionFixture<OmsDbFixture> { }

// One throw-away tenant database per test run: created, migrated with the
// Tenant-tagged FluentMigrator migrations (same as WMS.Migrate), seeded with
// two Owners that share a product, then dropped.
public sealed class OmsDbFixture : IDisposable
{
    public const string EnvVar = "OMS_TEST_SQL";
    public static readonly Guid TenantId = Guid.Parse("0E5D0000-0000-0000-0000-000000000001");

    public string? ConnectionString { get; }
    public string DatabaseName { get; } = "WMS_OmsTest_" + Guid.NewGuid().ToString("N")[..8];
    public Guid OwnerA { get; private set; }
    public Guid OwnerB { get; private set; }
    public Guid ProductId { get; private set; }
    public Guid SubDistrictId { get; private set; }
    public IOmsRepositoryFactory Repos { get; }
    public ITenantConnectionFactory TenantConnections { get; }

    private readonly string? _server;

    public OmsDbFixture()
    {
        _server = Environment.GetEnvironmentVariable(EnvVar);
        TenantConnections = new Connections(this);
        Repos = new OmsRepositoryFactory(TenantConnections);
        if (string.IsNullOrWhiteSpace(_server)) return;

        using (var c = new SqlConnection(_server))
            c.Execute($"CREATE DATABASE [{DatabaseName}]");
        ConnectionString = new SqlConnectionStringBuilder(_server) { InitialCatalog = DatabaseName }.ConnectionString;

        var services = new ServiceCollection()
            .AddFluentMigratorCore()
            .ConfigureRunner(rb => rb.AddSqlServer().WithGlobalConnectionString(ConnectionString)
                .ScanIn(typeof(Migration_20261210_020_SeedOmsFunctions).Assembly).For.Migrations())
            .Configure<RunnerOptions>(o => o.Tags = new[] { "Tenant" })
            .BuildServiceProvider(false);
        try
        {
            using (var scope = services.CreateScope())
                scope.ServiceProvider.GetRequiredService<IMigrationRunner>().MigrateUp();
            Seed();
        }
        catch
        {
            Dispose();   // xUnit does not dispose a fixture whose constructor threw
            throw;
        }
    }

    public IDbConnection Open() => new SqlConnection(ConnectionString);

    // Migration 040: every product has one Storer + a Pack Key. Test products use the shared
    // base-only key of their unit (PK-EA is always created by the migration).
    public static void InsertProduct(IDbConnection c, Guid id, string code, Guid ownerId, string name = "สินค้าทดสอบ",
        string uomCode = "EA", string? categoryCode = null) =>
        c.Execute(@"DECLARE @uom UNIQUEIDENTIFIER = (SELECT Id FROM master.UnitsOfMeasure WHERE Code = @uomCode);
                    DECLARE @pk UNIQUEIDENTIFIER = (SELECT Id FROM master.PackKeys WHERE Code = 'PK-' + @uomCode);
                    IF @pk IS NULL
                    BEGIN
                        SET @pk = NEWID();
                        INSERT master.PackKeys (Id, Code, Name, BaseUomId) VALUES (@pk, 'PK-' + @uomCode, @uomCode, @uom);
                        INSERT master.PackKeyLevels (PackKeyId, LevelNo, LevelType, UomId, QtyPerBase) VALUES (@pk, 1, 'Piece', @uom, 1);
                    END
                    INSERT master.Products (Id, Code, Name, CategoryId, BaseUomId, Status, OwnerId, PackKeyId)
                    SELECT @id, @code, @name,
                           (SELECT TOP 1 Id FROM master.ProductCategories WHERE @categoryCode IS NULL OR Code = @categoryCode ORDER BY CASE WHEN Code = 'TEST' THEN 0 ELSE 1 END),
                           @uom, 'Active', @ownerId, @pk;",
            new { id, code, ownerId, name, uomCode, categoryCode });

    // A product of this owner (TEST-001 belongs to OwnerA; any other owner gets its own
    // product the first time it asks). Used where a test used to link TEST-001 to a new owner.
    public (Guid Id, string Code) ProductFor(Guid ownerId)
    {
        if (ownerId == OwnerA) return (ProductId, "TEST-001");
        lock (_products)
        {
            if (_products.TryGetValue(ownerId, out var known)) return known;
            var p = (Guid.NewGuid(), "T-" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant());
            using var c = Open();
            InsertProduct(c, p.Item1, p.Item2, ownerId);
            _products[ownerId] = p;
            return p;
        }
    }
    private readonly Dictionary<Guid, (Guid, string)> _products = new();

    // For setup batches that create the owner themselves: reserve the owner's product id/code
    // now and let the batch insert it with OwnerProductSql (params @product, @pcode, @owner).
    public (Guid Id, string Code) ReserveProduct(Guid ownerId)
    {
        lock (_products)
        {
            var p = (Guid.NewGuid(), "T-" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant());
            _products[ownerId] = p;
            return p;
        }
    }

    public const string OwnerProductSql = @"
                    INSERT master.Products (Id, Code, Name, CategoryId, BaseUomId, Status, OwnerId, PackKeyId)
                    SELECT @product, @pcode, N'สินค้าทดสอบ', (SELECT TOP 1 Id FROM master.ProductCategories WHERE Code = 'TEST'),
                           (SELECT Id FROM master.UnitsOfMeasure WHERE Code = 'EA'), 'Active', @owner,
                           (SELECT Id FROM master.PackKeys WHERE Code = 'PK-EA');";

    private void Seed()
    {
        using var c = Open();
        OwnerA = c.ExecuteScalar<Guid>("SELECT TOP 1 Id FROM master.Owners WHERE Code = 'SELF'");
        OwnerB = Guid.NewGuid();
        c.Execute("INSERT master.Owners (Id, Code, Name, OwnerType) VALUES (@OwnerB, 'TEST-B', N'Owner B', 'Customer3PL')", new { OwnerB });
        // A fresh tenant DB has no demo products (those seeds only run for DEMO).
        ProductId = Guid.NewGuid();
        c.Execute("INSERT master.ProductCategories (Id, Code, Name) VALUES (NEWID(), 'TEST', N'Test');");
        InsertProduct(c, ProductId, "TEST-001", OwnerA, "สินค้าทดสอบ");
        c.Execute(@"INSERT master.ProductBarcodes (ProductId, Barcode, BarcodeType, IsPrimary, IsActive, Note, CreatedAt)
                    VALUES (@ProductId, 'A-SKU-1', 'Customer', 0, 1, N'owner sku', SYSUTCDATETIME())", new { ProductId });
        SubDistrictId = c.ExecuteScalar<Guid>("SELECT TOP 1 SubDistrictId FROM master.GeoPostalCodes WHERE PostalCode = '50200'");
    }

    public void Dispose()
    {
        if (ConnectionString is null) return;
        SqlConnection.ClearAllPools();
        using var c = new SqlConnection(_server);
        c.Execute($"ALTER DATABASE [{DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{DatabaseName}]");
    }

    private sealed class Connections : ITenantConnectionFactory
    {
        private readonly OmsDbFixture _f;
        public Connections(OmsDbFixture f) => _f = f;
        public IDbConnection CreateConnection(Guid tenantId)
        {
            if (tenantId != TenantId) throw new InvalidOperationException("Unknown tenant in test.");
            return _f.Open();
        }
    }
}
