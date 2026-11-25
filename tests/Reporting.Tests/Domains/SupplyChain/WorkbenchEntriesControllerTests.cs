using Dapper;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Reporting.Api.Controllers;
using Reporting.Api.Models;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>Builds the controller as SM-Portal would call it: identity in the X-SC-User and X-SC-Role headers.</summary>
public abstract class EntriesControllerTestBase(int busyTimeoutSeconds = 5) : LineEntryTestBase(busyTimeoutSeconds)
{
    protected WorkbenchEntriesController Controller(string? user = @"SRXGLOBAL\abuyer01", string? role = "buyer",
        bool configured = true)
    {
        var controller = configured
            ? new WorkbenchEntriesController(Store, Service())
            : new WorkbenchEntriesController();
        var http = new DefaultHttpContext { TraceIdentifier = "trace-1" };
        if (user is not null) http.Request.Headers[SupplyChainCaller.UserHeader] = user;
        if (role is not null) http.Request.Headers[SupplyChainCaller.RoleHeader] = role;
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        return controller;
    }

    protected static EntryUpdateRequest Request(string lineKey, string? category = null, string? details = null,
        string? plannersNotes = null, Dictionary<string, string?>? expected = null) =>
        new(Division, lineKey, category, details, plannersNotes, expected);

    /// <summary>PATCH is async (a live row's buyer is read from MOVEX); for an MSP line it completes without waiting.</summary>
    protected static T Body<T>(Task<IActionResult> result, int status) where T : class =>
        Body<T>(result.GetAwaiter().GetResult(), status);

    protected static T Body<T>(IActionResult result, int status) where T : class
    {
        var objectResult = result.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(status);
        return objectResult.Value.Should().BeAssignableTo<T>().Subject;
    }
}

/// <summary>PATCH entry and GET categories: each service result mapped to its HTTP status.</summary>
public sealed class WorkbenchEntriesControllerTests : EntriesControllerTestBase
{
    // ---- who is calling -------------------------------------------------------------------

    [Theory]
    [InlineData(null, "buyer")]
    [InlineData(@"SRXGLOBAL\abuyer01", null)]
    [InlineData(@"SRXGLOBAL\abuyer01", "admin")]
    public void Patch_MissingOrUnknownIdentity_Is400(string? user, string? role)
    {
        var result = Controller(user, role).Patch(Request(OwnLine, category: "Expediting"));

        Body<ErrorResponse>(result, 400).Code.Should().Be("IDENTITY_REQUIRED");
        EntryCount().Should().Be(0);
    }

    [Fact]
    public void Patch_BuyerCodesComeFromTheAccountName()
    {
        // abuyer01 -> ABUYER01 owns OwnLine; nobody told the controller their codes.
        var result = Controller().Patch(Request(OwnLine, category: "Expediting", details: "chased"));

        var saved = Body<EntrySavedResponse>(result, 200);
        saved.Status.Should().Be("Saved");
        saved.Entry.Category.Should().Be("Expediting");
        saved.Entry.UpdatedBy.Should().Be(@"SRXGLOBAL\abuyer01");
        saved.CorrelationId.Should().Be("trace-1");
    }

    [Fact]
    public void Patch_BuyerCodesFollowAnOverride()
    {
        Store.SetBuyerCodes(@"SRXGLOBAL\jsmith", [OtherBuyer]);

        var result = Controller(@"SRXGLOBAL\jsmith").Patch(Request(OtherLine, details: "covering"));

        Body<EntrySavedResponse>(result, 200).Status.Should().Be("Saved");
    }

    // ---- results -> status codes ----------------------------------------------------------

    [Fact]
    public void Patch_SameValuesAgain_Is200NoChange()
    {
        Controller().Patch(Request(OwnLine, category: "Expediting"));

        var result = Controller().Patch(Request(OwnLine, category: "Expediting"));

        Body<EntrySavedResponse>(result, 200).Status.Should().Be("NoChange");
    }

    [Fact]
    public void Patch_AnotherBuyersLine_Is404()
    {
        var result = Controller().Patch(Request(OtherLine, category: "Expediting"));

        Body<ErrorResponse>(result, 404).Code.Should().Be("LINE_NOT_FOUND");
    }

    [Fact]
    public void Patch_PlannerSettingCategory_Is403()
    {
        var result = Controller(@"SRXGLOBAL\aplanner", "planner").Patch(Request(OwnLine, category: "Expediting"));

        var error = Body<ErrorResponse>(result, 403);
        error.Code.Should().Be("FIELD_NOT_ALLOWED");
        error.Message.Should().Contain("Category");
    }

    [Fact]
    public void Patch_CategoryNotOnTheMenu_Is400()
    {
        var result = Controller().Patch(Request(OwnLine, category: "Made up"));

        Body<ErrorResponse>(result, 400).Code.Should().Be("INVALID_CATEGORY");
    }

    [Fact]
    public void Patch_TextTooLong_Is400()
    {
        var result = Controller().Patch(Request(OwnLine, details: new string('x', LineEntryService.MaxTextLength + 1)));

        Body<ErrorResponse>(result, 400).Code.Should().Be("TEXT_TOO_LONG");
    }

    [Fact]
    public void Patch_StaleScreen_Is409_WithWhoChangedItAndTheCurrentEntry()
    {
        Controller(@"SRXGLOBAL\ruwani", "manager").Patch(Request(OwnLine, details: "manager's text"));

        var result = Controller().Patch(Request(OwnLine, details: "mine",
            expected: new Dictionary<string, string?> { ["details"] = "old text" }));

        var conflict = Body<EntryConflictResponse>(result, 409);
        conflict.Code.Should().Be("EDIT_CONFLICT");
        conflict.Field.Should().Be("Details");
        conflict.ChangedBy.Should().Be(@"SRXGLOBAL\ruwani");
        conflict.Entry.Details.Should().Be("manager's text");
    }

    [Fact]
    public void Patch_ExpectedWithAnUnknownField_Is400()
    {
        var result = Controller().Patch(Request(OwnLine, details: "x",
            expected: new Dictionary<string, string?> { ["colour"] = "red" }));

        Body<ErrorResponse>(result, 400).Code.Should().Be("PARAMETER_VALIDATION_FAILED");
    }

    [Theory]
    [InlineData("", "9118010|ITEM1|1")]
    [InlineData("D", "")]
    public void Patch_MissingDivisionOrLineKey_Is400(string division, string lineKey)
    {
        var result = Controller().Patch(new EntryUpdateRequest(division, lineKey, "Expediting", null, null, null));

        Body<ErrorResponse>(result, 400).Code.Should().Be("PARAMETER_VALIDATION_FAILED");
    }

    [Fact]
    public void Patch_WhenTheWorkbenchStoreIsNotConfigured_Is503()
    {
        var result = Controller(configured: false).Patch(Request(OwnLine, category: "Expediting"));

        Body<ErrorResponse>(result, 503).Code.Should().Be("WORKBENCH_NOT_CONFIGURED");
    }

    // ---- categories -----------------------------------------------------------------------

    [Fact]
    public void Categories_ListsTheActiveMenuInOrder()
    {
        var result = Controller().Categories();

        var menu = Body<IReadOnlyList<CategoryDto>>(result, 200);
        menu.Select(c => c.Name).Should().Equal("Expediting", "Received", "In-Transit");   // "Retired thing" is left out
    }

    [Fact]
    public void Categories_SayWhichViewsEachEntryIsOfferedOn()
    {
        Store.AddCategory("PO Released", null, [CategoryView.Ppw]);

        var menu = Body<IReadOnlyList<CategoryDto>>(Controller().Categories(), 200);

        menu.Single(c => c.Name == "PO Released").Views.Should().Equal("ppw");
        menu.Single(c => c.Name == "Expediting").Views.Should().Equal("msp", "ppw", "po");
    }

    [Fact]
    public void Categories_WhenNotConfigured_Is503()
    {
        var result = Controller(configured: false).Categories();

        Body<ErrorResponse>(result, 503).Code.Should().Be("WORKBENCH_NOT_CONFIGURED");
    }
}

/// <summary>A save that cannot get the lock answers 503 with a Retry-After, not a server error.</summary>
public sealed class WorkbenchEntriesControllerBusyTests() : EntriesControllerTestBase(busyTimeoutSeconds: 1)
{
    [Fact]
    public async Task Patch_WhenTheStoreStaysLocked_Is503WithRetryAfter()
    {
        using var holder = Connect();
        holder.Execute("BEGIN IMMEDIATE;");
        var controller = Controller();

        var result = await controller.Patch(Request(OwnLine, category: "Expediting"));

        var objectResult = result.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(503);
        objectResult.Value.Should().BeOfType<ErrorResponse>().Which.Code.Should().Be("STORE_BUSY");
        controller.Response.Headers["Retry-After"].ToString().Should().Be("2");
        holder.Execute("ROLLBACK;");
    }
}
