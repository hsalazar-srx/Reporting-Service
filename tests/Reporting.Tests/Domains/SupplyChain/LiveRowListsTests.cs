using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// The PPW planned-buy and open-PO-action lists: role scoping (a buyer sees their own codes), filters, sort, paging,
/// notes joined from the store, and MOVEX being down. The rules that pick the rows are tested on their own.
/// </summary>
public sealed class LiveRowListsTests : LineEntryTestBase
{
    private static readonly DateOnly Today = new(2026, 11, 24);

    private sealed class FakeMovex : IPlannedBuySource, IPoActionSource
    {
        public List<PlannedBuy> Buys { get; } = [];
        public List<PlannedBuyDemand> Demand { get; } = [];
        public List<PoAction> Actions { get; } = [];
        public bool Down { get; set; }
        public List<DateOnly> Cutoffs { get; } = [];
        public List<bool> Refreshes { get; } = [];

        public Task<PlannedBuySnapshot> GetAsync(string? company, string division, DateOnly releaseBefore, bool refresh = false,
            CancellationToken cancellationToken = default)
        {
            Cutoffs.Add(releaseBefore);
            Refreshes.Add(refresh);
            if (Down) throw new TimeoutException("MOVEX did not answer.");
            return Task.FromResult(new PlannedBuySnapshot(Buys, Demand));
        }

        Task<IReadOnlyList<PoAction>> IPoActionSource.GetAsync(string? company, string division, bool refresh,
            CancellationToken cancellationToken)
        {
            Refreshes.Add(refresh);
            if (Down) throw new TimeoutException("MOVEX did not answer.");
            return Task.FromResult<IReadOnlyList<PoAction>>(Actions);
        }
    }

    private readonly FakeMovex _movex = new();

    private static PlannedBuysOptions Options() => new PlannedBuysOptions
    {
        WindowDays = new() { ["D"] = 14 },
        LongWindowDays = 730,
        LongWindowCustomers = [new LongWindowCustomer { Name = "Long A", ItemGroups = ["1001"] }],
    }.Validated();

    private sealed class FixedClock(DateTime local) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(local, DateTimeKind.Utc));
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static FixedClock TodayClock() => new(Today.ToDateTime(new TimeOnly(9, 0)));

    private PlannedBuysService PlannedBuys() =>
        new(Store, _movex, Options(), "100", NullLogger<PlannedBuysService>.Instance, TodayClock());

    private PoActionsService PoActions() => new(Store, _movex, "100", NullLogger<PoActionsService>.Instance);

    private void Buy(string item, int inDays, string buyer = OwnBuyer, string supplier = "SUP01") =>
        _movex.Buys.Add(PlannedBuyRulesTestData.Buy(item, Today.AddDays(inDays), buyer: buyer) with { Supplier = supplier });

    private void Action(string po, string code = PoActionCode.Defer, string buyer = OwnBuyer, DateOnly? newRequired = null) =>
        _movex.Actions.Add(PoActionTestData.Action(po, newRequired: newRequired, code: code, buyer: buyer));

    // ---- planned buys ---------------------------------------------------------------------------

    [Fact]
    public async Task PlannedBuys_ABuyerSeesOnlyTheirOwnCodes_AManagerSeesAll()
    {
        Buy("A", 1);
        Buy("B", 2, buyer: OtherBuyer);

        (await PlannedBuys().GetAsync(Buyer(), new PlannedBuyQuery(Division))).Rows.Select(r => r.Row.Buy.Item)
            .Should().Equal("A");
        (await PlannedBuys().GetAsync(Manager(), new PlannedBuyQuery(Division))).Total.Should().Be(2);
    }

    [Fact]
    public async Task PlannedBuys_AsksMovexUpToTheLongWindow_WhenLongWindowCustomersAreConfigured()
    {
        await PlannedBuys().GetAsync(Manager(), new PlannedBuyQuery(Division));

        _movex.Cutoffs.Should().Equal(Today.AddDays(730));
    }

    [Fact]
    public async Task PlannedBuys_DueWithinWindowOnly_GivesStargilesPlainView()
    {
        Buy("A", 3);
        Buy("B", 400);
        _movex.Demand.Add(new PlannedBuyDemand("D01", "B", null, "1001", "LONG A PTY LTD"));

        var all = await PlannedBuys().GetAsync(Manager(), new PlannedBuyQuery(Division));
        var plain = await PlannedBuys().GetAsync(Manager(), new PlannedBuyQuery(Division, WithinWindowOnly: true));

        all.Rows.Select(r => r.Row.Buy.Item).Should().Equal("A", "B");
        plain.Rows.Select(r => r.Row.Buy.Item).Should().Equal("A");
    }

    [Fact]
    public async Task PlannedBuys_SearchLooksInItemSupplierMpnAndCustomers()
    {
        Buy("A", 1, supplier: "MOUSER");
        Buy("B", 2);
        _movex.Demand.Add(new PlannedBuyDemand("D01", "B", "5555", null, "ACME PTY LTD"));

        (await PlannedBuys().GetAsync(Manager(), new PlannedBuyQuery(Division, Search: "mouser"))).Rows
            .Select(r => r.Row.Buy.Item).Should().Equal("A");
        (await PlannedBuys().GetAsync(Manager(), new PlannedBuyQuery(Division, Search: "acme"))).Rows
            .Select(r => r.Row.Buy.Item).Should().Equal("B");
        (await PlannedBuys().GetAsync(Manager(), new PlannedBuyQuery(Division, Search: "MPN-A"))).Total.Should().Be(1);
    }

    [Fact]
    public async Task PlannedBuys_CarryTheirNotes_AndCanBeFilteredByCategory()
    {
        Buy("A", 1);
        Buy("B", 2);
        Service().Update(Manager(), Division, PlannedBuyKey.For("D01", "B"), new EntryUpdate(Category: "Expediting"),
            new LineState(OwnBuyer, false, null));

        var all = await PlannedBuys().GetAsync(Manager(), new PlannedBuyQuery(Division));
        var expediting = await PlannedBuys().GetAsync(Manager(), new PlannedBuyQuery(Division, Category: "expediting"));

        all.Rows.Single(r => r.Row.Buy.Item == "B").Entry.Category.Should().Be("Expediting");
        all.Rows.Single(r => r.Row.Buy.Item == "A").Entry.Category.Should().BeNull();
        expediting.Rows.Select(r => r.Row.Buy.Item).Should().Equal("B");
    }

    [Fact]
    public async Task PlannedBuys_All_ReturnsEveryVisibleBuy_IgnoringThePageSize()
    {
        Buy("A", 1);
        Buy("B", 2);
        Buy("C", 3);
        Buy("D", 4, buyer: OtherBuyer);

        var result = await PlannedBuys().GetAsync(Buyer(), new PlannedBuyQuery(Division, PageSize: 1, Page: 3, All: true));

        result.Rows.Select(r => r.Row.Buy.Item).Should().Equal("A", "B", "C");
        result.Total.Should().Be(3);
    }

    [Fact]
    public async Task PlannedBuys_SortAndPage()
    {
        Buy("C", 1, supplier: "S1");
        Buy("A", 2, supplier: "S3");
        Buy("B", 3, supplier: "S2");

        var page = await PlannedBuys().GetAsync(Manager(),
            new PlannedBuyQuery(Division, Sort: PlannedBuySort.Item, Page: 2, PageSize: 2));

        page.Total.Should().Be(3);
        page.Rows.Select(r => r.Row.Buy.Item).Should().Equal("C");
        (await PlannedBuys().GetAsync(Manager(), new PlannedBuyQuery(Division, Sort: PlannedBuySort.Supplier, Descending: true)))
            .Rows.Select(r => r.Row.Buy.Item).Should().Equal("A", "B", "C");
    }

    [Fact]
    public async Task PlannedBuys_WhenMovexIsDown_NoRows_AndSaySo()
    {
        Buy("A", 1);
        _movex.Down = true;

        var result = await PlannedBuys().GetAsync(Manager(), new PlannedBuyQuery(Division));

        result.LiveAvailable.Should().BeFalse();
        result.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task PlannedBuys_ADivisionWithNoWindow_IsNotConfigured()
    {
        var result = await PlannedBuys().GetAsync(Manager(), new PlannedBuyQuery("X"));

        result.DivisionConfigured.Should().BeFalse();
        _movex.Cutoffs.Should().BeEmpty();
    }

    [Fact]
    public async Task PlannedBuys_FindLine_GivesTheBuyerOfAVisibleBuy_OrNull()
    {
        Buy("A", 1);
        Buy("Z", 4000);   // outside every window

        (await PlannedBuys().FindLineAsync(Division, PlannedBuyKey.For("D01", "A")))!.Buyer.Should().Be(OwnBuyer);
        (await PlannedBuys().FindLineAsync(Division, PlannedBuyKey.For("D01", "Z"))).Should().BeNull();
        (await PlannedBuys().FindLineAsync(Division, "PO|5306540.1.0")).Should().BeNull();
    }

    // ---- open PO actions ------------------------------------------------------------------------

    [Fact]
    public async Task PoActions_OneRowPerPoLine_ScopedByRole()
    {
        Action("5300001", newRequired: new DateOnly(2026, 12, 2));
        Action("5300001", newRequired: new DateOnly(2026, 12, 1));
        Action("5300002", buyer: OtherBuyer);

        var mine = await PoActions().GetAsync(Buyer(), new PoActionQuery(Division));

        var row = mine.Rows.Should().ContainSingle().Subject.Row;
        row.Action.NewRequiredDate.Should().Be(new DateOnly(2026, 12, 1));
        row.OtherMrpEntries.Should().Be(1);
        (await PoActions().GetAsync(Manager(), new PoActionQuery(Division))).Total.Should().Be(2);
    }

    [Fact]
    public async Task PoActions_FilterByOneOrMoreActions()
    {
        Action("5300001", PoActionCode.Defer);
        Action("5300002", PoActionCode.Confirm);
        Action("5300003", PoActionCode.NoteNoAction);

        var result = await PoActions().GetAsync(Manager(),
            new PoActionQuery(Division, Actions: [PoActionCode.Defer, "confirm"]));

        result.Rows.Select(r => r.Row.Action.Ref.Po).Should().Equal("5300001", "5300002");
    }

    [Fact]
    public async Task PoActions_SearchCategoryAndNotes()
    {
        Action("5300001");
        Action("5300002");
        Service().Update(Manager(), Division, PoActionKey.For(new PoLineRef("5300002", 1, 0)),
            new EntryUpdate(Category: "In-Transit", Details: "Shipped 20 Nov"), new LineState(OwnBuyer, false, null));

        (await PoActions().GetAsync(Manager(), new PoActionQuery(Division, Search: "5300002"))).Total.Should().Be(1);
        var transit = await PoActions().GetAsync(Manager(), new PoActionQuery(Division, Category: "In-Transit"));
        transit.Rows.Single().Entry.Details.Should().Be("Shipped 20 Nov");
    }

    [Fact]
    public async Task PoActions_SearchFindsTheSupplierName()
    {
        _movex.Actions.Add(PoActionTestData.Action("5300001") with { SupplierName = "MOUSER ELECTRONICS" });
        Action("5300002");

        (await PoActions().GetAsync(Manager(), new PoActionQuery(Division, Search: "mouser"))).Rows
            .Select(r => r.Row.Action.Ref.Po).Should().Equal("5300001");
    }

    [Fact]
    public async Task PoActions_All_ReturnsEveryVisibleLine_IgnoringThePageSize()
    {
        foreach (var po in new[] { "5300001", "5300002", "5300003" }) Action(po);
        Action("5300004", buyer: OtherBuyer);

        var result = await PoActions().GetAsync(Buyer(), new PoActionQuery(Division, PageSize: 1, Page: 2, All: true));

        result.Rows.Select(r => r.Row.Action.Ref.Po).Should().Equal("5300001", "5300002", "5300003");
        result.Total.Should().Be(3);
    }

    [Fact]
    public async Task PoActions_SortByNewRequiredDate_EmptyDatesLast()
    {
        Action("5300001", newRequired: null);
        Action("5300002", newRequired: new DateOnly(2026, 12, 9));
        Action("5300003", newRequired: new DateOnly(2026, 12, 1));

        var result = await PoActions().GetAsync(Manager(), new PoActionQuery(Division, Sort: PoActionSort.NewRequired));

        result.Rows.Select(r => r.Row.Action.Ref.Po).Should().Equal("5300003", "5300002", "5300001");
    }

    [Fact]
    public async Task PoActions_WhenMovexIsDown_NoRows_AndSaySo()
    {
        Action("5300001");
        _movex.Down = true;

        (await PoActions().GetAsync(Manager(), new PoActionQuery(Division))).LiveAvailable.Should().BeFalse();
    }

    [Fact]
    public async Task PoActions_Refresh_IsPassedToMovex()
    {
        await PoActions().GetAsync(Manager(), new PoActionQuery(Division), refresh: true);

        _movex.Refreshes.Should().Equal(true);
    }

    [Fact]
    public async Task PoActions_ByPoLine_GivesTheActionOfEachRequestedLine_ForMergingOntoMspRows()
    {
        Action("5300001", PoActionCode.Cancel);
        Action("5300002");

        var found = await PoActions().ByPoLineAsync(Division, [new PoLineRef("5300001", 1, 0), new PoLineRef("9999999", 1, 0)]);

        found.Should().ContainSingle().Which.Value.Action.ActionCode.Should().Be(PoActionCode.Cancel);
    }

    [Fact]
    public async Task PoActions_FindLine_GivesTheBuyer_OrNull()
    {
        Action("5300001");

        (await PoActions().FindLineAsync(Division, "PO|5300001.1.0"))!.Buyer.Should().Be(OwnBuyer);
        (await PoActions().FindLineAsync(Division, "PO|5300009.1.0")).Should().BeNull();
    }
}
