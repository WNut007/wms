using Dapper;
using WMS.Common.Auth;
using WMS.DAL.Repositories.Security;
using Xunit;

namespace WMS.Oms.IntegrationTests;

// Checks for the changes made when the owner accepted the Part C3 / ADMIN
// recommendations: ADMIN sees every active function, and each shop gets one
// placeholder customer for sales-order headers.
[Collection("oms-db")]
public sealed class PartC3Tests
{
    private static readonly Guid T = OmsDbFixture.TenantId;
    private readonly OmsDbFixture _db;

    public PartC3Tests(OmsDbFixture db) => _db = db;

    private Guid NewUser(string roleCode)
    {
        using var c = _db.Open();
        var id = Guid.NewGuid();
        c.Execute(
            @"INSERT INTO security.Users (Id, Email, PasswordHash, FullName, IsActive, CreatedAt)
              VALUES (@id, @email, 'x', @role, 1, SYSUTCDATETIME());
              INSERT INTO security.UserRoles (UserId, RoleId, CreatedAt)
              SELECT @id, r.Id, SYSUTCDATETIME() FROM security.Roles r WHERE r.Code = @role;",
            new { id, email = $"{id:N}@test.local", role = roleCode });
        return id;
    }

    [SqlFact]
    public async Task Admin_GetsEveryActiveFunction_OtherRolesOnlyTheirGrants()
    {
        using (var c = _db.Open())
            c.Execute(@"IF NOT EXISTS (SELECT 1 FROM security.Functions WHERE Code = 'TEST.NEWFN')
                        INSERT INTO security.Functions (Id, Code, Name, Module, DisplayOrder, IsActive, CreatedAt)
                        VALUES (NEWID(), 'TEST.NEWFN', N'Test', 'Test', 1, 1, SYSUTCDATETIME());
                        IF NOT EXISTS (SELECT 1 FROM security.Functions WHERE Code = 'TEST.OFF')
                        INSERT INTO security.Functions (Id, Code, Name, Module, DisplayOrder, IsActive, CreatedAt)
                        VALUES (NEWID(), 'TEST.OFF', N'Test off', 'Test', 2, 0, SYSUTCDATETIME());");

        var factory = new PermissionRepositoryFactory(_db.TenantConnections);
        var admin = await factory.For(T).GetForUserAsync(NewUser("ADMIN"));
        var picker = await factory.For(T).GetForUserAsync(NewUser("PICKER"));

        foreach (var fn in new[] { "TEST.NEWFN", "REPORTS.VIEW", "OMS.ORDERS" })
            foreach (var a in new[] { PermissionAction.View, PermissionAction.Add, PermissionAction.Edit,
                                      PermissionAction.Delete, PermissionAction.Approve })
                Assert.Contains(new UserPermission(fn, a), admin);
        Assert.DoesNotContain(admin, p => p.FunctionCode == "TEST.OFF");
        Assert.Equal(admin.Count, admin.Distinct().Count());

        Assert.DoesNotContain(picker, p => p.FunctionCode == "TEST.NEWFN");
    }

    [SqlFact]
    public async Task OffPlatformShop_GetsOnePlaceholderCustomer()
    {
        var shops = _db.Repos.Shops(T);
        var first = await shops.EnsureOffPlatformShopAsync(_db.OwnerB, "MANUAL", null);
        var again = await shops.EnsureOffPlatformShopAsync(_db.OwnerB, "MANUAL", null);

        Assert.NotNull(first.DefaultCustomerId);
        Assert.Equal(first.DefaultCustomerId, again.DefaultCustomerId);
        Assert.Equal(first.DefaultCustomerId, await shops.EnsureDefaultCustomerAsync(_db.OwnerB, first.Id, null));

        using var c = _db.Open();
        var cust = c.QuerySingle<(string Code, string Name, string CustomerType)>(
            "SELECT Code, Name, CustomerType FROM master.Customers WHERE Id = @id", new { id = first.DefaultCustomerId });
        Assert.StartsWith("OMS-", cust.Code);
        Assert.Equal(first.ShopName, cust.Name);
        Assert.Equal("B2C", cust.CustomerType);

        // Another owner's id cannot attach a customer to this shop.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => shops.EnsureDefaultCustomerAsync(_db.OwnerA, first.Id, null));
    }
}
