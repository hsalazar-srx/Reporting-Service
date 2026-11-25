using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// Which planned buys the Workbench shows, and for whom (purchasing, 2026-11-18):
///  - release date before today + the division's window (D 14 days, as Stargile's PPW);
///  - or before today + 2 years when an open MO of a long-window customer uses the item in that warehouse;
///  - a shared component (long-window customer and others) takes the long window and lists every customer.
/// </summary>
public sealed class PlannedBuyRulesTests
{
    private static readonly DateOnly Today = new(2026, 11, 19);

    private static PlannedBuysOptions Options() => new PlannedBuysOptions
    {
        WindowDays = new() { ["D"] = 14, ["L"] = 7 },
        LongWindowDays = 730,
        LongWindowCustomers =
        [
            new LongWindowCustomer { Name = "Long A", CustomerNumbers = ["1001"], ItemGroups = ["1001"] },
        ],
    }.Validated();

    private static PlannedBuy Buy(string item, DateOnly? release, string warehouse = "D01", long plan = 1, string buyer = "BUYER1") =>
        PlannedBuyRulesTestData.Buy(item, release, warehouse, plan, buyer);

    private static PlannedBuyDemand Demand(string item, string? customer, string? itemGroup, string label, string warehouse = "D01") =>
        new(warehouse, item, customer, itemGroup, label);

    private static IReadOnlyList<PlannedBuyRow> Rows(PlannedBuy[] buys, PlannedBuyDemand[] demand, string division = "D") =>
        PlannedBuyRules.Rows(new PlannedBuySnapshot(buys, demand), Options(), division, Today);

    [Fact]
    public void ABuyReleasingInsideTheWindow_IsShown_AndMarkedAsWithinIt()
    {
        var rows = Rows([Buy("A", Today.AddDays(13))], []);

        rows.Should().ContainSingle().Which.WithinWindow.Should().BeTrue();
    }

    [Fact]
    public void ABuyReleasingOnTheLastDayOfTheWindow_IsNotShown_BecauseStargileComparesBefore()
    {
        // 07-ppw-all-buyers.sql:75: PORELD < today + 14 days.
        Rows([Buy("A", Today.AddDays(14))], []).Should().BeEmpty();
    }

    [Fact]
    public void AnOverdueBuy_IsShown_BecauseThereIsNoFromDate()
    {
        Rows([Buy("A", Today.AddDays(-30))], []).Should().ContainSingle();
    }

    [Fact]
    public void ABuyWithNoReleaseDate_IsShown_AsStargileWouldForAZeroDate()
    {
        Rows([Buy("A", null)], []).Should().ContainSingle();
    }

    [Fact]
    public void DivisionL_UsesItsOwnSevenDayWindow()
    {
        var buys = new[] { Buy("A", Today.AddDays(6), "L01"), Buy("B", Today.AddDays(7), "L01") };

        Rows(buys, [], "L").Select(r => r.Buy.Item).Should().Equal("A");
    }

    [Fact]
    public void ALaterBuy_ForALongWindowCustomerByCustomerNumber_IsShown_NotWithinTheWindow()
    {
        var rows = Rows([Buy("A", Today.AddDays(400))], [Demand("A", "1001", null, "LONG A PTY LTD AUD A/C")]);

        var row = rows.Should().ContainSingle().Subject;
        row.WithinWindow.Should().BeFalse();
        row.LongWindowCustomer.Should().Be("Long A");
    }

    [Fact]
    public void ALaterBuy_ForALongWindowCustomerByItemGroup_IsShown()
    {
        // An MO without a customer order is named by its product's item group, as MSP does.
        Rows([Buy("A", Today.AddDays(400))], [Demand("A", null, "1001", "LONG A PTY LTD")]).Should().ContainSingle();
    }

    [Fact]
    public void ALaterBuy_ForAnotherCustomer_IsNotShown()
    {
        Rows([Buy("A", Today.AddDays(400))], [Demand("A", "5555", null, "OTHER PTY LTD")]).Should().BeEmpty();
    }

    [Fact]
    public void ABuyBeyondTheLongWindow_IsNotShown_EvenForALongWindowCustomer()
    {
        Rows([Buy("A", Today.AddDays(730))], [Demand("A", "1001", null, "LONG A")]).Should().BeEmpty();
    }

    [Fact]
    public void ASharedComponent_TakesTheLongWindow_AndListsEveryCustomer()
    {
        var rows = Rows([Buy("A", Today.AddDays(400))],
        [
            Demand("A", "5555", null, "OTHER PTY LTD"),
            Demand("A", null, "1001", "LONG A PTY LTD"),
            Demand("A", "5555", null, "OTHER PTY LTD"),
        ]);

        var row = rows.Should().ContainSingle().Subject;
        row.LongWindowCustomer.Should().Be("Long A");
        row.Customers.Should().Equal("LONG A PTY LTD", "OTHER PTY LTD");
    }

    [Fact]
    public void Demand_CountsOnlyInTheSameWarehouse()
    {
        // A long-window customer's MO in another warehouse does not stretch this warehouse's buy.
        Rows([Buy("A", Today.AddDays(400), "D01")], [Demand("A", "1001", null, "LONG A", warehouse: "D57")])
            .Should().BeEmpty();
    }

    [Fact]
    public void ABuyInsideTheWindow_StillListsItsCustomers()
    {
        var row = Rows([Buy("A", Today.AddDays(3))], [Demand("A", "5555", null, "OTHER PTY LTD")]).Single();

        row.Customers.Should().Equal("OTHER PTY LTD");
        row.LongWindowCustomer.Should().BeNull();
    }

    [Fact]
    public void AnUnconfiguredDivision_ShowsNothing()
    {
        Rows([Buy("A", Today)], [], "X").Should().BeEmpty();
    }

    [Fact]
    public void Rows_AreInReleaseDateOrder_EarliestFirst_ThenWarehouseItemAndPlanOrder()
    {
        var rows = Rows(
        [
            Buy("B", Today.AddDays(5), plan: 2),
            Buy("A", Today.AddDays(5), plan: 3),
            Buy("C", Today.AddDays(1)),
            Buy("A", Today.AddDays(5), plan: 1),
        ], []);

        rows.Select(r => (r.Buy.Item, r.Buy.PlanOrder)).Should().Equal(("C", 1L), ("A", 1L), ("A", 3L), ("B", 2L));
    }

    [Fact]
    public void ReleaseCutoff_IsTheLongWindow_WhenLongWindowCustomersAreConfigured_ElseTheDivisionsWindow()
    {
        PlannedBuyRules.ReleaseCutoff(Options(), "D", Today).Should().Be(Today.AddDays(730));
        PlannedBuyRules.ReleaseCutoff(new PlannedBuysOptions { WindowDays = new() { ["D"] = 14 } }, "D", Today)
            .Should().Be(Today.AddDays(14));
        PlannedBuyRules.ReleaseCutoff(Options(), "X", Today).Should().BeNull();
    }

    [Fact]
    public void Key_IsWarehouseAndItem_SoNotesSurviveMrpRenumberingTheProposal()
    {
        PlannedBuyKey.For("D01", "ITEM-1").Should().Be("PPW|D01|ITEM-1");
        Buy("ITEM-1", Today, plan: 7).Key.Should().Be("PPW|D01|ITEM-1");

        PlannedBuyKey.TryParse("PPW|D01|ITEM|WITH|BARS", out var warehouse, out var item).Should().BeTrue();
        (warehouse, item).Should().Be(("D01", "ITEM|WITH|BARS"));
        PlannedBuyKey.TryParse("9118010|ITEM1|1", out _, out _).Should().BeFalse();
        PlannedBuyKey.TryParse("PPW||ITEM", out _, out _).Should().BeFalse();
    }
}

/// <summary>A planned buy with every column filled with something plausible; tests set what they look at.</summary>
internal static class PlannedBuyRulesTestData
{
    public static PlannedBuy Buy(string item, DateOnly? release, string warehouse = "D01", long plan = 1, string buyer = "BUYER1") =>
        new(Facility: warehouse[..1], Warehouse: warehouse, Item: item, PlanOrder: plan, PlanSub: 0, PlanSub2: 0,
            ActionMessage: "B1", ShortageQty: 10m, PlanDate: release?.AddDays(14), ReleaseDate: release, PlanQty: 100m,
            Status: "10", WarningMessage: null, Supplier: "SUP01", SupplierName: "Supplier One", OurReference: null,
            Currency: "AUD", ItemName: $"{item} name", PurchasePrice: 1.25m, GoodsReceivingMethod: "010",
            AlternatePlanDate: null, CostPrice: 1.10m, ExternalInstruction: null, Mpn: "MPN-" + item, Text: null,
            Division: warehouse[..1], Buyer: buyer);
}
