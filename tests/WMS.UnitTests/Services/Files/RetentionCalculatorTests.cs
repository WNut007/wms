using WMS.BLL.Services.Files;
using WMS.Common.Multitenancy;

namespace WMS.UnitTests.Services.Files;

public class RetentionCalculatorTests
{
    private static readonly FileClassInfo Video = FileClasses.Get(FileClasses.PackVideo);
    private static readonly FileClassInfo Accounting = FileClasses.Get(FileClasses.AccountingDoc);

    [Fact]
    public void Resolve_NoRows_UsesCatalogDefault()
    {
        var r = RetentionCalculator.Resolve(Video, null, null);
        Assert.Equal(new RetentionDays(14, 180), r);
    }

    [Fact]
    public void Resolve_OwnerBeatsTenantDefault()
    {
        var r = RetentionCalculator.Resolve(Video, new RetentionDays(14, 180), new RetentionDays(7, 90));
        Assert.Equal(new RetentionDays(7, 90), r);
    }

    [Fact]
    public void Resolve_TenantDefaultBeatsCatalog()
    {
        var r = RetentionCalculator.Resolve(Video, new RetentionDays(30, 365), null);
        Assert.Equal(new RetentionDays(30, 365), r);
    }

    [Fact]
    public void Resolve_LegalMinimumAlwaysApplies()
    {
        var r = RetentionCalculator.Resolve(Accounting, null, new RetentionDays(30, 100));
        Assert.Equal(Accounting.MinKeepDays, r.DeleteAfterDays);
    }

    [Fact]
    public void Resolve_ColdAfterDelete_DropsColdMove()
    {
        var r = RetentionCalculator.Resolve(Video, null, new RetentionDays(30, 20));
        Assert.Null(r.ColdAfterDays);
        Assert.Equal(20, r.DeleteAfterDays);
    }

    [Fact]
    public void Dates_NullDays_MeanKeepForever()
    {
        var at = new DateTime(2026, 12, 1, 3, 0, 0, DateTimeKind.Utc);
        var (cold, until) = RetentionCalculator.Dates(at, new RetentionDays(null, null));
        Assert.Null(cold);
        Assert.Null(until);
        var (c2, u2) = RetentionCalculator.Dates(at, new RetentionDays(14, 180));
        Assert.Equal(at.AddDays(14), c2);
        Assert.Equal(at.AddDays(180), u2);
    }

    [Theory]
    [InlineData(0, 10, "1–36,500")]
    [InlineData(30, 10, "ไม่น้อยกว่า")]
    [InlineData(null, 0, "1–36,500")]
    public void Validate_RejectsBadInput(int? cold, int? delete, string expected)
    {
        Assert.Contains(expected, RetentionCalculator.Validate(Video, cold, delete));
    }

    [Fact]
    public void Validate_AccountingBelowLegalMinimum_Rejected()
    {
        Assert.Contains("ตามกฎหมาย", RetentionCalculator.Validate(Accounting, 365, 400));
        Assert.Null(RetentionCalculator.Validate(Accounting, 365, null));
    }

    [Fact]
    public void Validate_Ok_ReturnsNull() => Assert.Null(RetentionCalculator.Validate(Video, 14, 180));
}

public class FileClassesTests
{
    [Theory]
    [InlineData("PackVideo", "PackTask", "PackVideo")]
    [InlineData("Label", "Parcel", "ShippingLabel")]
    [InlineData("Document", "Parcel", "ShippingLabel")]
    [InlineData("Photo", "ReturnReceiptLine", "ReturnPhoto")]
    [InlineData("Specification", "Product", "Attachment")]
    [InlineData(null, "Product", "Attachment")]
    public void FromCategory_MapsLegacyCategories(string? category, string entityType, string expected) =>
        Assert.Equal(expected, FileClasses.FromCategory(category, entityType));

    [Fact]
    public void AllClasses_HaveUniqueNames_AndThaiLabels()
    {
        Assert.Equal(FileClasses.All.Count, FileClasses.All.Select(c => c.Name).Distinct().Count());
        Assert.All(FileClasses.All, c => Assert.False(string.IsNullOrWhiteSpace(c.LabelTh)));
    }

    [Fact]
    public void IsLicensed_GatesByModule()
    {
        Assert.True(FileClasses.IsLicensed(FileClasses.Get(FileClasses.PackVideo), new TenantModules(true, false)));
        Assert.False(FileClasses.IsLicensed(FileClasses.Get(FileClasses.PackVideo), new TenantModules(false, true)));
        Assert.True(FileClasses.IsLicensed(FileClasses.Get(FileClasses.ReturnPhoto), new TenantModules(false, true)));
    }
}

public class FileStoreKeyTests
{
    [Fact]
    public void BuildKey_OwnerDateWarehouseLayout()
    {
        var t = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var o = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var f = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var key = FileStore.BuildKey(t, "PackVideo", o, new DateTime(2026, 12, 5), "WH-DM01", f, ".webm");
        Assert.Equal($"{t:N}/PackVideo/{o:N}/2026/12/05/WH-DM01_{f:N}.webm", key);
    }

    [Fact]
    public void BuildKey_NoOwner_SharedFolder_AndSanitisedWarehouse()
    {
        var t = Guid.NewGuid();
        var f = Guid.NewGuid();
        var key = FileStore.BuildKey(t, "Attachment", null, new DateTime(2026, 1, 2), "../x y", f, ".pdf");
        Assert.Equal($"{t:N}/Attachment/_shared/2026/01/02/xy_{f:N}.pdf", key);
    }
}
