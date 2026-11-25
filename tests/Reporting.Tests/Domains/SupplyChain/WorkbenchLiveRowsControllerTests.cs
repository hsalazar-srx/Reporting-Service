using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Reporting.Api.Controllers;
using Reporting.Api.Models;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// GET planned-buys and GET po-actions as SM-Portal calls them, and PATCH entry on their rows. The services behind
/// them are tested on their own; these cover identity, what is refused, the shape returned, and MOVEX being down.
/// </summary>
public sealed class WorkbenchLiveRowsControllerTests : EntriesControllerTestBase
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.Now);

    private sealed class FakeMovex : IPlannedBuySource, IPoActionSource
    {
        public List<PlannedBuy> Buys { get; } = [];
        public List<PoAction> Actions { get; } = [];
        public bool Down { get; set; }

        public Task<PlannedBuySnapshot> GetAsync(string? company, string division, DateOnly releaseBefore, bool refresh = false,
            CancellationToken cancellationToken = default) =>
            Down ? throw new TimeoutException("MOVEX did not answer.") : Task.FromResult(new PlannedBuySnapshot(Buys, []));

        Task<IReadOnlyList<PoAction>> IPoActionSource.GetAsync(string? company, string division, bool refresh,
            CancellationToken cancellationToken) =>
            Down ? throw new TimeoutException("MOVEX did not answer.") : Task.FromResult<IReadOnlyList<PoAction>>(Actions);
    }

    private readonly FakeMovex _movex = new();

    private static readonly PlannedBuysOptions Options = new PlannedBuysOptions { WindowDays = new() { ["D"] = 14 } }.Validated();

    private PlannedBuysService PlannedBuys() => new(Store, _movex, Options, "100", NullLogger<PlannedBuysService>.Instance);
    private PoActionsService PoActions() => new(Store, _movex, "100", NullLogger<PoActionsService>.Instance);

    public WorkbenchLiveRowsControllerTests()
    {
        _movex.Buys.Add(PlannedBuyRulesTestData.Buy("MINE", Today.AddDays(2), buyer: OwnBuyer));
        _movex.Buys.Add(PlannedBuyRulesTestData.Buy("THEIRS", Today.AddDays(3), buyer: OtherBuyer));
        _movex.Actions.Add(PoActionTestData.Action("5300001", code: PoActionCode.Defer, buyer: OwnBuyer));
        _movex.Actions.Add(PoActionTestData.Action("5300002", code: PoActionCode.Confirm, buyer: OwnBuyer));
        _movex.Actions.Add(PoActionTestData.Action("5300003", code: PoActionCode.Cancel, buyer: OtherBuyer));
    }

    private T WithHttp<T>(T controller, string? user, string? role) where T : ControllerBase
    {
        var http = new DefaultHttpContext { TraceIdentifier = "trace-1" };
        if (user is not null) http.Request.Headers[SupplyChainCaller.UserHeader] = user;
        if (role is not null) http.Request.Headers[SupplyChainCaller.RoleHeader] = role;
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        return controller;
    }

    private WorkbenchLiveRowsController Lists(string? user = @"SRXGLOBAL\abuyer01", string? role = "buyer", bool configured = true) =>
        WithHttp(configured
            ? new WorkbenchLiveRowsController(Store, PlannedBuys(), PoActions(), Options)
            : new WorkbenchLiveRowsController(), user, role);

    private WorkbenchEntriesController Entries(string? user = @"SRXGLOBAL\abuyer01", string? role = "buyer") =>
        WithHttp(new WorkbenchEntriesController(Store, Service(), plannedBuys: PlannedBuys(), poActions: PoActions()), user, role);

    // ---- planned buys ---------------------------------------------------------------------------

    [Fact]
    public async Task PlannedBuys_ABuyerGetsTheirOwn_WithTheWindowAndTheirShape()
    {
        var body = Body<PlannedBuysResponse>(await Lists().PlannedBuys(new PlannedBuysRequest { Division = "D" }), 200);

        var row = body.Rows.Should().ContainSingle().Subject;
        row.Item.Should().Be("MINE");
        row.LineKey.Should().Be("PPW|D01|MINE");
        row.WithinWindow.Should().BeTrue();
        row.Entry.Category.Should().BeNull();
        body.WindowDays.Should().Be(14);
        body.LiveAvailable.Should().BeTrue();
        body.CorrelationId.Should().Be("trace-1");
    }

    [Fact]
    public async Task PlannedBuys_MissingIdentity_Is400()
    {
        Body<ErrorResponse>(await Lists(user: null).PlannedBuys(new PlannedBuysRequest { Division = "D" }), 400)
            .Code.Should().Be("IDENTITY_REQUIRED");
    }

    [Theory]
    [InlineData(null, null)]          // no division
    [InlineData("X", null)]           // a division without a PPW window
    [InlineData("D", "colour")]       // an unknown sort
    [InlineData("D", "1")]            // a number is not a sort name
    public async Task PlannedBuys_BadRequests_Are400(string? division, string? sort)
    {
        Body<ErrorResponse>(await Lists().PlannedBuys(new PlannedBuysRequest { Division = division, Sort = sort }), 400)
            .Code.Should().Be("PARAMETER_VALIDATION_FAILED");
    }

    [Fact]
    public async Task PlannedBuys_WhenNotConfigured_Is503()
    {
        Body<ErrorResponse>(await Lists(configured: false).PlannedBuys(new PlannedBuysRequest { Division = "D" }), 503)
            .Code.Should().Be("WORKBENCH_NOT_CONFIGURED");
    }

    [Fact]
    public async Task PlannedBuys_WhenMovexIsDown_Is200WithNoRows_AndSaysSo()
    {
        _movex.Down = true;

        var body = Body<PlannedBuysResponse>(await Lists().PlannedBuys(new PlannedBuysRequest { Division = "D" }), 200);

        body.LiveAvailable.Should().BeFalse();
        body.Rows.Should().BeEmpty();
    }

    // ---- open PO actions ------------------------------------------------------------------------

    [Fact]
    public async Task PoActions_ABuyerGetsTheirOwn_WithTheActionsNameAndEveryTypeForTheFilter()
    {
        var body = Body<PoActionsResponse>(await Lists().PoActions(new PoActionsRequest { Division = "D" }), 200);

        body.Rows.Select(r => r.PoLine).Should().Equal("5300001.1.0", "5300002.1.0");
        var deferred = body.Rows[0];
        deferred.LineKey.Should().Be("PO|5300001.1.0");
        deferred.Action.Should().Be(PoActionCode.Defer);
        deferred.ActionName.Should().Be("Goods to be Deferred");
        body.ActionTypes.Select(t => t.Code).Should().Equal(PoActionCode.All);
    }

    [Fact]
    public async Task PoActions_All_ReturnsTheWholeList_AsOnePage()
    {
        var body = Body<PoActionsResponse>(await Lists()
            .PoActions(new PoActionsRequest { Division = "D", All = true, PageSize = 1, Page = 2 }), 200);

        body.Rows.Should().HaveCount(2);
        body.Total.Should().Be(2);
        body.Page.Should().Be(1);
        body.PageSize.Should().Be(2);
    }

    [Fact]
    public async Task PlannedBuys_All_ReturnsTheWholeList_AsOnePage()
    {
        var body = Body<PlannedBuysResponse>(await Lists()
            .PlannedBuys(new PlannedBuysRequest { Division = "D", All = true, Page = 3 }), 200);

        body.Rows.Should().ContainSingle();
        body.Page.Should().Be(1);
        body.PageSize.Should().Be(1);
    }

    [Fact]
    public async Task PoActions_FilterByActionCodes_CommaSeparated_AnyCase()
    {
        var body = Body<PoActionsResponse>(await Lists(role: "manager", user: @"SRXGLOBAL\amanager")
            .PoActions(new PoActionsRequest { Division = "D", Actions = "cancel, CONFIRM" }), 200);

        body.Rows.Select(r => r.Action).Should().Equal(PoActionCode.Confirm, PoActionCode.Cancel);
    }

    [Fact]
    public async Task PoActions_AnUnknownActionCode_Is400_NamingTheValidOnes()
    {
        var error = Body<ErrorResponse>(await Lists().PoActions(new PoActionsRequest { Division = "D", Actions = "DEFER,PUSH" }), 400);

        error.Code.Should().Be("PARAMETER_VALIDATION_FAILED");
        error.Message.Should().Contain("PUSH").And.Contain("BRING_FORWARD");
    }

    // ---- notes on live rows ---------------------------------------------------------------------

    [Fact]
    public async Task Patch_OnTheirOwnPlannedBuy_SavesAndShowsInTheList()
    {
        Body<EntrySavedResponse>(await Entries().Patch(Request("PPW|D01|MINE", details: "Quote requested")), 200)
            .Status.Should().Be("Saved");

        var body = Body<PlannedBuysResponse>(await Lists().PlannedBuys(new PlannedBuysRequest { Division = "D" }), 200);
        body.Rows.Single().Entry.Details.Should().Be("Quote requested");
    }

    [Fact]
    public async Task Patch_OnTheirOwnOpenPoLine_Saves()
    {
        Body<EntrySavedResponse>(await Entries().Patch(Request("PO|5300001.1.0", category: "Expediting")), 200)
            .Entry.Category.Should().Be("Expediting");
    }

    [Theory]
    [InlineData("PO|5300003.1.0")]    // another buyer's PO line
    [InlineData("PO|5399999.1.0")]    // not an open PO line
    [InlineData("PPW|D01|THEIRS")]     // another buyer's planned buy
    [InlineData("PPW|D01|NOWHERE")]    // no such planned buy
    public async Task Patch_ALiveRowTheyCannotSeeOrThatIsNotThere_Is404(string key)
    {
        Body<ErrorResponse>(await Entries().Patch(Request(key, details: "x")), 404).Code.Should().Be("LINE_NOT_FOUND");
        EntryCount().Should().Be(0);
    }

    [Fact]
    public async Task Patch_OnALiveRow_WhenMovexIsDown_Is503_AndNothingIsSaved()
    {
        _movex.Down = true;
        var controller = Entries();

        var error = Body<ErrorResponse>(await controller.Patch(Request("PO|5300001.1.0", details: "x")), 503);

        error.Code.Should().Be("MOVEX_UNAVAILABLE");
        controller.Response.Headers["Retry-After"].ToString().Should().Be("30");
        EntryCount().Should().Be(0);
    }

    [Fact]
    public async Task Patch_OnALiveRow_WithoutTheLiveServices_Is503NotConfigured()
    {
        var controller = WithHttp(new WorkbenchEntriesController(Store, Service()), @"SRXGLOBAL\abuyer01", "buyer");

        Body<ErrorResponse>(await controller.Patch(Request("PO|5300001.1.0", details: "x")), 503)
            .Code.Should().Be("WORKBENCH_NOT_CONFIGURED");
    }
}
