using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Reporting.Api.Controllers;
using Reporting.Api.Models;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// GET rows as SM-Portal calls it: identity in the headers, filters in the query string. The service behind it
/// is tested on its own; these tests cover the HTTP side: who is calling, what is refused, and the shape returned.
/// </summary>
public sealed class WorkbenchRowsControllerTests : LineEntryTestBase
{
    private const string LiveDivision = "L";

    private sealed class FakeMovex : ILivePoLineSource
    {
        public Dictionary<PoLineRef, LivePoLine> Data { get; } = new();
        public List<bool> Refreshes { get; } = [];
        public bool Down { get; set; }

        public Task<IReadOnlyDictionary<PoLineRef, LivePoLine>> GetAsync(
            string? company, IReadOnlyCollection<PoLineRef> requested, bool refresh = false,
            CancellationToken cancellationToken = default)
        {
            Refreshes.Add(refresh);
            if (Down) throw new TimeoutException("MOVEX did not answer.");
            IReadOnlyDictionary<PoLineRef, LivePoLine> found = requested
                .Where(Data.ContainsKey).Distinct().ToDictionary(r => r, r => Data[r]);
            return Task.FromResult(found);
        }
    }

    private readonly FakeMovex _movex = new();

    public WorkbenchRowsControllerTests()
    {
        // Division L: two lines with a PO line each. ITEM1 is confirmed before the MO starts (30 Nov), ITEM2 after.
        var day = new DateOnly(2026, 11, 9);
        Store.ApplySnapshot(LiveDivision, "MSP-20261109.xlsx", day.ToDateTime(new TimeOnly(5, 50)), day,
        [
            WorkbenchStoreTests.Header(Mo),
            WorkbenchStoreTests.Component(Mo, "ITEM1", "5308890.1.1") with { Buyer = OwnBuyer },
            WorkbenchStoreTests.Component(Mo, "ITEM2", "5308891.1.0") with { Buyer = OwnBuyer },
        ], Now, Now.AddMinutes(1));
        Hold("5308890.1.1", confirmed: 20261127);
        Hold("5308891.1.0", confirmed: 20261207);
    }

    private void Hold(string poLine, int confirmed)
    {
        PoLineRef.TryParse(poLine, out var reference).Should().BeTrue();
        _movex.Data[reference] = new LivePoLine(reference, "35", "35", confirmed, 20261103);
    }

    private DailyCountService Counts(WorkbenchRowsService? rows = null) =>
        new(Store, new WorkbenchSummaryService(rows ?? new WorkbenchRowsService(Store, _movex, new OkNgPolicy(OkNgPolicyTests.Rules()),
            "100", NullLogger<WorkbenchRowsService>.Instance)), TimeProvider.System, NullLogger<DailyCountService>.Instance);

    private WorkbenchEntriesController Controller(string? user = @"SRXGLOBAL\abuyer01", string? role = "buyer",
        bool configured = true)
    {
        var rows = new WorkbenchRowsService(Store, _movex, new OkNgPolicy(OkNgPolicyTests.Rules()), "100",
            NullLogger<WorkbenchRowsService>.Instance);
        var controller = configured
            ? new WorkbenchEntriesController(Store, Service(), rows, new WorkbenchSummaryService(rows), Counts(rows))
            : new WorkbenchEntriesController();
        var http = new DefaultHttpContext { TraceIdentifier = "trace-1" };
        if (user is not null) http.Request.Headers[SupplyChainCaller.UserHeader] = user;
        if (role is not null) http.Request.Headers[SupplyChainCaller.RoleHeader] = role;
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        return controller;
    }

    private static T Body<T>(IActionResult result, int status) where T : class
    {
        var objectResult = result.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(status);
        return objectResult.Value.Should().BeAssignableTo<T>().Subject;
    }

    private static RowsRequest Req(string division = Division, Action<RowsRequest>? change = null)
    {
        var request = new RowsRequest { Division = division };
        change?.Invoke(request);
        return request;
    }

    // ---- refused requests -----------------------------------------------------------------

    [Theory]
    [InlineData(null, "buyer")]
    [InlineData(@"SRXGLOBAL\abuyer01", null)]
    [InlineData(@"SRXGLOBAL\abuyer01", "admin")]
    public async Task Rows_MissingOrUnknownIdentity_Is400(string? user, string? role)
    {
        var result = await Controller(user, role).Rows(Req());

        Body<ErrorResponse>(result, 400).Code.Should().Be("IDENTITY_REQUIRED");
    }

    [Fact]
    public async Task Rows_NotConfigured_Is503()
    {
        var result = await Controller(configured: false).Rows(Req());

        Body<ErrorResponse>(result, 503).Code.Should().Be("WORKBENCH_NOT_CONFIGURED");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Rows_WithoutADivision_Is400(string? division)
    {
        var result = await Controller().Rows(Req(division!));

        Body<ErrorResponse>(result, 400).Code.Should().Be("PARAMETER_VALIDATION_FAILED");
    }

    [Fact]
    public async Task Rows_All_ReturnsTheWholeList_AsOnePage()
    {
        var result = await Controller(role: "manager", user: @"SRXGLOBAL\amanager")
            .Rows(Req(change: r => { r.All = true; r.PageSize = 1; r.Page = 2; }));

        var body = Body<RowsResponse>(result, 200);
        body.Rows.Should().HaveCount(body.Total).And.HaveCountGreaterThan(1);
        body.Page.Should().Be(1);
        body.PageSize.Should().Be(body.Total);
    }

    [Theory]
    [InlineData("maybe")]
    [InlineData("1")]
    public async Task Rows_AnOkNgThatIsNotOkOrNg_Is400(string value)
    {
        var result = await Controller().Rows(Req(change: r => r.OkNg = value));

        Body<ErrorResponse>(result, 400).Message.Should().Contain("okNg");
    }

    [Theory]
    [InlineData("colour")]
    [InlineData("3")]          // a number is not a sort name
    public async Task Rows_ASortThatIsNotAKnownColumn_Is400(string value)
    {
        var result = await Controller().Rows(Req(change: r => r.Sort = value));

        Body<ErrorResponse>(result, 400).Message.Should().Contain("sort");
    }

    // ---- who sees what ---------------------------------------------------------------------

    [Fact]
    public async Task Rows_ABuyerSeesTheirOwnLines_FromTheCodesTheirAccountMapsTo()
    {
        // abuyer01 -> ABUYER01; nobody told the controller their codes.
        var result = await Controller().Rows(Req());

        var body = Body<RowsResponse>(result, 200);
        body.Rows.Select(r => r.Item).Should().Equal("ITEM1");
        body.Total.Should().Be(1);
        body.CorrelationId.Should().Be("trace-1");
    }

    [Fact]
    public async Task Rows_AManagerSeesEveryLine_AndNeverTheMoHeader()
    {
        var result = await Controller(@"SRXGLOBAL\amanager", "manager").Rows(Req());

        Body<RowsResponse>(result, 200).Rows.Select(r => r.Item).Should().BeEquivalentTo("ITEM1", "ITEM2", "ITEM3");
    }

    [Fact]
    public async Task Rows_APlannerSeesEveryLine()
    {
        var result = await Controller(@"SRXGLOBAL\aplanner", "planner").Rows(Req());

        Body<RowsResponse>(result, 200).Total.Should().Be(3);
    }

    // ---- what a row carries ----------------------------------------------------------------

    [Fact]
    public async Task Rows_CarryTheMspColumns_TheEntry_TheLivePoFields_AndOkNg()
    {
        Service().Update(Buyer(), LiveDivision, $"{Mo}|ITEM1|1", new EntryUpdate(Category: "Expediting", Details: "chased"))
            .Status.Should().Be(EntryUpdateStatus.Saved);

        var result = await Controller().Rows(Req(LiveDivision, r => r.Sort = "item"));

        var rows = Body<RowsResponse>(result, 200).Rows;
        var first = rows[0];
        first.LineKey.Should().Be($"{Mo}|ITEM1|1");
        first.Item.Should().Be("ITEM1");
        first.Buyer.Should().Be(OwnBuyer);
        first.PoLine.Should().Be("5308890.1.1");
        first.MoStartDate.Should().Be(new DateOnly(2026, 11, 30));
        first.Entry.Category.Should().Be("Expediting");
        first.Entry.Details.Should().Be("chased");
        first.Entry.CategoryUpdated.Should().Be(new FieldStampDto(@"SRXGLOBAL\abuyer01", WorkbenchStore.Stamp(Now)));
        first.Entry.PlannersNotesUpdated.Should().BeNull();
        first.Live.State.Should().Be("Found");
        first.Live.PoStatus.Should().Be("35");
        first.Live.Eta.Should().Be(new DateOnly(2026, 11, 27));
        first.Live.RequestedDate.Should().Be(new DateOnly(2026, 11, 3));
        first.OkNg.Should().Be("OK");
        rows[1].OkNg.Should().Be("NG");     // confirmed 7 Dec, after the MO starts
    }

    [Fact]
    public async Task Rows_ALineWithNoPoLine_HasNoLiveData_AndIsNg()
    {
        var result = await Controller().Rows(Req());

        var row = Body<RowsResponse>(result, 200).Rows.Single();
        row.Live.State.Should().Be("None");
        row.Live.Eta.Should().BeNull();
        row.OkNg.Should().Be("NG");
    }

    // ---- cards ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("noPo")]
    [InlineData("NOPO")]
    public async Task Rows_ACardNameInAnyCase_FiltersToThatCard(string card)
    {
        var result = await Controller(@"SRXGLOBALmanager", "manager").Rows(Req(change: r => r.Card = card));

        Body<RowsResponse>(result, 200).Total.Should().Be(3);   // the test lines are all "No purchase order"
    }

    [Fact]
    public async Task Rows_TheGoneCard_FindsNothingWhenNothingHasGone()
    {
        var result = await Controller(@"SRXGLOBALmanager", "manager").Rows(Req(change: r => r.Card = "gone"));

        Body<RowsResponse>(result, 200).Rows.Should().BeEmpty();
    }

    [Theory]
    [InlineData("urgent")]
    [InlineData("1")]
    public async Task Rows_ACardThatIsNotOne_Is400_NamingTheChoices(string card)
    {
        var result = await Controller().Rows(Req(change: r => r.Card = card));

        var error = Body<ErrorResponse>(result, 400);
        error.Message.Should().Contain("card").And.Contain("noPo").And.Contain("overdueToOrder");
    }

    // ---- which MSP file the lines come from --------------------------------------------------

    [Fact]
    public async Task Rows_AndSummary_SayWhichMspFileTheLinesComeFrom()
    {
        var expected = new MspFileDto("MSP-20261109.xlsx", new DateTime(2026, 11, 9, 5, 50, 0));

        var rows = Body<RowsResponse>(await Controller(role: "manager", user: @"SRXGLOBAL\amanager").Rows(Req()), 200);
        var summary = Body<SummaryResponse>(await Controller(role: "manager", user: @"SRXGLOBAL\amanager").Summary(SummaryReq()), 200);

        rows.MspFile.Should().Be(expected);
        summary.MspFile.Should().Be(expected);
    }

    // ---- corrections to the file: PO cancelled, PO raised since the file (2026-12-03) --------

    private sealed class FixedActions(params PoAction[] actions) : IPoActionSource
    {
        public Task<IReadOnlyList<PoAction>> GetAsync(string? company, string division, bool refresh = false,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<PoAction>>(actions);
    }

    [Fact]
    public async Task Rows_SayWhenAPoWasCancelledInMovex_OrRaisedSinceTheFile()
    {
        Store.ApplySnapshot(LiveDivision, "MSP-20261110.xlsx", new DateTime(2026, 11, 10, 5, 50, 0), new DateOnly(2026, 11, 10),
        [
            WorkbenchStoreTests.Header(Mo),
            WorkbenchStoreTests.Component(Mo, "ITEM1", "5308890.1.1", "Unconfirmed PO") with { Buyer = OwnBuyer },
            WorkbenchStoreTests.Component(Mo, "ITEM3") with { Buyer = OwnBuyer },
        ], Now, Now.AddMinutes(1));
        PoLineRef.TryParse("5308890.1.1", out var cancelled).Should().BeTrue();
        _movex.Data[cancelled] = new LivePoLine(cancelled, "99", "99", 20261127, 20261103);
        var raised = PoActionTestData.Action("5311696", 1, 0, item: "ITEM3", status: "15", code: PoActionCode.NotSent,
            entered: new DateTime(2026, 11, 10, 10, 30, 0));
        var rows = new WorkbenchRowsService(Store, _movex, new OkNgPolicy(OkNgPolicyTests.Rules()), "100",
            NullLogger<WorkbenchRowsService>.Instance,
            poActions: new PoActionsService(Store, new FixedActions(raised), "100", NullLogger<PoActionsService>.Instance));
        var controller = new WorkbenchEntriesController(Store, Service(), rows, new WorkbenchSummaryService(rows), Counts(rows))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        controller.HttpContext.Request.Headers[SupplyChainCaller.UserHeader] = @"SRXGLOBAL\amanager";
        controller.HttpContext.Request.Headers[SupplyChainCaller.RoleHeader] = "manager";

        var body = Body<RowsResponse>(await controller.Rows(Req(LiveDivision)), 200);
        var summary = Body<SummaryResponse>(await controller.Summary(SummaryReq(LiveDivision)), 200);

        var item1 = body.Rows.Single(r => r.Item == "ITEM1");
        item1.PoCancelled.Should().BeTrue();
        item1.OkNg.Should().Be("NG");
        item1.PoRaisedSinceFile.Should().BeNull();
        body.Rows.Single(r => r.Item == "ITEM3").PoRaisedSinceFile.Should()
            .Be(new RaisedPoDto("5311696.1.0", "15", new DateTime(2026, 11, 10, 10, 30, 0)));
        body.NewPosChecked.Should().BeTrue();
        summary.NewPosChecked.Should().BeTrue();
    }

    // ---- two tabs: PO-only rows, and the supplier report's columns on MSP rows (2026-12-04) ----

    private WorkbenchEntriesController ManagerWithActions(params PoAction[] actions)
    {
        var rows = new WorkbenchRowsService(Store, _movex, new OkNgPolicy(OkNgPolicyTests.Rules()), "100",
            NullLogger<WorkbenchRowsService>.Instance,
            poActions: new PoActionsService(Store, new FixedActions(actions), "100", NullLogger<PoActionsService>.Instance));
        var controller = new WorkbenchEntriesController(Store, Service(), rows, new WorkbenchSummaryService(rows), Counts(rows))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        controller.HttpContext.Request.Headers[SupplyChainCaller.UserHeader] = @"SRXGLOBAL\amanager";
        controller.HttpContext.Request.Headers[SupplyChainCaller.RoleHeader] = "manager";
        return controller;
    }

    [Fact]
    public async Task Rows_IncludePoOnly_AddsTheOpenPoLinesOnNoMspLine_MarkedByKind()
    {
        var controller = ManagerWithActions(
            PoActionTestData.Action("5308890", 1, 1, buyer: OwnBuyer, warehouse: "L01"),
            PoActionTestData.Action("5309000", 1, 0, buyer: OwnBuyer, warehouse: "L01", item: "ITEM9"));

        var without = Body<RowsResponse>(await controller.Rows(Req(LiveDivision, r => r.All = true)), 200);
        var with = Body<RowsResponse>(await controller.Rows(Req(LiveDivision, r => { r.All = true; r.IncludePoOnly = true; })), 200);

        without.Rows.Should().OnlyContain(r => r.Kind == "Msp");
        without.PoOnlyIncluded.Should().BeFalse();
        with.PoOnlyIncluded.Should().BeTrue();
        var poOnly = with.Rows.Should().ContainSingle(r => r.Kind == "PoOnly").Subject;
        poOnly.LineKey.Should().Be("PO|5309000.1.0");
        poOnly.Item.Should().Be("ITEM9");
        poOnly.OkNg.Should().BeNull();
        poOnly.PoAction!.Action.Should().Be(PoActionCode.Defer);
    }

    [Fact]
    public async Task Rows_ThePoActionCarriesTheSupplierReportsColumns_ForTheDownload()
    {
        var controller = ManagerWithActions(PoActionTestData.Action("5308890", 1, 1, buyer: OwnBuyer, warehouse: "L01"));

        var body = Body<RowsResponse>(await controller.Rows(Req(LiveDivision, r => r.All = true)), 200);

        var action = body.Rows.Single(r => r.Item == "ITEM1").PoAction!;
        action.Warehouse.Should().Be("L01");
        action.OrderQty.Should().Be(100m);
        action.ReceivedQty.Should().Be(0m);
        action.Status.Should().Be("35");
        action.OrderSent.Should().Be(new DateOnly(2026, 10, 1));
        action.RequestedDate.Should().Be(new DateOnly(2026, 12, 1));
        action.ConfirmedDate.Should().Be(new DateOnly(2026, 12, 1));
        action.Buyer.Should().Be(OwnBuyer);
        action.Supplier.Should().Be("SUP01");
        action.WorkingDays.Should().Be(10);
        action.MrpActionMessage.Should().Be("B3");
    }

    [Fact]
    public async Task Rows_WithoutTheOpenPoRead_SayTheNewPosWereNotChecked()
    {
        var body = Body<RowsResponse>(await Controller(role: "manager", user: @"SRXGLOBAL\amanager").Rows(Req(LiveDivision)), 200);

        body.Rows.Should().NotBeEmpty();
        body.NewPosChecked.Should().BeFalse();
        body.Rows.Should().OnlyContain(r => !r.PoCancelled && r.PoRaisedSinceFile == null);
    }

    [Fact]
    public async Task Rows_ForADivisionNeverSynced_HaveNoMspFile()
    {
        var result = await Controller(role: "manager", user: @"SRXGLOBAL\amanager").Rows(Req("X"));

        Body<RowsResponse>(result, 200).MspFile.Should().BeNull();
    }

    // ---- summary -----------------------------------------------------------------------------

    private static SummaryRequest SummaryReq(string division = Division, bool refresh = false) =>
        new() { Division = division, Refresh = refresh };

    [Theory]
    [InlineData(null, "buyer")]
    [InlineData(@"SRXGLOBALbuyer01", "admin")]
    public async Task Summary_MissingOrUnknownIdentity_Is400(string? user, string? role)
    {
        var result = await Controller(user, role).Summary(SummaryReq());

        Body<ErrorResponse>(result, 400).Code.Should().Be("IDENTITY_REQUIRED");
    }

    [Fact]
    public async Task Summary_NotConfigured_Is503()
    {
        var result = await Controller(configured: false).Summary(SummaryReq());

        Body<ErrorResponse>(result, 503).Code.Should().Be("WORKBENCH_NOT_CONFIGURED");
    }

    [Fact]
    public async Task Summary_WithoutADivision_Is400()
    {
        var result = await Controller().Summary(SummaryReq(division: " "));

        Body<ErrorResponse>(result, 400).Code.Should().Be("PARAMETER_VALIDATION_FAILED");
    }

    [Fact]
    public async Task Summary_AManager_GetsACountPerCard_KeyedByTheNamesTheListAccepts()
    {
        var result = await Controller(@"SRXGLOBALmanager", "manager").Summary(SummaryReq());

        var body = Body<SummaryResponse>(result, 200);
        body.OpenLines.Should().Be(3);
        body.Cards.Keys.Should().BeEquivalentTo("noPo", "overdueToOrder", "ng", "awaitingConfirmation", "notUpdated", "gone");
        body.Cards["noPo"].Should().Be(3);
        body.Cards["gone"].Should().Be(0);
        body.LiveAvailable.Should().BeTrue();
        body.CorrelationId.Should().Be("trace-1");
    }

    [Fact]
    public async Task Summary_ABuyer_GetsTheirOwnLinesOnly_AndTheirOwnBacklogRow()
    {
        var result = await Controller().Summary(SummaryReq());

        var body = Body<SummaryResponse>(result, 200);
        body.OpenLines.Should().Be(1);
        body.Backlog.Should().ContainSingle().Which.Buyer.Should().Be(OwnBuyer);
    }

    [Fact]
    public async Task Summary_TheBacklogRows_CarryEachFigure()
    {
        var result = await Controller(@"SRXGLOBALmanager", "manager").Summary(SummaryReq());

        var row = Body<SummaryResponse>(result, 200).Backlog.Single(b => b.Buyer == OwnBuyer);
        (row.OpenLines, row.NoPo, row.Ng, row.AwaitingConfirmation).Should().Be((1, 1, 1, 0));
    }

    [Fact]
    public async Task Summary_WhenMovexIsDown_TheCardsThatNeedItAreNull_NotZero()
    {
        _movex.Down = true;

        var result = await Controller(@"SRXGLOBALmanager", "manager").Summary(SummaryReq(LiveDivision));

        var body = Body<SummaryResponse>(result, 200);
        body.LiveAvailable.Should().BeFalse();
        body.Cards["ng"].Should().BeNull();
        body.Cards["awaitingConfirmation"].Should().BeNull();
        body.Cards["noPo"].Should().Be(2);
        body.Backlog.Single().Ng.Should().BeNull();
    }

    [Fact]
    public async Task Summary_ARefreshRequest_ReadsMovexAgain()
    {
        await Controller().Summary(SummaryReq(LiveDivision));
        await Controller().Summary(SummaryReq(LiveDivision, refresh: true));

        _movex.Refreshes.Should().Equal(false, true);
    }

    // ---- trend ---------------------------------------------------------------------------------

    private static TrendRequest TrendReq(string division = LiveDivision, int weeks = 8) => new() { Division = division, Weeks = weeks };

    [Theory]
    [InlineData(null, "buyer")]
    [InlineData(@"SRXGLOBALbuyer01", "admin")]
    public async Task Trend_MissingOrUnknownIdentity_Is400(string? user, string? role)
    {
        var result = await Controller(user, role).Trend(TrendReq());

        Body<ErrorResponse>(result, 400).Code.Should().Be("IDENTITY_REQUIRED");
    }

    [Fact]
    public async Task Trend_NotConfigured_Is503()
    {
        var result = await Controller(configured: false).Trend(TrendReq());

        Body<ErrorResponse>(result, 503).Code.Should().Be("WORKBENCH_NOT_CONFIGURED");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(53)]
    public async Task Trend_WeeksOutsideOneToFiftyTwo_Is400(int weeks)
    {
        var result = await Controller().Trend(TrendReq(weeks: weeks));

        Body<ErrorResponse>(result, 400).Message.Should().Contain("weeks");
    }

    [Fact]
    public async Task Trend_WithoutADivision_Is400()
    {
        var result = await Controller().Trend(TrendReq(division: " "));

        Body<ErrorResponse>(result, 400).Code.Should().Be("PARAMETER_VALIDATION_FAILED");
    }

    [Fact]
    public async Task Trend_ReturnsEachDayWrittenWithItsFigures_KeyedByCardName()
    {
        await Counts().WriteAsync(LiveDivision, force: true);

        var result = await Controller(@"SRXGLOBALmanager", "manager").Trend(TrendReq());

        var body = Body<TrendResponse>(result, 200);
        var day = body.Days.Should().ContainSingle().Subject;
        day.Date.Should().Be(DateOnly.FromDateTime(DateTime.Now));
        day.OpenLines.Should().Be(2);
        day.Cards.Keys.Should().BeEquivalentTo("noPo", "overdueToOrder", "ng", "awaitingConfirmation", "notUpdated");
        day.Cards["noPo"].Should().Be(2);
        day.Cards["ng"].Should().Be(1);
        body.CorrelationId.Should().Be("trace-1");
    }

    [Fact]
    public async Task Trend_SaysHowFarAheadEachDaysFileReached_SoTheChartCanMarkARangeChange()
    {
        var day = DateOnly.FromDateTime(DateTime.Now).AddDays(-3);
        Store.AddDailyCountsIfAbsent(day, LiveDivision,
            [new DailyCountRow("ABUYER01", DailyCountRow.OpenKind, DailyCountRow.OpenBucket, 4)], rangeMonths: 6);

        var result = await Controller(@"SRXGLOBALmanager", "manager").Trend(TrendReq());

        Body<TrendResponse>(result, 200).Days.Should().ContainSingle().Which.RangeMonths.Should().Be(6);
    }

    [Fact]
    public async Task Trend_ABuyer_GetsTheirOwnLinesOnly()
    {
        await Counts().WriteAsync(LiveDivision, force: true);

        var result = await Controller().Trend(TrendReq());   // abuyer01 -> ABUYER01, who holds both L lines

        Body<TrendResponse>(result, 200).Days.Single().OpenLines.Should().Be(2);

        var other = await Controller(@"SRXGLOBAL\someoneelse").Trend(TrendReq());
        Body<TrendResponse>(other, 200).Days.Should().BeEmpty();
    }

    // ---- filters, paging, refresh ------------------------------------------------------------

    [Fact]
    public async Task Rows_AnOkNgFilter_KeepsOnlyThatKind_AndTheTotalCountsOnlyThem()
    {
        var result = await Controller().Rows(Req(LiveDivision, r => r.OkNg = "OK"));

        var body = Body<RowsResponse>(result, 200);
        body.Rows.Select(r => r.Item).Should().Equal("ITEM1");
        body.Total.Should().Be(1);
    }

    [Fact]
    public async Task Rows_TheOkNgFilterIsNotCaseSensitive()
    {
        var result = await Controller().Rows(Req(LiveDivision, r => r.OkNg = "ng"));

        Body<RowsResponse>(result, 200).Rows.Select(r => r.Item).Should().Equal("ITEM2");
    }

    [Fact]
    public async Task Rows_PagingIsEchoedBack_AndTotalCountsAllPages()
    {
        var result = await Controller(@"SRXGLOBAL\amanager", "manager")
            .Rows(Req(change: r => { r.PageSize = 2; r.Page = 2; r.Sort = "item"; }));

        var body = Body<RowsResponse>(result, 200);
        body.Rows.Select(r => r.Item).Should().Equal("ITEM3");
        (body.Page, body.PageSize, body.Total).Should().Be((2, 2, 3));
    }

    [Fact]
    public async Task Rows_ARefreshRequest_ReadsMovexAgain()
    {
        await Controller().Rows(Req(LiveDivision));
        await Controller().Rows(Req(LiveDivision, r => r.Refresh = true));

        _movex.Refreshes.Should().Equal(false, true);
    }

    [Fact]
    public async Task Rows_WhenMovexIsDown_StoredRowsStillCome_MarkedUnavailable()
    {
        _movex.Down = true;

        var result = await Controller().Rows(Req(LiveDivision));

        var body = Body<RowsResponse>(result, 200);
        body.LiveAvailable.Should().BeFalse();
        body.Rows.Should().HaveCount(2).And.OnlyContain(r => r.Live.State == "Unavailable" && r.Live.Eta == null);
        body.Rows.Should().OnlyContain(r => r.OkNg == null);
    }
}
