using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.MspOutput;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// The stored side of the Workbench "rows" list: which lines a role is shown, the filters, the sort and the
/// paging. The MOVEX fields (ETA, PO status) and OK/NG are added on top of this page, not here.
/// </summary>
public sealed class WorkbenchLineQueryTests : IDisposable
{
    private const string Division = "D";
    private static readonly DateTime Now = new(2026, 11, 9, 1, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Monday = new(2026, 11, 9);

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"workbench-query-{Guid.NewGuid():N}.db");
    private readonly WorkbenchStore _store;

    public WorkbenchLineQueryTests()
    {
        _store = new WorkbenchStore(_path);
        _store.EnsureSchema();
        _store.SeedCategories([("Expediting", null), ("Received", null)]);
    }

    public void Dispose()
    {
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }

    private static MspOutputLine Line(string mo, string item, string buyer, Func<MspOutputLine, MspOutputLine>? change = null)
    {
        var line = WorkbenchStoreTests.Component(mo, item) with { Buyer = buyer };
        return change is null ? line : change(line);
    }

    private void Load(params MspOutputLine[] lines) =>
        _store.ApplySnapshot(Division, "MSP-20261109.xlsx", Monday.ToDateTime(new TimeOnly(5, 50)), Monday,
            lines, Now, Now.AddMinutes(1));

    private static LineQuery Everything(Func<LineQuery, LineQuery>? change = null)
    {
        var query = new LineQuery(Division, OwnerCodes: null);
        return change is null ? query : change(query);
    }

    private static List<string> Items(LinePage page) => page.Lines.Select(l => l.Item).ToList();

    private void Edit(string lineKey, SupplyChainCaller caller, EntryUpdate update) =>
        new LineEntryService(_store, OkNgPolicyTests.Rules(), () => Now)
            .Update(caller, Division, lineKey, update).Status.Should().Be(EntryUpdateStatus.Saved);

    private static SupplyChainCaller Manager => new(@"SRXGLOBAL\amanager", SupplyChainRole.Manager, []);
    private static SupplyChainCaller Planner => new(@"SRXGLOBAL\aplanner", SupplyChainRole.Planner, []);

    // ---- What is returned ---------------------------------------------------------------------

    [Fact]
    public void Query_MoHeaderRows_AreNeverReturned()
    {
        Load(WorkbenchStoreTests.Header("9118010"), Line("9118010", "ITEM1", "BUYER1"));

        var page = _store.QueryLines(Everything());

        Items(page).Should().Equal("ITEM1");
        page.Total.Should().Be(1);
    }

    [Fact]
    public void Query_ReturnsTheStoredLineWithItsKeyAndDates()
    {
        Load(Line("9118010", "ITEM1", "BUYER1", l => l with { PoLine = "5305842.1.0", Description = "Resistor" }));

        var line = _store.QueryLines(Everything()).Lines.Single();

        line.LineKey.Should().Be("9118010|ITEM1|1");
        line.MoOrder.Should().Be("9118010");
        line.MoStartDate.Should().Be(new DateOnly(2026, 11, 30));
        line.PoLine.Should().Be("5305842.1.0");
        line.Description.Should().Be("Resistor");
        line.Buyer.Should().Be("BUYER1");
        line.ClosedDate.Should().BeNull();
    }

    [Fact]
    public void Query_ReturnsThePlannedDate_AndNullWhenMspHadNone()
    {
        Load(Line("9118010", "ITEM1", "BUYER1"), Line("9118010", "ITEM2", "BUYER1", l => l with { PlannedDate = null }));

        var lines = _store.QueryLines(Everything() with { Sort = LineSort.Item }).Lines;

        lines.Select(l => l.PlannedDate).Should().Equal(new DateOnly(2027, 1, 15), null);   // 15 Jan 2027 is the test component's
    }

    [Fact]
    public void Query_LineWithNoEntry_HasEmptyEntryFields()
    {
        Load(Line("9118010", "ITEM1", "BUYER1"));

        var entry = _store.QueryLines(Everything()).Lines.Single().Entry;

        entry.Category.Should().BeNull();
        entry.Details.Should().BeNull();
        entry.PlannersNotes.Should().BeNull();
        entry.UpdatedBy.Should().BeNull();
    }

    [Fact]
    public void Query_LineWithAnEntry_CarriesEveryEntryFieldAndWhoWroteIt()
    {
        Load(Line("9118010", "ITEM1", "BUYER1"));
        Edit("9118010|ITEM1|1", Manager, new EntryUpdate(Category: "Expediting", Details: "Chased supplier"));
        Edit("9118010|ITEM1|1", Planner, new EntryUpdate(PlannersNotes: "Keep for the Dec build"));

        var entry = _store.QueryLines(Everything()).Lines.Single().Entry;

        entry.Category.Should().Be("Expediting");
        entry.Details.Should().Be("Chased supplier");
        entry.PlannersNotes.Should().Be("Keep for the Dec build");
        entry.UpdatedBy.Should().Be(@"SRXGLOBAL\aplanner");
    }

    [Fact]
    public void Query_AnotherDivisionsLines_AreNotReturned()
    {
        Load(Line("9118010", "ITEM1", "BUYER1"));

        _store.QueryLines(new LineQuery("L", OwnerCodes: null)).Lines.Should().BeEmpty();
    }

    // ---- Who sees which lines -----------------------------------------------------------------

    [Fact]
    public void Query_OwnerCodesNull_ShowsEveryBuyersLines()
    {
        Load(Line("9118010", "ITEM1", "BUYER1"), Line("9118010", "ITEM2", "BUYER2"));

        Items(_store.QueryLines(Everything())).Should().BeEquivalentTo("ITEM1", "ITEM2");
    }

    [Fact]
    public void Query_OwnerCodes_ShowOnlyThoseBuyersLines_IgnoringCaseAndPadding()
    {
        Load(Line("9118010", "ITEM1", "BUYER1"), Line("9118010", "ITEM2", "BUYER2"), Line("9118010", "ITEM3", "BUYER3"));

        var page = _store.QueryLines(new LineQuery(Division, OwnerCodes: [" buyer1 ", "BUYER3"]));

        Items(page).Should().BeEquivalentTo("ITEM1", "ITEM3");
        page.Total.Should().Be(2);
    }

    [Fact]
    public void Query_NoOwnerCodes_ShowsNothing_NotEverything()
    {
        Load(Line("9118010", "ITEM1", "BUYER1"));

        var page = _store.QueryLines(new LineQuery(Division, OwnerCodes: []));

        page.Lines.Should().BeEmpty();
        page.Total.Should().Be(0);
    }

    [Fact]
    public void Query_BuyerFilterForSomeoneElse_CannotWidenAnOwnersScope()
    {
        Load(Line("9118010", "ITEM1", "BUYER1"), Line("9118010", "ITEM2", "BUYER2"));

        var page = _store.QueryLines(new LineQuery(Division, OwnerCodes: ["BUYER1"], Buyer: "BUYER2"));

        page.Lines.Should().BeEmpty();
    }

    [Fact]
    public void Query_LineWithNoBuyer_IsNotAnyBuyersOwn()
    {
        Load(Line("9118010", "ITEM1", buyer: null!));

        _store.QueryLines(new LineQuery(Division, OwnerCodes: ["BUYER1"])).Lines.Should().BeEmpty();
        _store.QueryLines(Everything()).Lines.Should().HaveCount(1);
    }

    // ---- Lines that have left MSP -------------------------------------------------------------

    [Fact]
    public void Query_LineGoneFromMsp_IsHiddenUnlessAsked()
    {
        Load(Line("9118010", "ITEM1", "BUYER1"), Line("9118010", "ITEM2", "BUYER1"));
        var tuesday = Monday.AddDays(1);
        _store.ApplySnapshot(Division, "MSP-20261110.xlsx", tuesday.ToDateTime(new TimeOnly(5, 50)), tuesday,
            [Line("9118010", "ITEM1", "BUYER1")], Now, Now.AddMinutes(1));

        Items(_store.QueryLines(Everything())).Should().Equal("ITEM1");

        var withGone = _store.QueryLines(Everything(q => q with { IncludeGone = true }));
        Items(withGone).Should().BeEquivalentTo("ITEM1", "ITEM2");
        withGone.Lines.Single(l => l.Item == "ITEM2").ClosedDate.Should().Be(tuesday);
    }

    // ---- Filters ------------------------------------------------------------------------------

    [Fact]
    public void Query_FiltersByBuyer_Type_AndCategory()
    {
        Load(
            Line("9118010", "ITEM1", "BUYER1", l => l with { Type = "Buy" }),
            Line("9118010", "ITEM2", "BUYER2", l => l with { Type = "Buy" }),
            Line("9118010", "ITEM3", "BUYER1", l => l with { Type = "Make" }));
        Edit("9118010|ITEM3|1", Manager, new EntryUpdate(Category: "Received"));

        Items(_store.QueryLines(Everything(q => q with { Buyer = "buyer1" }))).Should().BeEquivalentTo("ITEM1", "ITEM3");
        Items(_store.QueryLines(Everything(q => q with { Type = "Buy" }))).Should().BeEquivalentTo("ITEM1", "ITEM2");
        Items(_store.QueryLines(Everything(q => q with { Category = "received" }))).Should().Equal("ITEM3");
        Items(_store.QueryLines(Everything(q => q with { Buyer = "BUYER1", Type = "Buy" }))).Should().Equal("ITEM1");
    }

    [Fact]
    public void Query_Search_MatchesItemMoDescriptionSupplierCustomerAndPoLine_IgnoringCase()
    {
        Load(
            Line("9118010", "RES-100K", "BUYER1"),
            Line("9118010", "ITEM2", "BUYER1", l => l with { Description = "Capacitor 10uF" }),
            Line("9118010", "ITEM3", "BUYER1", l => l with { Supplier = "ACME ELECTRONICS" }),
            Line("9118010", "ITEM4", "BUYER1", l => l with { PoLine = "5305842.1.0" }),
            Line("9118010", "ITEM5", "BUYER1", l => l with { Customer = "WIDGET CO" }));

        Items(_store.QueryLines(Everything(q => q with { Search = "res-100" }))).Should().Equal("RES-100K");
        Items(_store.QueryLines(Everything(q => q with { Search = "capacitor" }))).Should().Equal("ITEM2");
        Items(_store.QueryLines(Everything(q => q with { Search = "acme" }))).Should().Equal("ITEM3");
        Items(_store.QueryLines(Everything(q => q with { Search = "5305842" }))).Should().Equal("ITEM4");
        Items(_store.QueryLines(Everything(q => q with { Search = "widget" }))).Should().Equal("ITEM5");
        Items(_store.QueryLines(Everything(q => q with { Search = "9118010" }))).Should().HaveCount(5);
    }

    [Fact]
    public void Query_Search_TreatsPercentAndUnderscoreAsPlainCharacters()
    {
        Load(
            Line("9118010", "ITEM_A", "BUYER1"),
            Line("9118010", "ITEMXA", "BUYER1", l => l with { Description = "50% off" }));

        Items(_store.QueryLines(Everything(q => q with { Search = "M_A" }))).Should().Equal("ITEM_A");
        Items(_store.QueryLines(Everything(q => q with { Search = "50%" }))).Should().Equal("ITEMXA");
        _store.QueryLines(Everything(q => q with { Search = "%" })).Total.Should().Be(1);
    }

    [Fact]
    public void Query_BlankSearchOrFilters_AreIgnored()
    {
        Load(Line("9118010", "ITEM1", "BUYER1"));

        _store.QueryLines(Everything(q => q with { Search = "  ", Buyer = " ", Type = "", Category = " " }))
            .Lines.Should().HaveCount(1);
    }

    // ---- Sort and paging ----------------------------------------------------------------------

    [Fact]
    public void Query_SortsByTheChosenColumn_AndDirection()
    {
        Load(
            Line("9118010", "B-ITEM", "BUYER1", l => l with { MoStartDate = new DateOnly(2026, 12, 1) }),
            Line("9118010", "A-ITEM", "BUYER1", l => l with { MoStartDate = new DateOnly(2026, 12, 15) }),
            Line("9118010", "C-ITEM", "BUYER1", l => l with { MoStartDate = new DateOnly(2026, 11, 20) }));

        Items(_store.QueryLines(Everything(q => q with { Sort = LineSort.MoStartDate }))).Should().Equal("C-ITEM", "B-ITEM", "A-ITEM");
        Items(_store.QueryLines(Everything(q => q with { Sort = LineSort.MoStartDate, Descending = true }))).Should().Equal("A-ITEM", "B-ITEM", "C-ITEM");
        Items(_store.QueryLines(Everything(q => q with { Sort = LineSort.Item }))).Should().Equal("A-ITEM", "B-ITEM", "C-ITEM");
    }

    [Fact]
    public void Query_EverySortColumn_IsAcceptedByTheDatabase()
    {
        Load(Line("9118010", "ITEM1", "BUYER1"));

        foreach (var sort in Enum.GetValues<LineSort>())
            _store.QueryLines(Everything(q => q with { Sort = sort })).Lines.Should().HaveCount(1, $"sort {sort}");
    }

    [Fact]
    public void Query_Paging_ReturnsEachPageOnce_WithTheTotalAcrossAllPages()
    {
        Load(Enumerable.Range(1, 7).Select(i => Line("9118010", $"ITEM{i}", "BUYER1")).ToArray());

        var first = _store.QueryLines(Everything(q => q with { Sort = LineSort.Item, Page = 1, PageSize = 3 }));
        var second = _store.QueryLines(Everything(q => q with { Sort = LineSort.Item, Page = 2, PageSize = 3 }));
        var third = _store.QueryLines(Everything(q => q with { Sort = LineSort.Item, Page = 3, PageSize = 3 }));

        Items(first).Should().Equal("ITEM1", "ITEM2", "ITEM3");
        Items(second).Should().Equal("ITEM4", "ITEM5", "ITEM6");
        Items(third).Should().Equal("ITEM7");
        new[] { first.Total, second.Total, third.Total }.Should().AllBeEquivalentTo(7);
    }

    [Fact]
    public void Query_RowsWithTheSameSortValue_KeepAStableOrderAcrossPages()
    {
        // Same MO start on every line: without a tie-break a row could repeat or vanish between pages.
        Load(Enumerable.Range(1, 6).Select(i => Line("9118010", $"ITEM{i}", "BUYER1")).ToArray());

        var seen = new List<string>();
        for (var page = 1; page <= 3; page++)
            seen.AddRange(Items(_store.QueryLines(Everything(q => q with { Sort = LineSort.MoStartDate, Page = page, PageSize = 2 }))));

        seen.Should().OnlyHaveUniqueItems().And.HaveCount(6);
    }

    [Fact]
    public void Query_PastTheLastPage_IsEmptyButStillReportsTheTotal()
    {
        Load(Line("9118010", "ITEM1", "BUYER1"));

        var page = _store.QueryLines(Everything(q => q with { Page = 5, PageSize = 10 }));

        page.Lines.Should().BeEmpty();
        page.Total.Should().Be(1);
    }

    [Fact]
    public void QueryAll_ReturnsEveryMatchingLine_PastTheOnePageCap_InSortOrder()
    {
        Load(Enumerable.Range(1, LineQuery.MaxPageSize + 20).Select(i => Line("9118010", $"ITEM{i:D3}", "BUYER1")).ToArray());

        var all = _store.QueryAllLines(Everything(q => q with { Sort = LineSort.Item, Descending = true, Page = 2, PageSize = 3 }));

        all.Lines.Should().HaveCount(LineQuery.MaxPageSize + 20);
        all.Total.Should().Be(LineQuery.MaxPageSize + 20);
        Items(all).Should().BeInDescendingOrder();
    }

    [Fact]
    public void QueryAll_KeepsTheRoleScopeAndFilters()
    {
        Load(
            Line("9118010", "ITEM1", "BUYER1", l => l with { Type = "Buy" }),
            Line("9118010", "ITEM2", "BUYER1", l => l with { Type = "Make" }),
            Line("9118010", "ITEM3", "BUYER2", l => l with { Type = "Buy" }));

        Items(_store.QueryAllLines(new LineQuery(Division, OwnerCodes: ["BUYER1"], Type: "Buy"))).Should().Equal("ITEM1");
        _store.QueryAllLines(new LineQuery(Division, OwnerCodes: [])).Lines.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0, 0, 1, LineQuery.DefaultPageSize)]
    [InlineData(-3, -1, 1, LineQuery.DefaultPageSize)]
    [InlineData(2, 5000, 2, LineQuery.MaxPageSize)]
    public void Query_OutOfRangePaging_IsCorrectedNotRejected(int page, int pageSize, int expectedPage, int expectedSize)
    {
        var query = Everything(q => q with { Page = page, PageSize = pageSize });

        query.EffectivePage.Should().Be(expectedPage);
        query.EffectivePageSize.Should().Be(expectedSize);
    }
}
