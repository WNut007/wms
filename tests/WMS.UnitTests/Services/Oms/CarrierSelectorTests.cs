using WMS.BLL.Services.Oms.Carriers;
using WMS.DAL.Repositories.Oms;
using Xunit;

namespace WMS.UnitTests.Services.Oms;

// Which carrier account a parcel goes with: Owner rules first, then shared rules,
// by priority; then the Owner's default, then the shared default. COD needs a COD account.
public class CarrierSelectorTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();

    private static CarrierAccountRow Acc(string name, Guid? owner = null, bool cod = false, bool def = false, bool active = true) => new()
    {
        Id = Guid.NewGuid(), AccountName = name, OwnerId = owner, CodEnabled = cod, CodRemitTo = cod ? "Operator" : "None",
        IsDefault = def, IsActive = active,
    };

    private static CarrierRuleRow Rule(CarrierAccountRow a, int prio, Guid? owner = null, string? province = null,
        decimal? wFrom = null, decimal? wTo = null, bool? cod = null, string? zipFrom = null, string? zipTo = null) => new()
    {
        Id = Guid.NewGuid(), CarrierAccountId = a.Id, Priority = prio, OwnerId = owner, Province = province,
        WeightFromKg = wFrom, WeightToKg = wTo, IsCod = cod, PostalCodeFrom = zipFrom, PostalCodeTo = zipTo, IsActive = true,
    };

    private static CarrierSelector.Parcel P(string? province = "กรุงเทพมหานคร", string? zip = "10110", decimal? kg = 1, bool cod = false) =>
        new(Owner, province, zip, kg, cod);

    [Fact]
    public void NoRules_UsesOwnerDefault_BeforeSharedDefault()
    {
        var shared = Acc("shared", def: true);
        var mine = Acc("mine", Owner, def: true);
        Assert.Same(mine, CarrierSelector.Pick(P(), Array.Empty<CarrierRuleRow>(), new[] { shared, mine }));
        Assert.Same(shared, CarrierSelector.Pick(P(), Array.Empty<CarrierRuleRow>(), new[] { shared }));
    }

    [Fact]
    public void OwnerRule_BeatsSharedRule_EvenWithWorsePriority()
    {
        var a = Acc("a"); var b = Acc("b");
        var rules = new[] { Rule(a, 1), Rule(b, 50, Owner) };
        Assert.Same(b, CarrierSelector.Pick(P(), rules, new[] { a, b }));
    }

    [Fact]
    public void Province_PrefixMatch_AndWeightUpperBoundExclusive()
    {
        var bkk = Acc("bkk"); var heavy = Acc("heavy"); var def = Acc("def", def: true);
        var rules = new[] { Rule(bkk, 1, province: "กรุงเทพ", wTo: 5), Rule(heavy, 2, wFrom: 5) };
        var accounts = new[] { bkk, heavy, def };
        Assert.Same(bkk, CarrierSelector.Pick(P(kg: 4.99m), rules, accounts));
        Assert.Same(heavy, CarrierSelector.Pick(P(kg: 5m), rules, accounts));
        Assert.Same(heavy, CarrierSelector.Pick(P(province: "จ.เชียงใหม่", kg: 7), rules, accounts));
        Assert.Same(def, CarrierSelector.Pick(P(province: "เชียงใหม่", kg: 1), rules, accounts));
        Assert.Same(def, CarrierSelector.Pick(P(kg: null), rules, accounts));   // weight rules need a weight
    }

    [Fact]
    public void PostalRange()
    {
        var south = Acc("south"); var def = Acc("def", def: true);
        var rules = new[] { Rule(south, 1, zipFrom: "80000", zipTo: "96999") };
        Assert.Same(south, CarrierSelector.Pick(P(zip: "90110"), rules, new[] { south, def }));
        Assert.Same(def, CarrierSelector.Pick(P(zip: "50200"), rules, new[] { south, def }));
        Assert.Same(def, CarrierSelector.Pick(P(zip: null), rules, new[] { south, def }));
    }

    [Fact]
    public void Cod_SkipsAccountsWithoutCod_IncludingDefault()
    {
        var noCod = Acc("nocod", def: true); var cod = Acc("cod", cod: true);
        Assert.Null(CarrierSelector.Pick(P(cod: true), Array.Empty<CarrierRuleRow>(), new[] { noCod }));
        var rules = new[] { Rule(noCod, 1), Rule(cod, 2) };
        Assert.Same(cod, CarrierSelector.Pick(P(cod: true), rules, new[] { noCod, cod }));
        Assert.Same(noCod, CarrierSelector.Pick(P(cod: false), rules, new[] { noCod, cod }));
    }

    [Fact]
    public void IgnoresOtherOwnersAndInactive()
    {
        var theirs = Acc("theirs", Other, def: true); var off = Acc("off", Owner, def: true, active: false);
        var rules = new[] { Rule(theirs, 1, Other) };
        Assert.Null(CarrierSelector.Pick(P(), rules, new[] { theirs, off }));
    }
}
