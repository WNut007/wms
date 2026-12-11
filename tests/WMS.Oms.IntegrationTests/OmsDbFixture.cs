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
    public WMS.DAL.Repositories.Billing.IBillingRepositoryFactory BillingRepos { get; }
    public ITenantConnectionFactory TenantConnections { get; }

    private readonly string? _server;

    public OmsDbFixture()
    {
        _server = Environment.GetEnvironmentVariable(EnvVar);
        TenantConnections = new Connections(this);
        Repos = new OmsRepositoryFactory(TenantConnections);
        BillingRepos = new WMS.DAL.Repositories.Billing.BillingRepositoryFactory(TenantConnections);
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

    private void Seed()
    {
        using var c = Open();
        OwnerA = c.ExecuteScalar<Guid>("SELECT TOP 1 Id FROM master.Owners WHERE Code = 'SELF'");
        OwnerB = Guid.NewGuid();
        c.Execute("INSERT master.Owners (Id, Code, Name, OwnerType) VALUES (@OwnerB, 'TEST-B', N'Owner B', 'Customer3PL')", new { OwnerB });
        // A fresh tenant DB has no demo products (those seeds only run for DEMO).
        ProductId = Guid.NewGuid();
        c.Execute(@"DECLARE @cat UNIQUEIDENTIFIER = NEWID();
                    INSERT master.ProductCategories (Id, Code, Name) VALUES (@cat, 'TEST', N'Test');
                    INSERT master.Products (Id, Code, Name, CategoryId, BaseUomId, Status)
                    SELECT @ProductId, 'TEST-001', N'สินค้าทดสอบ', @cat, Id, 'Active' FROM master.UnitsOfMeasure WHERE Code = 'EA';",
            new { ProductId });
        c.Execute(@"INSERT master.ProductOwners (Id, ProductId, OwnerId, OwnerSku, IsPreferred, IsActive, EffectiveFrom, CreatedAt)
                    VALUES (NEWID(), @ProductId, @OwnerA, 'A-SKU-1', 1, 1, '2026-01-01', SYSUTCDATETIME()),
                           (NEWID(), @ProductId, @OwnerB, 'B-SKU-1', 0, 1, '2026-01-01', SYSUTCDATETIME())",
            new { ProductId, OwnerA, OwnerB });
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
