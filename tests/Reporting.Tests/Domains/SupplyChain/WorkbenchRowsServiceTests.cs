using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reporting.Infrastructure.Domains.SupplyChain.MspOutput;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// The Workbench "rows" list: stored MSP lines joined with what MOVEX says now, OK/NG worked out per line,
/// scoped to the caller, and still usable when MOVEX cannot be reached.
/// </summary>
public sealed class WorkbenchRowsServiceTests : IDisposable
{
    private const string Division = "D";
    private static readonly DateTime Now = new(2026, 11, 10, 1, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Today = new(2026, 11, 10);

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"workbench-rows-{Guid.NewGuid():N}.db");
    private readonly WorkbenchStore _store;
    private readonly FakeMovex _movex = new();

    public WorkbenchRowsServiceTests()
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

    /// <summary>Stands in for MOVEX: answers from a fixed set, records every request, can be made to fail.</summary>
    private sealed class FakeMovex : ILivePoLineSource
    {
        public Dictionary<PoLineRef, LivePoLine> Data { get; } = new();
        public List<(string? Company, PoLineRef[] Asked)> Calls { get; } = [];
        public List<bool> Refreshes { get; } = [];
        public Exception? Fail { get; set; }

        /// <summary>When set, the answer waits until the test completes it (a slow MOVEX).</summary>
        public TaskCompletionSource? Gate { get; set; }

        public Task<IReadOnlyDictionary<PoLineRef, LivePoLine>> GetAsync(
            string? company, IReadOnlyCollection<PoLineRef> requested, bool refresh = false,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add((company, requested.ToArray()));
            Refreshes.Add(refresh);
            if (Fail is not null) throw Fail;

            IReadOnlyDictionary<PoLineRef, LivePoLine> found = requested
                .Where(Data.ContainsKey).Distinct().ToDictionary(r => r, r => Data[r]);
            return Gate is null ? Task.FromResult(found) : AfterGate(found);
        }

        private async Task<IReadOnlyDictionary<PoLineRef, LivePoLine>> AfterGate(IReadOnlyDictionary<PoLineRef, LivePoLine> found)
        {
            await Gate!.Task;
            return found;
        }

        public void Holds(string poLine, string status = "35", int confirmed = 20261127, int requested = 20261103)
        {
            PoLineRef.TryParse(poLine, out var reference).Should().BeTrue();
            Data[reference] = new LivePoLine(reference, status, status, confirmed, requested);
        }
    }

    private WorkbenchRowsService Service() =>
        new(_store, _movex, new OkNgPolicy(OkNgPolicyTests.Rules()), "100", NullLogger<WorkbenchRowsService>.Instance);

    private static MspOutputLine Line(string item, string buyer, string? poLine = null, Func<MspOutputLine, MspOutputLine>? change = null)
    {
        var line = WorkbenchStoreTests.Component("9118010", item, poLine) with { Buyer = buyer, PoLine = poLine };
        return change is null ? line : change(line);
    }

    private void Load(params MspOutputLine[] lines) =>
        _store.ApplySnapshot(Division, "MSP-20261110.xlsx", Today.ToDateTime(new TimeOnly(5, 50)), Today,
            lines, Now, Now.AddMinutes(1));

    private static LineQuery Query(Func<LineQuery, LineQuery>? change = null)
    {
        var query = new LineQuery(Division, OwnerCodes: null, Sort: LineSort.Item);
        return change is null ? query : change(query);
    }

    private static SupplyChainCaller Manager => new(@"SRXGLOBAL\amanager", SupplyChainRole.Manager, []);
    private static SupplyChainCaller Planner => new(@"SRXGLOBAL\aplanner", SupplyChainRole.Planner, []);
    private static SupplyChainCaller BuyerOf(params string[] codes) => new(@"SRXGLOBAL\abuyer", SupplyChainRole.Buyer, codes);

    private void Categorise(string item, string category) =>
        new LineEntryService(_store, OkNgPolicyTests.Rules(), () => Now)
            .Update(Manager, Division, $"9118010|{item}|1", new EntryUpdate(Category: category))
            .Status.Should().Be(EntryUpdateStatus.Saved);

    private static WorkbenchRow RowFor(RowsResult result, string item) => result.Rows.Single(r => r.Line.Item == item);

    // ---- Joining what MOVEX says now ----------------------------------------------------------

    [Fact]
    public async Task Rows_CarryThePoStatus_Eta_AndRequestedDate_FromMovex()
    {
        Load(Line("ITEM1", "BUYER1", "5308890.1.1"));
        _movex.Holds("5308890.1.1", status: "35", confirmed: 20261207, requested: 20261103);

        var row = RowFor(await Service().GetRowsAsync(Manager, Query(), null), "ITEM1");

        row.Live.Should().Be(LiveData.Found);
        row.PoStatus.Should().Be("35");
        row.Eta.Should().Be(new DateOnly(2026, 12, 7));
        row.RequestedDate.Should().Be(new DateOnly(2026, 11, 3));
    }

    [Fact]
    public async Task TheSubLineDecidesTheDate_NotJustThePoAndLine()
    {
        Load(Line("ITEM1", "BUYER1", "5308890.1.0"), Line("ITEM2", "BUYER1", "5308890.1.2"));
        _movex.Holds("5308890.1.0", confirmed: 20261127);
        _movex.Holds("5308890.1.2", confirmed: 20261221);

        var result = await Service().GetRowsAsync(Manager, Query(), null);

        RowFor(result, "ITEM1").Eta.Should().Be(new DateOnly(2026, 11, 27));
        RowFor(result, "ITEM2").Eta.Should().Be(new DateOnly(2026, 12, 21));
    }

    [Fact]
    public async Task MovexIsAskedOnce_ForThePoLinesOnThePageOnly()
    {
        Load(Enumerable.Range(1, 5).Select(i => Line($"ITEM{i}", "BUYER1", $"530880{i}.1.0")).ToArray());

        await Service().GetRowsAsync(Manager, Query(q => q with { PageSize = 2 }), null);

        _movex.Calls.Should().HaveCount(1);
        _movex.Calls[0].Company.Should().Be("100");
        _movex.Calls[0].Asked.Select(r => r.ToString()).Should().BeEquivalentTo("5308801.1.0", "5308802.1.0");
    }

    // ---- refresh: the Refresh button asks for the latest MOVEX answer ------------------------

    [Fact]
    public async Task Rows_AreReadFromTheCache_UnlessARefreshIsAskedFor()
    {
        Load(Line("ITEM1", "BUYER1", "5308890.1.1"));
        _movex.Holds("5308890.1.1");

        await Service().GetRowsAsync(Manager, Query(), null);

        _movex.Refreshes.Should().Equal(false);
    }

    [Fact]
    public async Task ARefresh_IsPassedToMovexRead_ForTheListedLines()
    {
        Load(Line("ITEM1", "BUYER1", "5308890.1.1"));
        _movex.Holds("5308890.1.1", confirmed: 20261207);

        var result = await Service().GetRowsAsync(Manager, Query(), null, refresh: true);

        _movex.Refreshes.Should().Equal(true);
        RowFor(result, "ITEM1").Eta.Should().Be(new DateOnly(2026, 12, 7));
    }

    [Fact]
    public async Task ARefresh_WithAnOkNgFilter_IsPassedOnToo()
    {
        Load(Line("ITEM1", "BUYER1", "5308890.1.1"));
        _movex.Holds("5308890.1.1");

        await Service().GetRowsAsync(Manager, Query(), OkNg.Ng, refresh: true);

        _movex.Refreshes.Should().Equal(true);
    }

    [Fact]
    public async Task ARefresh_WhenMovexCannotBeRead_StillDegradesToStoredRows()
    {
        Load(Line("ITEM1", "BUYER1", "5308890.1.1"));
        _movex.Fail = new TimeoutException("MOVEX did not answer.");

        var result = await Service().GetRowsAsync(Manager, Query(), null, refresh: true);

        result.LiveAvailable.Should().BeFalse();
        result.Rows.Should().ContainSingle().Which.Live.Should().Be(LiveData.Unavailable);
    }

    // ---- cards: the same definition counts a card and lists its lines -----------------------

    private static MspOutputLine NoPo(string item, string buyer) =>
        Line(item, buyer, change: l => l with { BuyStatus = Cards.NoPoBuyStatus });

    [Fact]
    public async Task ACard_ListsOnlyItsLines_AndTheTotalCountsOnlyThem()
    {
        Load(NoPo("ITEM1", "BUYER1"), NoPo("ITEM2", "BUYER1"), Line("ITEM3", "BUYER1", "5308890.1.1", l => l with { BuyStatus = "OK" }));
        _movex.Holds("5308890.1.1");

        var result = await Service().GetRowsAsync(Manager, Query(), null, card: Card.NoPo);

        result.Rows.Select(r => r.Line.Item).Should().Equal("ITEM1", "ITEM2");
        result.Total.Should().Be(2);
    }

    [Fact]
    public async Task ACard_IsPagedInMemory_WithTheTotalOfAllPages()
    {
        Load(Enumerable.Range(1, 5).Select(i => NoPo($"ITEM{i}", "BUYER1")).ToArray());

        var second = await Service().GetRowsAsync(Manager, Query(q => q with { Page = 2, PageSize = 2 }), null, card: Card.NoPo);

        second.Rows.Select(r => r.Line.Item).Should().Equal("ITEM3", "ITEM4");
        second.Total.Should().Be(5);
    }

    // ---- all: the whole list in one answer, for the portal's spreadsheet-style filters ---------

    [Fact]
    public async Task All_ReturnsEveryLine_IgnoringThePageSize_AndAsksMovexOnce()
    {
        Load(Enumerable.Range(1, 5).Select(i => Line($"ITEM{i}", "BUYER1", $"530880{i}.1.0")).ToArray());

        var result = await Service().GetRowsAsync(Manager, Query(q => q with { PageSize = 2, Page = 2, All = true }), null);

        result.Rows.Select(r => r.Line.Item).Should().Equal("ITEM1", "ITEM2", "ITEM3", "ITEM4", "ITEM5");
        result.Total.Should().Be(5);
        _movex.Calls.Should().ContainSingle().Which.Asked.Should().HaveCount(5);
    }

    [Fact]
    public async Task All_WithACard_ReturnsEveryLineOfTheCard()
    {
        Load(Enumerable.Range(1, 5).Select(i => NoPo($"ITEM{i}", "BUYER1"))
            .Append(Line("ITEM9", "BUYER1", change: l => l with { BuyStatus = "OK" })).ToArray());

        var result = await Service().GetRowsAsync(Manager, Query(q => q with { PageSize = 2, All = true }), null, card: Card.NoPo);

        result.Rows.Should().HaveCount(5);
        result.Total.Should().Be(5);
    }

    [Fact]
    public async Task All_IsStillScopedToTheCallersOwnLines()
    {
        Load(Line("ITEM1", "BUYER1"), Line("ITEM2", "BUYER2"));

        var result = await Service().GetRowsAsync(BuyerOf("BUYER1"), Query(q => q with { All = true }), null);

        result.Rows.Select(r => r.Line.Item).Should().Equal("ITEM1");
    }

    [Fact]
    public async Task ACard_AndAnOkNgFilter_BothApply()
    {
        Load(NoPo("ITEM1", "BUYER1"), NoPo("ITEM2", "BUYER1"));
        Categorise("ITEM2", "Received");   // OK without an ETA

        var ok = await Service().GetRowsAsync(Manager, Query(), OkNg.Ok, card: Card.NoPo);

        ok.Rows.Select(r => r.Line.Item).Should().Equal("ITEM2");
    }

    [Fact]
    public async Task TheGoneCard_ListsGoneLines_EvenThoughTheyAreHiddenByDefault()
    {
        Load(Line("ITEM1", "BUYER1"), Line("ITEM2", "BUYER1"));
        var tomorrow = Today.AddDays(1);
        _store.ApplySnapshot(Division, "MSP-20261111.xlsx", tomorrow.ToDateTime(new TimeOnly(5, 50)), tomorrow,
            [Line("ITEM1", "BUYER1")], Now.AddDays(1), Now.AddDays(1).AddMinutes(1));

        var gone = await Service().GetRowsAsync(Manager, Query(), null, card: Card.Gone);
        var normal = await Service().GetRowsAsync(Manager, Query(), null);

        gone.Rows.Select(r => r.Line.Item).Should().Equal("ITEM2");
        normal.Rows.Select(r => r.Line.Item).Should().Equal("ITEM1");
    }

    [Fact]
    public async Task ACardNeedingMovex_WhenMovexIsDown_ListsNothingAndSaysSo()
    {
        Load(Line("ITEM1", "BUYER1", "5308890.1.1"));
        _movex.Fail = new TimeoutException("MOVEX did not answer.");

        var result = await Service().GetRowsAsync(Manager, Query(), null, card: Card.AwaitingConfirmation);

        result.Rows.Should().BeEmpty();
        result.LiveAvailable.Should().BeFalse();
    }

    [Fact]
    public async Task ACardNotNeedingMovex_StillListsItsLines_WhenMovexIsDown()
    {
        Load(Line("ITEM1", "BUYER1", "5308890.1.1", l => l with { BuyStatus = Cards.NoPoBuyStatus }));
        _movex.Fail = new TimeoutException("MOVEX did not answer.");

        var result = await Service().GetRowsAsync(Manager, Query(), null, card: Card.NoPo);

        // Which lines are in the card does not depend on MOVEX, so they are listed; their live fields are not known.
        result.Rows.Select(r => r.Line.Item).Should().Equal("ITEM1");
        result.Rows.Single().Live.Should().Be(LiveData.Unavailable);
        result.LiveAvailable.Should().BeFalse();
    }

    [Fact]
    public async Task ACard_StaysWithinWhatTheCallerMaySee()
    {
        Load(NoPo("ITEM1", "BUYER1"), NoPo("ITEM2", "BUYER2"));

        var result = await Service().GetRowsAsync(BuyerOf("BUYER1"), Query(), null, card: Card.NoPo);

        result.Rows.Select(r => r.Line.Item).Should().Equal("ITEM1");
    }

    [Fact]
    public async Task LinesWithNoUsablePoLine_AreNotLookedUp_AndMovexIsNotCalledAtAll()
    {
        Load(Line("ITEM1", "BUYER1", poLine: null), Line("ITEM2", "BUYER1", poLine: "5305842.1"), Line("ITEM3", "BUYER1", poLine: "n/a"));

        var result = await Service().GetRowsAsync(Manager, Query(), null);

        _movex.Calls.Should().BeEmpty();
        result.Rows.Should().OnlyContain(r => r.Live == LiveData.None && r.Eta == null);
        result.LiveAvailable.Should().BeTrue();
    }

    [Fact]
    public async Task APoLineMovexDoesNotHold_HasNoEta()
    {
        Load(Line("ITEM1", "BUYER1", "9999999.1.0"));

        var row = RowFor(await Service().GetRowsAsync(Manager, Query(), null), "ITEM1");

        row.Live.Should().Be(LiveData.NotInMovex);
        row.Eta.Should().BeNull();
        row.PoStatus.Should().BeNull();
    }

    [Fact]
    public async Task AtStatus20_TheEtaIsEmpty_EvenWithAConfirmedDate()
    {
        Load(Line("ITEM1", "BUYER1", "5309165.1.0"));
        _movex.Holds("5309165.1.0", status: "20", confirmed: 20261211);

        var row = RowFor(await Service().GetRowsAsync(Manager, Query(), null), "ITEM1");

        row.PoStatus.Should().Be("20");
        row.Eta.Should().BeNull();
        row.OkNg.Should().Be(OkNg.Ng);
    }

    // ---- OK / NG ------------------------------------------------------------------------------

    [Fact]
    public async Task OkWhenTheEtaIsOnOrBeforeTheMoStart_NgWhenAfter_NgWhenThereIsNoEta()
    {
        // The MO starts 2026-11-30.
        Load(Line("ONTIME", "BUYER1", "5300001.1.0"), Line("LATE", "BUYER1", "5300002.1.0"), Line("NOPO", "BUYER1"));
        _movex.Holds("5300001.1.0", confirmed: 20261127);
        _movex.Holds("5300002.1.0", confirmed: 20261205);

        var result = await Service().GetRowsAsync(Manager, Query(), null);

        RowFor(result, "ONTIME").OkNg.Should().Be(OkNg.Ok);
        RowFor(result, "LATE").OkNg.Should().Be(OkNg.Ng);
        RowFor(result, "NOPO").OkNg.Should().Be(OkNg.Ng);
    }

    [Fact]
    public async Task ReceivedCategory_IsOk_WithoutAnEta()
    {
        Load(Line("ITEM1", "BUYER1"));
        Categorise("ITEM1", "Received");

        RowFor(await Service().GetRowsAsync(Manager, Query(), null), "ITEM1").OkNg.Should().Be(OkNg.Ok);
    }

    // ---- When MOVEX cannot be reached ---------------------------------------------------------

    [Fact]
    public async Task WhenMovexFails_TheStoredRowsStillCome_MarkedUnavailable()
    {
        Load(Line("ITEM1", "BUYER1", "5300001.1.0"), Line("ITEM2", "BUYER1", "5300002.1.0"));
        _movex.Fail = new TimeoutException("MOVEX did not answer.");

        var result = await Service().GetRowsAsync(Manager, Query(), null);

        result.LiveAvailable.Should().BeFalse();
        result.Total.Should().Be(2);
        result.Rows.Should().OnlyContain(r => r.Live == LiveData.Unavailable && r.Eta == null && r.PoStatus == null);
    }

    [Fact]
    public async Task WhenMovexFails_OkNgIsUnknown_NotAGuessedNg()
    {
        Load(Line("ITEM1", "BUYER1", "5300001.1.0"));
        _movex.Fail = new TimeoutException();

        RowFor(await Service().GetRowsAsync(Manager, Query(), null), "ITEM1").OkNg.Should().BeNull();
    }

    [Fact]
    public async Task WhenMovexFails_AReceivedLineIsStillOk_BecauseThatNeedsNoEta()
    {
        Load(Line("ITEM1", "BUYER1", "5300001.1.0"));
        Categorise("ITEM1", "Received");
        _movex.Fail = new TimeoutException();

        RowFor(await Service().GetRowsAsync(Manager, Query(), null), "ITEM1").OkNg.Should().Be(OkNg.Ok);
    }

    [Fact]
    public async Task ACancelledRequest_IsNotMistakenForMovexBeingDown()
    {
        Load(Line("ITEM1", "BUYER1", "5300001.1.0"));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = async () => await Service().GetRowsAsync(Manager, Query(), null, cancellationToken: cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ---- Who sees which rows ------------------------------------------------------------------

    [Fact]
    public async Task ABuyer_SeesOnlyTheirOwnLines()
    {
        Load(Line("MINE", "BUYER1"), Line("THEIRS", "BUYER2"));

        var result = await Service().GetRowsAsync(BuyerOf("BUYER1"), Query(), null);

        result.Rows.Select(r => r.Line.Item).Should().Equal("MINE");
        result.Total.Should().Be(1);
    }

    [Fact]
    public async Task ABuyer_CannotWidenTheirView_ByPassingOwnerCodesInTheQuery()
    {
        Load(Line("MINE", "BUYER1"), Line("THEIRS", "BUYER2"));

        var result = await Service().GetRowsAsync(BuyerOf("BUYER1"), Query(q => q with { OwnerCodes = null }), null);

        result.Rows.Select(r => r.Line.Item).Should().Equal("MINE");
    }

    [Fact]
    public async Task ABuyerWithNoCodes_SeesNothing()
    {
        Load(Line("MINE", "BUYER1"));

        (await Service().GetRowsAsync(BuyerOf(), Query(), null)).Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task PlannersAndManagers_SeeEveryLine()
    {
        Load(Line("A", "BUYER1"), Line("B", "BUYER2"));

        (await Service().GetRowsAsync(Planner, Query(), null)).Total.Should().Be(2);
        (await Service().GetRowsAsync(Manager, Query(), null)).Total.Should().Be(2);
    }

    [Fact]
    public async Task ABuyer_CausesMovexToBeAskedOnlyAboutTheirOwnPoLines()
    {
        Load(Line("MINE", "BUYER1", "5300001.1.0"), Line("THEIRS", "BUYER2", "5300002.1.0"));

        await Service().GetRowsAsync(BuyerOf("BUYER1"), Query(), null);

        _movex.Calls.Single().Asked.Select(r => r.ToString()).Should().Equal("5300001.1.0");
    }

    // ---- Filtering by OK / NG -----------------------------------------------------------------

    private void LoadMixed()
    {
        // Sorted by item: A1 ok, A2 ng, A3 ok, A4 ng, A5 ok. MO starts 2026-11-30.
        Load(
            Line("A1", "BUYER1", "5300001.1.0"), Line("A2", "BUYER1", "5300002.1.0"), Line("A3", "BUYER1", "5300003.1.0"),
            Line("A4", "BUYER1", "5300004.1.0"), Line("A5", "BUYER1", "5300005.1.0"));
        foreach (var ok in new[] { "5300001.1.0", "5300003.1.0", "5300005.1.0" }) _movex.Holds(ok, confirmed: 20261120);
        foreach (var ng in new[] { "5300002.1.0", "5300004.1.0" }) _movex.Holds(ng, confirmed: 20261220);
    }

    [Fact]
    public async Task FilteringByNg_ReturnsOnlyNgLines_WithTheMatchingTotal()
    {
        LoadMixed();

        var result = await Service().GetRowsAsync(Manager, Query(), OkNg.Ng);

        result.Rows.Select(r => r.Line.Item).Should().Equal("A2", "A4");
        result.Total.Should().Be(2);
        result.LiveAvailable.Should().BeTrue();
    }

    [Fact]
    public async Task FilteringByOkNg_ReadsMovexForEveryMatchingLine_NotJustOnePage()
    {
        LoadMixed();

        await Service().GetRowsAsync(Manager, Query(q => q with { PageSize = 1 }), OkNg.Ok);

        _movex.Calls.Single().Asked.Should().HaveCount(5);
    }

    [Fact]
    public async Task FilteringByOkNg_PagesTheFilteredList_InTheChosenSortOrder()
    {
        LoadMixed();

        var first = await Service().GetRowsAsync(Manager, Query(q => q with { Page = 1, PageSize = 2 }), OkNg.Ok);
        var second = await Service().GetRowsAsync(Manager, Query(q => q with { Page = 2, PageSize = 2 }), OkNg.Ok);
        var descending = await Service().GetRowsAsync(Manager, Query(q => q with { Descending = true, PageSize = 10 }), OkNg.Ok);

        first.Rows.Select(r => r.Line.Item).Should().Equal("A1", "A3");
        second.Rows.Select(r => r.Line.Item).Should().Equal("A5");
        new[] { first.Total, second.Total }.Should().AllBeEquivalentTo(3);
        descending.Rows.Select(r => r.Line.Item).Should().Equal("A5", "A3", "A1");
    }

    [Fact]
    public async Task FilteringByOkNg_KeepsOtherFiltersAndTheRoleScope()
    {
        LoadMixed();
        Load(Line("B1", "BUYER2", "5300009.1.0"));   // replaces the snapshot; A* lines are now gone
        _movex.Holds("5300009.1.0", confirmed: 20261220);

        var buyer1 = await Service().GetRowsAsync(BuyerOf("BUYER1"), Query(q => q with { IncludeGone = true }), OkNg.Ng);
        var buyer2 = await Service().GetRowsAsync(BuyerOf("BUYER2"), Query(), OkNg.Ng);

        buyer1.Rows.Select(r => r.Line.Item).Should().Equal("A2", "A4");   // gone lines shown because asked
        buyer2.Rows.Select(r => r.Line.Item).Should().Equal("B1");
    }

    [Fact]
    public async Task FilteringByOkNg_WhenMovexFails_ReturnsNothingAndSaysWhy()
    {
        LoadMixed();
        _movex.Fail = new TimeoutException();

        var result = await Service().GetRowsAsync(Manager, Query(), OkNg.Ng);

        result.Rows.Should().BeEmpty();
        result.Total.Should().Be(0);
        result.LiveAvailable.Should().BeFalse();
    }

    [Fact]
    public async Task WithoutAnOkNgFilter_AllRowsComeBack_WhateverTheirOkNg()
    {
        LoadMixed();

        (await Service().GetRowsAsync(Manager, Query(), null)).Rows.Should().HaveCount(5);
    }

    // ---- The supplier report's action on an MSP row ------------------------------------------

    private sealed class FakeActions : IPoActionSource
    {
        public List<PoAction> Actions { get; } = [];
        public bool Down { get; set; }
        public int Reads { get; private set; }

        public Task<IReadOnlyList<PoAction>> GetAsync(string? company, string division, bool refresh = false,
            CancellationToken cancellationToken = default)
        {
            Reads++;
            return Down ? throw new TimeoutException("MOVEX did not answer.") : Task.FromResult<IReadOnlyList<PoAction>>(Actions);
        }
    }

    private readonly FakeActions _actions = new();

    private WorkbenchRowsService ServiceWithActions() =>
        new(_store, _movex, new OkNgPolicy(OkNgPolicyTests.Rules()), "100", NullLogger<WorkbenchRowsService>.Instance,
            poActions: new PoActionsService(_store, _actions, "100", NullLogger<PoActionsService>.Instance));

    [Fact]
    public async Task AnMspRowWhosePoLineIsOpen_CarriesTheSupplierReportsAction()
    {
        Load(Line("ITEM1", "BUYER1", "5308890.1.1"), Line("ITEM2", "BUYER1", "5308891.1.0"), Line("ITEM3", "BUYER1"));
        _actions.Actions.Add(PoActionTestData.Action("5308890", 1, 1, new DateOnly(2026, 12, 1), PoActionCode.Defer));

        var result = await ServiceWithActions().GetRowsAsync(Manager, Query(), null);

        var withAction = RowFor(result, "ITEM1").PoAction;
        withAction.Should().NotBeNull();
        withAction!.Action.ActionCode.Should().Be(PoActionCode.Defer);
        withAction.Action.NewRequiredDate.Should().Be(new DateOnly(2026, 12, 1));
        RowFor(result, "ITEM2").PoAction.Should().BeNull();   // PO line not open (or not in the report)
        RowFor(result, "ITEM3").PoAction.Should().BeNull();   // no PO line
    }

    [Fact]
    public async Task OnTheCardPath_TheShownRowsCarryTheActionToo()
    {
        Load(Line("ITEM1", "BUYER1", "5308890.1.1"));
        _actions.Actions.Add(PoActionTestData.Action("5308890", 1, 1, code: PoActionCode.Cancel));

        var result = await ServiceWithActions().GetRowsAsync(Manager, Query(), null, card: Card.NotUpdated);

        RowFor(result, "ITEM1").PoAction!.Action.ActionCode.Should().Be(PoActionCode.Cancel);
    }

    [Fact]
    public async Task WhenTheActionsCannotBeRead_TheRowsStillComeBack_WithoutActions()
    {
        Load(Line("ITEM1", "BUYER1", "5308890.1.1"));
        _actions.Down = true;

        var result = await ServiceWithActions().GetRowsAsync(Manager, Query(), null);

        result.Rows.Should().ContainSingle().Which.PoAction.Should().BeNull();
        result.LiveAvailable.Should().BeTrue();   // the PO status read is separate and still worked
        result.NewPosChecked.Should().BeFalse();  // but POs raised since the file could not be looked for
    }

    [Fact]
    public async Task TheWholeList_ReadsTheActionsWhileMovexIsAskedAboutTheLines_NotAfter()
    {
        // Real data 2026-11-25: a cold whole-list load took about 3 s, the two MOVEX reads one after the other.
        Load(Line("ITEM1", "BUYER1", "5308890.1.1"));
        _movex.Holds("5308890.1.1");
        _actions.Actions.Add(PoActionTestData.Action("5308890", 1, 1, code: PoActionCode.Defer));
        _movex.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var loading = ServiceWithActions().GetRowsAsync(Manager, Query(q => q with { All = true }), null);
        await Task.Delay(50);
        var actionsReadWhileMovexWasBusy = _actions.Reads;
        _movex.Gate.SetResult();
        var result = await loading;

        actionsReadWhileMovexWasBusy.Should().Be(1);
        RowFor(result, "ITEM1").PoAction!.Action.ActionCode.Should().Be(PoActionCode.Defer);
    }

    [Fact]
    public async Task TheWholeList_StillComesBack_WhenTheActionsCannotBeRead()
    {
        Load(Line("ITEM1", "BUYER1", "5308890.1.1"));
        _actions.Down = true;

        var result = await ServiceWithActions().GetRowsAsync(Manager, Query(q => q with { All = true }), null);

        result.Rows.Should().ContainSingle().Which.PoAction.Should().BeNull();
    }

    [Fact]
    public async Task APageWithNoPoLinesAndNoNoPoLines_DoesNotReadTheActions()
    {
        Load(Line("ITEM3", "BUYER1", change: l => l with { BuyStatus = "OK" }));

        await ServiceWithActions().GetRowsAsync(Manager, Query(), null);

        _actions.Reads.Should().Be(0);
    }

    // ---- Corrections to the morning file (slice 1b, 2026-12-03) ------------------------------
    // The file was written at 05:50 on 10 Nov (Load). MSP matches POs to MOs by item alone (dbmovex.php:1244), so a PO
    // raised for the item since then is shown on the item's No PO lines, without claiming it covers that MO.

    private static readonly DateTime FileWritten = Today.ToDateTime(new TimeOnly(5, 50));

    private static PoAction RaisedPo(string po, string item = "ITEM3", DateTime? entered = null, string status = "15") =>
        PoActionTestData.Action(po, 1, 0, item: item, status: status,
            code: status == "15" ? PoActionCode.NotSent : PoActionCode.Confirm, entered: entered ?? FileWritten.AddHours(5));

    [Fact]
    public async Task ANoPoLine_WithAPoRaisedForItsItemSinceTheFile_ShowsThePo()
    {
        Load(Line("ITEM3", "BUYER1"));
        _actions.Actions.Add(RaisedPo("5311696"));

        var result = await ServiceWithActions().GetRowsAsync(Manager, Query(), null);

        var raised = RowFor(result, "ITEM3").RaisedSinceFile;
        raised.Should().NotBeNull();
        raised!.Ref.Should().Be(new PoLineRef("5311696", 1, 0));
        raised.Status.Should().Be("15");
        result.NewPosChecked.Should().BeTrue();
    }

    [Fact]
    public async Task APoEnteredBeforeTheFileWasWritten_IsNotRaisedSinceIt()
    {
        Load(Line("ITEM3", "BUYER1"));
        _actions.Actions.Add(RaisedPo("5311696", entered: FileWritten.AddMinutes(-1)));

        RowFor(await ServiceWithActions().GetRowsAsync(Manager, Query(), null), "ITEM3").RaisedSinceFile.Should().BeNull();
    }

    [Fact]
    public async Task APoForAnotherItem_IsNotMatched()
    {
        Load(Line("ITEM3", "BUYER1"));
        _actions.Actions.Add(RaisedPo("5311696", item: "ITEM9"));

        RowFor(await ServiceWithActions().GetRowsAsync(Manager, Query(), null), "ITEM3").RaisedSinceFile.Should().BeNull();
    }

    [Fact]
    public async Task APoLineAlreadyOnAnotherMspLine_IsNotRaisedSinceTheFile()
    {
        // MSP already allocated it (a PO entered on the file's day, before 05:50, to another MO); not news.
        Load(Line("ITEM3", "BUYER1"),
            WorkbenchStoreTests.Component("9118011", "ITEM3", "5311696.1.0", "Unconfirmed PO") with { Buyer = "BUYER2" });
        _actions.Actions.Add(RaisedPo("5311696", entered: FileWritten.AddHours(1)));

        var result = await ServiceWithActions().GetRowsAsync(BuyerOf("BUYER1"), Query(), null);

        RowFor(result, "ITEM3").RaisedSinceFile.Should().BeNull();   // even though the other line is not the caller's
    }

    [Fact]
    public async Task WhenSeveralPosWereRaised_TheFirstIsShown()
    {
        Load(Line("ITEM3", "BUYER1"));
        _actions.Actions.Add(RaisedPo("5311700", entered: FileWritten.AddHours(6)));
        _actions.Actions.Add(RaisedPo("5311696", entered: FileWritten.AddHours(2)));

        RowFor(await ServiceWithActions().GetRowsAsync(Manager, Query(), null), "ITEM3")
            .RaisedSinceFile!.Ref.Po.Should().Be("5311696");
    }

    [Fact]
    public async Task OnlyNoPoLines_ShowAPoRaisedSinceTheFile()
    {
        Load(Line("ITEM3", "BUYER1", "5308890.1.1", l => l with { BuyStatus = "Unconfirmed PO" }));
        _movex.Holds("5308890.1.1");
        _actions.Actions.Add(RaisedPo("5311696"));

        RowFor(await ServiceWithActions().GetRowsAsync(Manager, Query(), null), "ITEM3").RaisedSinceFile.Should().BeNull();
    }

    [Fact]
    public async Task APageOfNoPoLines_ReadsTheActions_ToLookForPosRaisedSinceTheFile()
    {
        Load(Line("ITEM3", "BUYER1"));

        await ServiceWithActions().GetRowsAsync(Manager, Query(), null);

        _actions.Reads.Should().Be(1);
    }

    [Fact]
    public async Task ACancelledPoLine_IsNg_HasNoEta_AndIsInNoPo_EvenWhenCategorisedReceived()
    {
        // MO 9122798's case, 2026-12-03: the PO MSP linked was cancelled during the day, and the line showed OK from
        // the cancelled line's old confirmed date.
        Load(Line("ITEM1", "BUYER1", "5311379.1.0", l => l with { BuyStatus = "Unconfirmed PO" }));
        _movex.Holds("5311379.1.0", status: "99", confirmed: 20261111);
        Categorise("ITEM1", "Received");

        var service = ServiceWithActions();
        var row = RowFor(await service.GetRowsAsync(Manager, Query(), null), "ITEM1");
        var noPo = await service.GetRowsAsync(Manager, Query(), null, card: Card.NoPo);

        row.PoCancelled.Should().BeTrue();
        row.Eta.Should().BeNull();
        row.OkNg.Should().Be(OkNg.Ng);
        noPo.Rows.Should().ContainSingle().Which.Line.Item.Should().Be("ITEM1");
    }

    [Fact]
    public async Task WhenTheActionsCannotBeRead_NoPoIsTheFilesView_AndSaysSo()
    {
        Load(Line("ITEM3", "BUYER1"));
        _actions.Actions.Add(RaisedPo("5311696"));
        _actions.Down = true;

        var noPo = await ServiceWithActions().GetRowsAsync(Manager, Query(), null, card: Card.NoPo);

        noPo.Rows.Should().ContainSingle();
        noPo.NewPosChecked.Should().BeFalse();
    }

    [Fact]
    public async Task TheNoPoAndOverdueCounts_EqualTheirLists_WithTheCorrections()
    {
        Load(Line("ITEM1", "BUYER1", "5311379.1.0", l => l with { BuyStatus = "Unconfirmed PO" }),  // cancelled today
            Line("ITEM3", "BUYER1"),                                                               // PO raised today
            Line("ITEM4", "BUYER1"),                                                               // still no PO
            Line("ITEM5", "BUYER1", "5308890.1.1", l => l with { BuyStatus = "Unconfirmed PO" }));  // unchanged
        _movex.Holds("5311379.1.0", status: "99");
        _movex.Holds("5308890.1.1", status: "20");
        _actions.Actions.Add(RaisedPo("5311696", item: "ITEM3"));

        var rows = ServiceWithActions();
        var summary = await new WorkbenchSummaryService(rows).GetAsync(Manager, Division);
        var noPo = await rows.GetRowsAsync(Manager, Query(), null, card: Card.NoPo);
        var overdue = await rows.GetRowsAsync(Manager, Query(), null, card: Card.OverdueToOrder);

        noPo.Rows.Select(r => r.Line.Item).Should().BeEquivalentTo("ITEM1", "ITEM4");
        summary.Cards[Card.NoPo].Should().Be(noPo.Total);
        summary.Cards[Card.OverdueToOrder].Should().Be(overdue.Total);
        summary.NewPosChecked.Should().BeTrue();
    }

    // ---- PO-only rows: open PO lines on no MSP line (two tabs, 2026-12-04) --------------------

    private const string PoOnlyKey = "PO|5309000.1.0";

    private void NoteOnPoLine(string key, string details, string buyer = "BUYER1") =>
        new LineEntryService(_store, OkNgPolicyTests.Rules(), () => Now)
            .Update(Manager, Division, key, new EntryUpdate(Details: details), new LineState(buyer, IsMoHeader: false, ClosedDate: null))
            .Status.Should().Be(EntryUpdateStatus.Saved);

    private Task<RowsResult> WithPoOnly(SupplyChainCaller caller, Func<LineQuery, LineQuery>? change = null, OkNg? okNg = null,
        Card? card = null) =>
        ServiceWithActions().GetRowsAsync(caller, Query(q => (change ?? (x => x))(q with { All = true })), okNg, card: card,
            includePoOnly: true);

    /// <summary>ITEM1's MSP line is on 5308890.1.1; 5309000.1.0 (ITEM9) is on no MSP line.</summary>
    private void LoadOnePoOnly(string poOnlyBuyer = "BUYER1")
    {
        Load(Line("ITEM1", "BUYER1", "5308890.1.1"));
        _movex.Holds("5308890.1.1");
        _actions.Actions.Add(PoActionTestData.Action("5308890", 1, 1, code: PoActionCode.Defer));
        _actions.Actions.Add(PoActionTestData.Action("5309000", 1, 0, new DateOnly(2026, 12, 15), PoActionCode.BringForward,
            buyer: poOnlyBuyer, item: "ITEM9"));
    }

    [Fact]
    public async Task PoOnlyRows_AreTheOpenPoLinesOnNoMspLine_WithTheirActionDatesAndNote()
    {
        LoadOnePoOnly();
        NoteOnPoLine(PoOnlyKey, "Supplier says 12 Dec");

        var result = await WithPoOnly(Manager);

        result.Rows.Select(r => r.Line.LineKey).Should().Equal("9118010|ITEM1|1", PoOnlyKey);
        result.Total.Should().Be(2);
        result.PoOnlyIncluded.Should().BeTrue();
        var poOnly = result.Rows.Single(r => r.Kind == RowKind.PoOnly);
        poOnly.Line.Item.Should().Be("ITEM9");
        poOnly.Line.Description.Should().Be("ITEM9 description");
        poOnly.Line.Buyer.Should().Be("BUYER1");
        poOnly.Line.PoLine.Should().Be("5309000.1.0");
        poOnly.Line.Entry.Details.Should().Be("Supplier says 12 Dec");
        poOnly.PoAction!.Action.ActionCode.Should().Be(PoActionCode.BringForward);
        poOnly.PoStatus.Should().Be("35");
        poOnly.Eta.Should().Be(new DateOnly(2026, 12, 1));            // the confirmed date, as on MSP rows
        poOnly.RequestedDate.Should().Be(new DateOnly(2026, 12, 1));
        poOnly.OkNg.Should().BeNull();                                 // no MO to be on time for
        result.Rows.Single(r => r.Kind == RowKind.Msp).Line.Item.Should().Be("ITEM1");
    }

    [Fact]
    public async Task PoOnlyRows_ComeOnlyWhenAskedFor()
    {
        LoadOnePoOnly();

        var result = await ServiceWithActions().GetRowsAsync(Manager, Query(q => q with { All = true }), null);

        result.Rows.Should().ContainSingle().Which.Kind.Should().Be(RowKind.Msp);
        result.PoOnlyIncluded.Should().BeFalse();
    }

    [Fact]
    public async Task APoLineWhoseMspLineHasGone_IsPoOnly()
    {
        LoadOnePoOnly();
        Load(Line("ITEM2", "BUYER1"));   // ITEM1's line leaves the file; its PO line is still open

        var result = await WithPoOnly(Manager);

        result.Rows.Where(r => r.Kind == RowKind.PoOnly).Select(r => r.Line.PoLine)
            .Should().BeEquivalentTo("5308890.1.1", "5309000.1.0");
    }

    [Fact]
    public async Task ABuyer_SeesTheirOwnPoOnlyLinesOnly()
    {
        LoadOnePoOnly(poOnlyBuyer: "BUYER2");

        (await WithPoOnly(BuyerOf("BUYER1"))).Rows.Should().NotContain(r => r.Kind == RowKind.PoOnly);
        (await WithPoOnly(BuyerOf("BUYER2"))).Rows.Should().ContainSingle(r => r.Kind == RowKind.PoOnly);
    }

    [Fact]
    public async Task TheBuyerSearchCategoryAndTypeFilters_ApplyToPoOnlyRows()
    {
        LoadOnePoOnly();
        NoteOnPoLine(PoOnlyKey, "x");

        (await WithPoOnly(Manager, q => q with { Search = "item9" })).Rows.Should().ContainSingle(r => r.Kind == RowKind.PoOnly);
        (await WithPoOnly(Manager, q => q with { Search = "5309000" })).Rows.Should().ContainSingle(r => r.Kind == RowKind.PoOnly);
        (await WithPoOnly(Manager, q => q with { Buyer = "BUYER2" })).Rows.Should().BeEmpty();
        (await WithPoOnly(Manager, q => q with { Category = "Expediting" })).Rows.Should().BeEmpty();
        (await WithPoOnly(Manager, q => q with { Type = "Component" })).Rows.Should().NotContain(r => r.Kind == RowKind.PoOnly);
    }

    [Fact]
    public async Task CardsAndTheOkNgFilter_StayAboutMspLines()
    {
        LoadOnePoOnly();

        (await WithPoOnly(Manager, card: Card.NotUpdated)).Rows.Should().NotContain(r => r.Kind == RowKind.PoOnly);
        (await WithPoOnly(Manager, okNg: OkNg.Ok)).Rows.Should().NotContain(r => r.Kind == RowKind.PoOnly);
    }

    [Fact]
    public async Task WhenTheOpenPoLinesCannotBeRead_TheMspRowsStillComeBack_AndSaySo()
    {
        LoadOnePoOnly();
        _actions.Down = true;

        var result = await WithPoOnly(Manager);

        result.Rows.Should().ContainSingle().Which.Kind.Should().Be(RowKind.Msp);
        result.PoOnlyIncluded.Should().BeFalse();
    }

    [Fact]
    public async Task TheOpenPoLinesAreReadOnce_ForTheActionsAndThePoOnlyRows()
    {
        LoadOnePoOnly();

        await WithPoOnly(Manager);

        _actions.Reads.Should().Be(1);
    }

    // ---- A PO line's note follows it onto the MSP line that names it ---------------------------

    [Fact]
    public async Task APoOnlyLinesNote_MovesToTheMspLine_WhenTheFileLinksItToAnMo()
    {
        LoadOnePoOnly();
        NoteOnPoLine(PoOnlyKey, "Supplier says 12 Dec");

        // The next morning MSP allocates 5309000.1.0 to an MO shortfall.
        Load(Line("ITEM1", "BUYER1", "5308890.1.1"), Line("ITEM9", "BUYER1", "5309000.1.0"));
        var result = await WithPoOnly(Manager);

        var msp = RowFor(result, "ITEM9");
        msp.Kind.Should().Be(RowKind.Msp);
        msp.Line.Entry.Details.Should().Be("Supplier says 12 Dec");
        msp.Line.Entry.UpdatedBy.Should().Be(@"SRXGLOBAL\amanager");   // who wrote it, not the carry
        result.Rows.Should().NotContain(r => r.Kind == RowKind.PoOnly);
    }

    [Fact]
    public void TheCarry_KeepsEachFieldsAuthorAndTime()
    {
        NoteOnPoLine(PoOnlyKey, "Supplier says 12 Dec");

        Load(Line("ITEM9", "BUYER1", "5309000.1.0"));

        var entry = _store.ReadEntries(Division, ["9118010|ITEM9|1"])["9118010|ITEM9|1"];
        entry.DetailsUpdated.Should().Be(new FieldStamp(@"SRXGLOBAL\amanager", WorkbenchStore.Stamp(Now)));
        entry.CategoryUpdated.Should().BeNull();
    }

    [Fact]
    public void TheCarry_IsRecordedInTheHistory_AsTheWorkbench()
    {
        NoteOnPoLine(PoOnlyKey, "Supplier says 12 Dec");

        Load(Line("ITEM9", "BUYER1", "5309000.1.0"));

        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_path};Pooling=False");
        var history = Dapper.SqlMapper.Query<(string Field, string? OldValue, string? NewValue, string ChangedBy)>(connection,
            "SELECT Field, OldValue, NewValue, ChangedBy FROM EntryChange WHERE LineKey = '9118010|ITEM9|1';").ToList();
        history.Should().ContainSingle();
        history[0].Should().Be((nameof(EntryField.Details), ((string?)null), "Supplier says 12 Dec",
            $"Workbench (carried from {PoOnlyKey})"));
    }

    [Fact]
    public void TheCarry_NeverOverwritesAnMspLinesOwnNote_NorRefillsOneClearedOnPurpose()
    {
        Load(Line("ITEM9", "BUYER1"));
        Categorise("ITEM9", "Expediting");
        new LineEntryService(_store, OkNgPolicyTests.Rules(), () => Now)
            .Update(Manager, Division, "9118010|ITEM9|1", new EntryUpdate(Category: "")).Status.Should().Be(EntryUpdateStatus.Saved);
        NoteOnPoLine(PoOnlyKey, "Supplier says 12 Dec");

        Load(Line("ITEM9", "BUYER1", "5309000.1.0"));

        _store.ReadEntries(Division, ["9118010|ITEM9|1"])["9118010|ITEM9|1"].Details.Should().BeNull();
    }

    [Fact]
    public void TheCarry_RunsAtStart_ForLinesAlreadyNamingANotedPoLine()
    {
        // Deploy day: MSP lines already name PO lines whose notes were written on the Open PO actions tab.
        Load(Line("ITEM9", "BUYER1", "5309000.1.0"));
        NoteOnPoLine(PoOnlyKey, "Supplier says 12 Dec");

        _store.CarryPoNotesToMspLines(Now).Should().Be(1);
        _store.CarryPoNotesToMspLines(Now).Should().Be(0);   // once

        _store.ReadEntries(Division, ["9118010|ITEM9|1"])["9118010|ITEM9|1"].Details.Should().Be("Supplier says 12 Dec");
    }
}
